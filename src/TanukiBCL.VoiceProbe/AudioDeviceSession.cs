using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System.Runtime.InteropServices;
using TanukiBCL.VoiceProbe.GameMemory;

namespace TanukiBCL.VoiceProbe;

internal sealed class AudioDeviceSession : IDisposable
{
    private const int MaxReusablePlaybackBytes = 16 * 1024;
    private static readonly WaveFormat PlaybackFormat = new(48_000, 16, 2);
    private WaveInEvent capture;
    private readonly int inputDevice;
    private readonly WaveOutEvent playback;
    private readonly MixingSampleProvider playbackMixer;
    private readonly VolumeSampleProvider masterMix;
    private readonly NosMegaphoneRecording localMegaphoneRecording = new();
    private readonly NosInterviewerRecording interviews = new();
    private NosHeroSpeech? heroSpeech;
    private volatile bool tanukiAddonEnabled;
    private readonly NosParrotRecording parrots = new();
    internal bool IsCloneTalking(int playerId) => tanukiAddonEnabled && parrots.IsCloneTalking(playerId);
    private readonly object parrotGate = new();
    private Timer? parrotTimer;
    private AmongUsState? parrotState;
    private int parrotPid;
    private bool parrotCommsBlocked;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> parrotInputs = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> heroInputs = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> interviewInputs = new();
    private int interviewLocalId = -1;
    private readonly Dictionary<string, PeerPlayback> peerPlayback = [];
    private readonly object playbackGate = new();
    private readonly Action<ReadOnlyMemory<byte>> onCaptured;
    private readonly Action<bool> onVadChanged;
    private readonly Action<double, bool>? onVoiceRoleSample;
    private long lastVoiceRoleSampleAt;
    private readonly MicrophoneProcessor microphoneProcessor;
    private readonly bool autoGainControl;
    private readonly MicrophoneGate microphoneGate = new();
    private MicrophoneCaptureConverter captureConverter;
    private readonly TanukiVoiceActivityDetector voiceDetector = new();
    private bool? lastVadState;
    private volatile bool microphoneMuted;
    private volatile bool deafened;
    private volatile bool jammed;
    private volatile bool radioPending;
    private volatile float masterVolume = 1f;
    private volatile float microphoneGain = 1f;
    private volatile bool microphoneSensitivityEnabled;
    private volatile MicrophoneActivationMode activationMode;
    private volatile bool pushToTalkPressed;
    private bool disposed;

    [DllImport("winmm.dll")]
    private static extern uint waveOutGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Auto)]
    private static extern int waveOutGetDevCaps(nuint deviceId, out WaveOutCapabilities capabilities, int capabilitiesSize);

    public AudioDeviceSession(
        int inputDevice,
        int outputDevice,
        Action<ReadOnlyMemory<byte>> onCaptured,
        Action<bool> onVadChanged,
        bool echoCancellation = true,
        bool noiseSuppression = true,
        bool autoGainControl = false,
        bool oldSampleDebug = false,
        Action<double, bool>? onVoiceRoleSample = null)
    {
        ValidateDeviceNumbers(inputDevice, outputDevice);
        this.inputDevice = inputDevice;
        this.onCaptured = onCaptured;
        this.onVadChanged = onVadChanged;
        this.onVoiceRoleSample = onVoiceRoleSample;
        this.autoGainControl = autoGainControl;
        microphoneProcessor = new MicrophoneProcessor(echoCancellation, noiseSuppression, autoGainControl);
        var inputRate = MicrophoneCaptureRate.Choose(inputDevice, oldSampleDebug);
        captureConverter = new MicrophoneCaptureConverter(inputRate);

        try
        {
            capture = CreateCapture(inputRate);

            playbackMixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2))
            {
                ReadFully = true
            };
            masterMix = new VolumeSampleProvider(playbackMixer);
            playback = new WaveOutEvent
            {
                DeviceNumber = outputDevice,
                DesiredLatency = 100,
                NumberOfBuffers = 3
            };
            playback.Init(new RenderReferenceSampleProvider(masterMix, microphoneProcessor).ToWaveProvider());
        }
        catch
        {
            // Init can fail after the DSP and microphone objects were created
            // (for example, the selected speaker disappears during reconnect).
            try { capture?.Dispose(); }
            finally
            {
                try { playback?.Dispose(); }
                finally { microphoneProcessor.Dispose(); }
            }
            throw;
        }
    }

    public void Start()
    {
        playback.Play();
        try { capture.StartRecording(); }
        catch (NAudio.MmException error) when (capture.WaveFormat.SampleRate != MicrophoneCaptureRate.OutputRate &&
                                             error.Result == NAudio.MmResult.WaveBadFormat)
        {
            // The endpoint mix rate is advisory; a legacy WinMM driver may
            // refuse that PCM16 mono format even though its mix rate matches.
            Console.Error.WriteLine($"マイクの既定レートをWinMMが拒否 ({error.Message})。48 kHzで再試行します。");
            capture.DataAvailable -= OnDataAvailable;
            capture.Dispose();
            capture = CreateCapture(MicrophoneCaptureRate.OutputRate);
            captureConverter = new MicrophoneCaptureConverter(MicrophoneCaptureRate.OutputRate);
            capture.StartRecording();
        }
        Console.WriteLine($"実音声モード開始: マイク {capture.WaveFormat.SampleRate} Hz → Opus 48 kHz/WebRTC → 相手のスピーカー");
    }

    internal int CaptureSampleRate => capture.WaveFormat.SampleRate;

    private WaveInEvent CreateCapture(int rate)
    {
        var device = new WaveInEvent
        {
            DeviceNumber = inputDevice,
            WaveFormat = new WaveFormat(rate, 16, 1),
            BufferMilliseconds = 20,
            NumberOfBuffers = 3
        };
        device.DataAvailable += OnDataAvailable;
        device.RecordingStopped += (_, args) =>
        {
            if (args.Exception is not null)
                Console.Error.WriteLine($"マイク録音エラー: {args.Exception.Message}");
        };
        return device;
    }

    public void SetMicrophoneMuted(bool muted)
    {
        microphoneMuted = muted;
        if (muted)
        {
            pushToTalkPressed = false;
            ResetVoiceActivity();
        }
    }

    public void SetDeafened(bool value)
    {
        deafened = value;
        interviews.SetAudible(!value && masterVolume > 0);
        parrots.SetAudible(!value && masterVolume > 0 && !parrotCommsBlocked);
        if (value)
        {
            pushToTalkPressed = false;
            ResetVoiceActivity();
            lock (playbackGate)
                foreach (var peer in peerPlayback.Values)
                {
                    peer.DeathEcho.Stop();
                    peer.MegaphoneRecording.Cancel();
                    peer.DyingVoiceRecording.Cancel();
                }
            localMegaphoneRecording.Cancel();
        }
        masterMix.Volume = value ? 0f : masterVolume;
    }

    public void SetJammed(bool value)
    {
        jammed = value;
        if (!value) return;
        pushToTalkPressed = false;
        ResetVoiceActivity();
    }

    private void ResetVoiceActivity()
    {
        lock (voiceDetector) voiceDetector.ResetActivity();
        if (lastVadState == false) return;
        lastVadState = false;
        onVadChanged(false);
    }

    public void SetMasterVolume(double volumePercent)
    {
        masterVolume = (float)Math.Clamp(volumePercent / 100d, 0d, 2d);
        masterMix.Volume = deafened ? 0f : masterVolume;
        interviews.SetAudible(!deafened && masterVolume > 0);
        parrots.SetAudible(!deafened && masterVolume > 0 && !parrotCommsBlocked);
    }

    public void SetMicrophoneGain(double gainPercent)
    {
        microphoneGain = autoGainControl ? 1f : (float)Math.Clamp(gainPercent / 100d, 0d, 3d);
    }

    public void SetMicrophoneSensitivity(bool enabled, double minimumNoiseLevel)
    {
        lock (voiceDetector)
        {
            voiceDetector.SetMinimumNoiseLevel(enabled && !autoGainControl ? minimumNoiseLevel : 0.15d);
        }
        microphoneSensitivityEnabled = enabled && !autoGainControl;
    }

    public void SetMicrophoneActivationMode(MicrophoneActivationMode mode)
    {
        activationMode = mode;
        pushToTalkPressed = false;
    }

    public void SetPushToTalkPressed(bool pressed)
    {
        if (pressed && (microphoneMuted || deafened || jammed)) return;
        pushToTalkPressed = pressed;
    }

    public bool PeerAudible(string peerId)
    {
        if (disposed || deafened || masterVolume <= 0) return false;
        lock (playbackGate) return peerPlayback.TryGetValue(peerId, out var peer) && peer.Volume.Volume > 0;
    }

    public void SubmitPlayback(string peerId, ReadOnlySpan<short> stereoPcm)
    {
        if (disposed || stereoPcm.IsEmpty)
        {
            return;
        }

        var peer = GetOrCreatePeerPlayback(peerId);
        if (tanukiAddonEnabled)
        {
            if (heroInputs.TryGetValue(peerId, out var heroId)) heroSpeech?.Record(heroId, stereoPcm, 2);
            if (!deafened && interviewInputs.TryGetValue(peerId, out var interviewId)) interviews.Record(interviewId, stereoPcm, 2);
            if (!deafened && parrotInputs.TryGetValue(peerId, out var parrotId)) parrots.Record(parrotId, stereoPcm, 2);
            peer.MegaphoneRecording.RecordStereoPcm16(stereoPcm);
            peer.DyingVoiceRecording.RecordStereoPcm16(stereoPcm);
        }
        lock (peer.PlaybackWriteGate)
            AddPlaybackSamples(peer.Buffer, stereoPcm, ref peer.PlaybackScratch);
    }

    public void SetRadioPending(bool value)
    {
        radioPending = value;
        if (value) ResetVoiceActivity();
    }

    internal static void AddPlaybackSamples(BufferedWaveProvider target, ReadOnlySpan<short> stereoPcm,
        ref byte[]? scratch)
    {
        var pcmBytes = MemoryMarshal.AsBytes(stereoPcm);
        byte[] bytes;
        if (pcmBytes.Length > MaxReusablePlaybackBytes)
        {
            // Do not keep an abnormal frame alive for the lifetime of a peer.
            bytes = pcmBytes.ToArray();
        }
        else
        {
            if (scratch is null || scratch.Length < pcmBytes.Length)
                scratch = new byte[pcmBytes.Length];
            pcmBytes.CopyTo(scratch);
            bytes = scratch;
        }
        // BufferedWaveProvider copies the bytes synchronously into its own ring.
        target.AddSamples(bytes, 0, pcmBytes.Length);
    }

    public void SetPeerMix(string peerId, PeerVoiceMix mix, VoiceEffectTuning? tuning = null,
        double grit = 0, bool deathEchoActive = false, bool peerDead = false,
        long? deathEchoEvent = null, VoiceEffectTuning? deathEchoTuning = null, int bitStage = -1)
    {
        var peer = GetOrCreatePeerPlayback(peerId);
        peer.BitVoice.SetStage(tanukiAddonEnabled && mix.Audible ? bitStage : -1);
        peer.Volume.Volume = (float)Math.Clamp(mix.Gain, 0d, 2d);
        peer.Panning.Pan = (float)Math.Clamp(mix.Pan, -1d, 1d);
        peer.RokuroVoice.SetMix(mix.RokuroBody);
        peer.Muffle.Enabled = mix.Muffled && !mix.FixerLowpass;
        peer.FixerLowpass.Enabled = mix.FixerLowpass;
        peer.GluttonyLowpass.Enabled = mix.GluttonyLowpass;
        peer.RadioHighPass.Enabled = mix.RadioHighPass;
        peer.RadioEcho.Enabled = mix.RadioEcho;
        peer.CameraMuffle.Enabled = mix.CameraMuffled && !mix.FixerLowpass;
        peer.Effects.SetTuning(mix.Audible ? tuning ?? new VoiceEffectTuning() : new VoiceEffectTuning(),
            mix.Audible ? grit : 0, mix.Reverb && mix.Audible ? Math.Clamp(mix.ReverbStrength, 0, 100) / 100d : 0,
            immediate: !mix.Audible);
        peer.DeathEcho.Update(deathEchoActive, peerDead, deathEchoEvent,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), deathEchoTuning ?? new VoiceEffectTuning());
    }

    public void UpdateLocalMegaphoneRecording(NosMegaphoneState? entry, bool active) =>
        localMegaphoneRecording.Update(entry, tanukiAddonEnabled && active && !deafened, 1d);

    public void UpdatePeerDyingVoice(string peerId, NosDyingVoiceState? entry, bool active, bool near, double volume)
    {
        var peer = GetOrCreatePeerPlayback(peerId);
        peer.DyingVoiceRecording.Update(entry, tanukiAddonEnabled && active && !deafened, near, deafened ? 0d : volume,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public void ClearDyingVoiceRecordings()
    {
        lock (playbackGate)
            foreach (var peer in peerPlayback.Values) peer.DyingVoiceRecording.Cancel();
    }

    public void UpdatePeerMegaphoneRecording(string peerId, NosMegaphoneState? entry,
        bool active, double volume, bool gluttonyLowpass = false)
    {
        var peer = GetOrCreatePeerPlayback(peerId);
        peer.MegaphoneRecording.Update(entry, tanukiAddonEnabled && active && !deafened, volume, gluttonyLowpass);
    }

    public void UpdateInterviews(AmongUsState state)
    {
        var enabled = TanukiAddon.IsEnabled(state);
        if (tanukiAddonEnabled != enabled)
        {
            tanukiAddonEnabled = enabled;
            if (enabled)
            {
                playbackMixer.AddMixerInput(localMegaphoneRecording);
                playbackMixer.AddMixerInput(interviews);
                playbackMixer.AddMixerInput(parrots);
            }
            else
            {
                localMegaphoneRecording.Cancel();
                interviews.Clear();
                ClearDyingVoiceRecordings();
                playbackMixer.RemoveMixerInput(localMegaphoneRecording);
                playbackMixer.RemoveMixerInput(interviews);
                playbackMixer.RemoveMixerInput(parrots);
                parrots.Clear();
                parrotInputs.Clear();
                heroInputs.Clear();
                interviewInputs.Clear();
                Interlocked.Exchange(ref heroSpeech, null)?.Dispose();
                lock (playbackGate)
                    foreach (var peer in peerPlayback.Values)
                    {
                        peer.BitVoice.SetStage(-1);
                        peer.MegaphoneRecording.Cancel();
                    }
            }
        }
        if (!enabled) return;
        var local = state.Players.FirstOrDefault(p => p.IsLocal);
        Volatile.Write(ref interviewLocalId, local?.Id ?? -1);
        interviews.Update(state.NosInterviews, state.Mod == AmongUsModType.NebulaOnTheShip &&
            state.GameState is GameState.Tasks or GameState.Discussion,
            state.GameState == GameState.Discussion, !deafened && masterVolume > 0,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }
    public void UpdateParrots(int pid, AmongUsState state, bool commsBlocked)
    {
        lock (parrotGate)
        {
            if (disposed) return;
            bool active = TanukiAddon.IsEnabled(state) && state.GameState is GameState.Tasks or GameState.Discussion;
            if (!active)
            {
                // Inactive snapshots must not allocate timers or rebuild source histories.
                if (parrotState is not null)
                {
                    parrotTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                    parrots.Clear();
                    parrotInputs.Clear();
                }
                parrotState = null;
                parrotPid = 0;
                return;
            }
            parrotState = state; parrotPid = pid; parrotCommsBlocked = commsBlocked;
            parrotTimer ??= new Timer(_ => TickParrots(), null, Timeout.Infinite, Timeout.Infinite);
            parrotTimer.Change(100, 100);
            TickParrotsCore();
        }
    }
    private void TickParrots()
    {
        lock (parrotGate) if (!disposed) TickParrotsCore();
    }
    private void TickParrotsCore()
    {
        var state = parrotState;
        if (state == null) return;
        var profile = NosAddonLink.Shared.Current(parrotPid);
        if (profile == null) { parrots.SetAudible(false); parrots.DrainRequests(); return; }
        var local = state.Players.FirstOrDefault(p => p.IsLocal);
        if (local != null) parrots.SetSource(local.Id, !microphoneMuted && !deafened && !jammed && !radioPending, 1);
        parrots.Update(state, !deafened && masterVolume > 0 && !parrotCommsBlocked,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), profile.Read<NosParrotState>("parrots"));
        if (!state.IsHost || !profile.Host) { parrots.DrainRequests(); return; }
        foreach (var request in parrots.DrainRequests())
            NosAddonLink.Shared.Send(parrotPid, "parrot", new() { ["ownerId"] = request.Owner, ["birdId"] = request.Bird, ["sourceId"] = request.Source });
    }
    public void SetParrotPeer(string peer, int id, bool allowed, double volume)
    {
        if (!tanukiAddonEnabled)
        {
            parrotInputs.TryRemove(peer, out _);
            return;
        }
        if (parrotInputs.TryGetValue(peer, out var previous) && previous != id) parrots.SetSource(previous, false, 0);
        if (id < 0) { parrotInputs.TryRemove(peer, out _); return; }
        parrotInputs[peer] = id; parrots.SetSource(id, allowed, volume);
    }
    public void UpdateHeroSpeech(int pid, AmongUsState state, bool delegated = false)
    {
        if (!TanukiAddon.IsEnabled(state))
        {
            Interlocked.Exchange(ref heroSpeech, null)?.Dispose();
            return;
        }
        (heroSpeech ??= new NosHeroSpeech()).Update(pid, state, heroInputs.Values, delegated);
    }
    public void SetHeroPeer(string peerId, int id, bool alive)
    {
        if (tanukiAddonEnabled && alive) heroInputs[peerId] = id;
        else heroInputs.TryRemove(peerId, out _);
    }
    public void SetInterviewPeer(string peerId, int id, bool enabled)
    {
        if (tanukiAddonEnabled && enabled) interviewInputs[peerId] = id;
        else interviewInputs.TryRemove(peerId, out _);
    }

    public void RemovePeer(string peerId)
    {
        heroInputs.TryRemove(peerId, out _);
        interviewInputs.TryRemove(peerId, out _);
        if (parrotInputs.TryRemove(peerId, out var parrotId)) parrots.SetSource(parrotId, false, 0);
        lock (playbackGate)
        {
            if (peerPlayback.Remove(peerId, out var peer))
            {
                peer.MegaphoneRecording.Cancel();
                peer.DyingVoiceRecording.Cancel();
                playbackMixer.RemoveMixerInput(peer.Output);
                playbackMixer.RemoveMixerInput(peer.MegaphoneRecording);
                playbackMixer.RemoveMixerInput(peer.DyingVoiceRecording);
            }
        }
    }

    private PeerPlayback GetOrCreatePeerPlayback(string peerId)
    {
        lock (playbackGate)
        {
            if (peerPlayback.TryGetValue(peerId, out var existing))
            {
                return existing;
            }

            var buffer = new BufferedWaveProvider(PlaybackFormat)
            {
                BufferDuration = TimeSpan.FromMilliseconds(400),
                DiscardOnBufferOverflow = true,
                ReadFully = true
            };
            var mono = new StereoToMonoSampleProvider(buffer.ToSampleProvider())
            {
                LeftVolume = 0.5f,
                RightVolume = 0.5f
            };
            var bitVoice = new BitVoiceSampleProvider(mono);
            var tap = new RokuroVoiceTap(bitVoice);
            var tone = new TunedVoiceSampleProvider(tap);
            var muffle = new VentMuffleSampleProvider(tone);
            var fixerLowpass = new FixerLowpassSampleProvider(muffle);
            var gluttonyLowpass = new FixerLowpassSampleProvider(fixerLowpass, 450);
            var radioHighPass = new RadioHighPassSampleProvider(gluttonyLowpass);
            var cameraMuffle = new CameraMuffleSampleProvider(radioHighPass);
            var panning = new PanningSampleProvider(cameraMuffle);
            var volume = new VolumeSampleProvider(panning);
            var deathEcho = new NosDeathEchoSampleProvider(volume, separateTail: true);
            var effects = new VoiceEffectChain(deathEcho, toneProvider: tone);
            var radioEcho = new RadioEchoSampleProvider(effects.Output);
            var output = new RokuroVoiceSampleProvider(new BibiriTailMixSampleProvider(radioEcho, deathEcho), tap);
            var megaphoneRecording = new NosMegaphoneRecording();
            var dyingVoiceRecording = new NosDyingVoiceRecording();
            var created = new PeerPlayback(buffer, effects, muffle, fixerLowpass, gluttonyLowpass, radioHighPass,
                cameraMuffle, panning, volume, deathEcho, output, radioEcho,
                megaphoneRecording, dyingVoiceRecording, output, bitVoice);
            peerPlayback[peerId] = created;
            playbackMixer.AddMixerInput(output);
            playbackMixer.AddMixerInput(megaphoneRecording);
            playbackMixer.AddMixerInput(dyingVoiceRecording);
            return created;
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs args)
    {
        if (disposed || args.BytesRecorded <= 0)
        {
            return;
        }

        // ProcessCaptureFrame and its network callback consume the frame synchronously.
        // Reuse the capture frame rather than allocating one 20 ms array per callback.
        captureConverter.Push(args.Buffer.AsSpan(0, args.BytesRecorded), ProcessCaptureFrame, reuseFrame: true);
    }

    private void ProcessCaptureFrame(byte[] buffer)
    {
        if (disposed) return;
        microphoneProcessor.ProcessCapture(buffer);
        PublishVoiceRoleSample(buffer);
        var sensitivityEnabled = microphoneSensitivityEnabled;
        // The upstream VAD analyses the raw microphone before output gain.
        bool talking;
        lock (voiceDetector)
        {
            talking = voiceDetector.ProcessPcm16(buffer);
        }
        var gain = microphoneGain;
        if (gain != 1f)
        {
            for (var index = 0; index + 1 < buffer.Length; index += sizeof(short))
            {
                var sample = BitConverter.ToInt16(buffer, index);
                var adjusted = (short)Math.Clamp((int)Math.Round(sample * gain), short.MinValue, short.MaxValue);
                BitConverter.TryWriteBytes(buffer.AsSpan(index, sizeof(short)), adjusted);
            }
        }
        var audioAllowed = MicrophoneActivationPolicy.AllowsAudio(activationMode, pushToTalkPressed,
            microphoneMuted, deafened, jammed || radioPending);
        microphoneGate.Apply(buffer, audioAllowed, sensitivityEnabled, talking);
        var transmittedTalking = audioAllowed && talking;
        if (lastVadState != transmittedTalking)
        {
            lastVadState = transmittedTalking;
            onVadChanged(transmittedTalking);
        }

        if (tanukiAddonEnabled)
        {
            interviews.Record(Volatile.Read(ref interviewLocalId), MemoryMarshal.Cast<byte, short>(buffer), 1);
            parrots.Record(Volatile.Read(ref interviewLocalId), MemoryMarshal.Cast<byte, short>(buffer), 1, audioAllowed && !radioPending);
            heroSpeech?.Record(Volatile.Read(ref interviewLocalId), MemoryMarshal.Cast<byte, short>(buffer), 1, audioAllowed);
            localMegaphoneRecording.RecordMonoPcm16(buffer);
        }
        onCaptured(buffer);
    }

    private void PublishVoiceRoleSample(byte[] buffer)
    {
        if (!tanukiAddonEnabled || onVoiceRoleSample is null) return;
        var now = Environment.TickCount64;
        if (now - lastVoiceRoleSampleAt < 50) return;
        lastVoiceRoleSampleAt = lastVoiceRoleSampleAt == 0 || now - lastVoiceRoleSampleAt > 100
            ? now : lastVoiceRoleSampleAt + 50;
        double sum = 0d;
        for (var index = 0; index + 1 < buffer.Length; index += sizeof(short))
        {
            var sample = BitConverter.ToInt16(buffer, index) / 32768d;
            sum += sample * sample;
        }
        var rms = Math.Clamp(Math.Sqrt(sum / Math.Max(1, buffer.Length / sizeof(short))), 0d, 1d);
        var active = MicrophoneActivationPolicy.AllowsAudio(activationMode, pushToTalkPressed,
            microphoneMuted, deafened, jammed || radioPending);
        onVoiceRoleSample(rms, active);
    }

    public static void PrintDevices()
    {
        Console.WriteLine("入力デバイス:");
        for (var index = 0; index < WaveInEvent.DeviceCount; index++)
        {
            Console.WriteLine($"  {index}: {WaveInEvent.GetCapabilities(index).ProductName} " +
                $"(既定 {MicrophoneCaptureRate.Choose(index, false)} Hz)");
        }

        if (WaveInEvent.DeviceCount == 0)
        {
            Console.WriteLine("  （見つかりません）");
        }

        Console.WriteLine("出力デバイス:");
        var outputDeviceCount = checked((int)waveOutGetNumDevs());
        for (var index = 0; index < outputDeviceCount; index++)
        {
            var result = waveOutGetDevCaps(
                checked((nuint)index),
                out var capabilities,
                Marshal.SizeOf<WaveOutCapabilities>());
            Console.WriteLine(result == 0
                ? $"  {index}: {capabilities.ProductName}"
                : $"  {index}: （名前を取得できません: WinMM {result}）");
        }

        if (outputDeviceCount == 0)
        {
            Console.WriteLine("  （見つかりません）");
        }
    }

    public static IReadOnlyList<AudioDeviceInfo> GetInputDevices() =>
        Enumerable.Range(0, WaveInEvent.DeviceCount)
            .Select(index => new AudioDeviceInfo(index, WaveInEvent.GetCapabilities(index).ProductName))
            .ToArray();

    public static IReadOnlyList<AudioDeviceInfo> GetOutputDevices()
    {
        var devices = new List<AudioDeviceInfo>();
        var count = checked((int)waveOutGetNumDevs());
        for (var index = 0; index < count; index++)
        {
            var result = waveOutGetDevCaps(
                checked((nuint)index),
                out var capabilities,
                Marshal.SizeOf<WaveOutCapabilities>());
            devices.Add(new AudioDeviceInfo(index, result == 0 ? capabilities.ProductName : $"出力デバイス {index}"));
        }
        return devices;
    }

    private static void ValidateDeviceNumbers(int inputDevice, int outputDevice)
    {
        if (inputDevice < 0 || inputDevice >= WaveInEvent.DeviceCount)
        {
            throw new ArgumentOutOfRangeException(nameof(inputDevice), $"入力デバイス {inputDevice} は存在しません。");
        }

        var outputDeviceCount = checked((int)waveOutGetNumDevs());
        if (outputDevice < 0 || outputDevice >= outputDeviceCount)
        {
            throw new ArgumentOutOfRangeException(nameof(outputDevice), $"出力デバイス {outputDevice} は存在しません。");
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        heroSpeech?.Dispose();
        heroInputs.Clear();
        interviews.Clear();
        parrotTimer?.Dispose();
        lock (parrotGate) { parrotState = null; parrots.Clear(); }
        parrotInputs.Clear();
        interviewInputs.Clear();
        lock (playbackGate)
            foreach (var peer in peerPlayback.Values) peer.DyingVoiceRecording.Cancel();
        capture.DataAvailable -= OnDataAvailable;
        try { capture.StopRecording(); }
        finally { DisposePlaybackAndCapture(); }
    }

    private void DisposePlaybackAndCapture()
    {
        try { playback.Stop(); }
        finally { DisposeCaptureAndPlayback(); }
    }

    private void DisposeCaptureAndPlayback()
    {
        try { capture.Dispose(); }
        finally
        {
            try { playback.Dispose(); }
            finally { microphoneProcessor.Dispose(); }
        }
    }

    private sealed class RenderReferenceSampleProvider(
        ISampleProvider source, MicrophoneProcessor processor) : ISampleProvider
    {
        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            var read = source.Read(buffer, offset, count);
            processor.SubmitPlayback(buffer, offset, read);
            return read;
        }
    }

    private sealed record PeerPlayback(
        BufferedWaveProvider Buffer,
        VoiceEffectChain Effects,
        VentMuffleSampleProvider Muffle,
        FixerLowpassSampleProvider FixerLowpass,
        FixerLowpassSampleProvider GluttonyLowpass,
        RadioHighPassSampleProvider RadioHighPass,
        CameraMuffleSampleProvider CameraMuffle,
        PanningSampleProvider Panning,
        VolumeSampleProvider Volume,
        NosDeathEchoSampleProvider DeathEcho,
        ISampleProvider Output,
        RadioEchoSampleProvider RadioEcho,
        NosMegaphoneRecording MegaphoneRecording,
        NosDyingVoiceRecording DyingVoiceRecording,
        RokuroVoiceSampleProvider RokuroVoice,
        BitVoiceSampleProvider BitVoice)
    {
        internal readonly object PlaybackWriteGate = new();
        internal byte[]? PlaybackScratch;
    }

}

// WinMM normally delivers 20 ms blocks, but stopped/irregular callbacks may be
// shorter. Retain their bytes so DSP, VAD and Opus see complete frames only.
internal sealed class Pcm16CaptureFramer
{
    private byte[] pending = new byte[MicrophoneProcessor.BytesPerFrame];
    private int pendingLength;

    public void Push(ReadOnlySpan<byte> input, Action<byte[]> onFrame, bool reuseFrame = false)
    {
        while (!input.IsEmpty)
        {
            var copied = Math.Min(input.Length, pending.Length - pendingLength);
            input[..copied].CopyTo(pending.AsSpan(pendingLength));
            pendingLength += copied;
            input = input[copied..];
            if (pendingLength != pending.Length) continue;
            pendingLength = 0;
            if (reuseFrame)
            {
                // The callback must finish with this buffer before Push continues.
                onFrame(pending);
            }
            else
            {
                var complete = pending;
                pending = new byte[MicrophoneProcessor.BytesPerFrame];
                onFrame(complete);
            }
        }
    }
}

internal sealed record AudioDeviceInfo(int Id, string Name)
{
    public override string ToString() => $"{Id}: {Name}";
}
