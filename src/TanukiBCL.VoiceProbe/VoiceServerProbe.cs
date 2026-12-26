using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using SocketIOClient;
using SocketIOClient.Transport;
using TanukiBCL.VoiceProbe.GameMemory;

namespace TanukiBCL.VoiceProbe;

internal sealed class VoiceServerProbe : IAsyncDisposable
{
    private readonly ProbeOptions options;
    private readonly string label;
    private readonly bool receiveOnly;
    private readonly SocketIOClient.SocketIO socket;
    private readonly TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource peerVerified = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<AudioTestResult> audioVerified = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly WebRtcPeerManager peerManager;
    private readonly ConcurrentDictionary<string, int> peerClientIds = new();
    private readonly ConcurrentDictionary<string, int> stalledReconnectAttempts = new();
    private readonly ConcurrentDictionary<string, int> failedReconnectAttempts = new();
    private int automaticPeerRecoveryCount;
    private readonly object peerOperationGateLock = new();
    private readonly Dictionary<string, PeerOperationGate> peerOperationGates = [];
    private int inFlightPeerOperations;
    private TaskCompletionSource peerOperationsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, byte> pendingOfferFallbacks = new();
    private readonly ConcurrentDictionary<int, RadioStatus> impostorRadioStates = new();
    private readonly ConcurrentDictionary<int, NosRadioReport> nosRadioReports = new();
    private readonly ConcurrentDictionary<int, (int ClientId, bool Active, DateTimeOffset ReceivedAt)> nosPseudocideReports = new();
    private readonly ConcurrentDictionary<string, string> peerAppVersions = new();
    private readonly ConcurrentDictionary<string, SpeechPeer> peerSpeechPlatforms = new();
    private int? lastSpeechHost;
    private DateTimeOffset appVersionSentAt;
    private string appVersionSession = string.Empty;
    private string versionWarning = string.Empty;
    private readonly AirshipSpawnFallback airshipSpawnFallback = new();
    private AmongUsState? currentGameState;
    private AmongUsMemoryReaderService? gameReader;
    private readonly SemaphoreSlim gameStateGate = new(1, 1);
    private readonly CancellationTokenSource lifetimeCancellation = new();
    private readonly CancellationToken lifetimeToken;
    private readonly object disposalGate = new();
    private Task? disposalTask;
    private long serverConnectionVersion;
    private long joinedConnectionVersion = -1;
    private volatile TaskCompletionSource currentConnectionReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string currentJoinedLobby = "MENU";
    private string lastPublishedPublicLobbySignature = string.Empty;
    private string lastMixSignature = string.Empty;
    private SpatialVoiceSettings spatialVoiceSettings = new();
    private bool spatialAudioEnabled = true;
    private volatile bool mobileHostEnabled = true;
    private volatile bool mobileRunning;
    private DateTimeOffset lastMobileFrameSentAt;
    private IReadOnlyDictionary<int, PlayerAudioConfig> playerConfigs = new Dictionary<int, PlayerAudioConfig>();
    private LobbySettings ownLobbySettings = new();
    private LobbySettings activeLobbySettings = new();
    private volatile bool hasActiveLobbySettings;
    private int? hostClientId;
    private AudioDeviceSession? audioSession;
    private readonly NosVoiceRoleSender nosVoiceRoleSender = new();
    private readonly NosHostVoiceAdmission nosHostVoiceAdmission = new();
    private readonly NosHostVoiceRelay nosHostVoiceRelay = new();
    private bool microphoneMuted;
    private bool deafened;
    private double masterVolume = 100d;
    private int voiceEffectStrength = 100;
    private VoiceEffectStrengths localVoiceEffectStrengths = new();
    private double crewVolumeAsGhost = 1d;
    private double ghostVolumeAsImpostor = 0.1d;
    private double microphoneGain = 100d;
    private bool echoCancellation = true;
    private bool noiseSuppression = true;
    private bool autoGainControl;
    private bool microphoneSensitivityEnabled;
    private double microphoneSensitivity = 0.15d;
    private MicrophoneActivationMode microphoneActivationMode;
    private bool pushToTalkPressed;
    private readonly object radioTransmitGate = new();
    private readonly HeldNosRadio heldNosRadio = new();
    private bool nosRadioPending;
    private volatile bool impostorRadioTransmitting;
    private int? localRadioKind;
    private volatile bool localVadTalking;
    private volatile bool localVadHidden;
    private long impostorRadioVersion;
    private DateTimeOffset lastRadioStatusSentAt;
    private string nosRadioSession = string.Empty;
    private string lastNosRadioSignature = string.Empty;
    private DateTimeOffset lastNosRadioSentAt;
    private string nosPseudocideSession = string.Empty;
    private bool? lastNosPseudocideSent;
    private DateTimeOffset lastNosPseudocideSentAt;
    private bool tohLobbyEnabled;
    private string tohLobbyCode = string.Empty;
    private TohRoleData? tohRoleOverride;
    private DateTimeOffset tohRoleReceivedAt;
    private DateTimeOffset tohCatalogReceivedAt;
    private List<TohRoleDefinition> tohRoleCatalog = [];
    private Dictionary<(int PlayerId, int ClientId), bool> tohImpostors = [];
    private int tohReportHostClientId;
    private DateTimeOffset lastTohLobbySentAt;
    private string lastTohLobbySignature = string.Empty;
    private string lastTohRosterSignature = string.Empty;
    private readonly HashSet<string> tohRosterRecipients = [];
    private volatile bool tohPeerNeedsSync;
    private readonly Dictionary<int, string> tohGameStartNames = [];
    private readonly Dictionary<int, string> tohLobbyNames = [];
    private readonly ConcurrentDictionary<string, (string Signature, DateTimeOffset SentAt)> tohRoleSent = new();
    private readonly ObsOverlayPayloadCache obsPayloadCache = new();
    internal ObsCaptions? Captions { get; init; }
    private string obsSecret = string.Empty;

    public VoiceServerProbe(ProbeOptions options, string label = "probe", bool receiveOnly = false,
        bool sendDiagnosticProbe = true)
    {
        this.options = options;
        this.label = label;
        this.receiveOnly = receiveOnly;
        lifetimeToken = lifetimeCancellation.Token;
        peerOperationsDrained.TrySetResult();
        socket = new SocketIOClient.SocketIO(options.Server, new SocketIOOptions
        {
            Transport = TransportProtocol.WebSocket,
            Reconnection = true,
            ReconnectionAttempts = 3,
            ReconnectionDelay = 500,
            ReconnectionDelayMax = 2_000,
            ConnectionTimeout = TimeSpan.FromSeconds(10)
        });
        peerManager = new WebRtcPeerManager(label, SendSignalAsync,
            sendTestTone: sendDiagnosticProbe && !options.LiveAudio && !options.AutoRadioTone, natFix: options.NatFix,
            testToneTarget: options.ExpectedPeerClientId is int expectedClientId
                ? socketId => peerClientIds.TryGetValue(socketId, out var clientId) && clientId == expectedClientId
                : null,
            traceDtlsRecords: options.DtlsTrace, turnTcp: options.TurnTcp,
            activeSctpAnswer: options.ActiveSctpAnswer);
        peerManager.PeerVerified += socketId =>
        {
            tohPeerNeedsSync = true;
            Log("OK", $"P2P双方向通信成功 peer={socketId}");
            peerVerified.TrySetResult();
            if (IsCurrentHost)
            {
                SendLobbySettingsToPeer(socketId);
            }
        };
        peerManager.AudioVerified += (socketId, result) =>
        {
            Log("OK", $"Opus音声検証成功 peer={socketId} rms={result.Rms:0.000} frequency={result.FrequencyHz:0.0}Hz");
            audioVerified.TrySetResult(result);
            if (peerClientIds.TryGetValue(socketId, out var clientId))
            {
                PeerAudioVerified?.Invoke(clientId, result);
            }
        };
        peerManager.PcmReceived += (socketId, pcm) =>
        {
            if (Captions is { Enabled: true } && peerClientIds.TryGetValue(socketId, out var captionId))
                CaptureCaption(captionId, pcm, 2, audioSession?.PeerAudible(socketId) == true);
            audioSession?.SubmitPlayback(socketId, pcm);
            if (peerClientIds.TryGetValue(socketId, out var clientId))
            {
                PeerPcmReceived?.Invoke(clientId, pcm);
            }
        };
        peerManager.EncodedAudioReceived += (socketId, length) =>
        {
            if (peerClientIds.TryGetValue(socketId, out var clientId))
                PeerEncodedAudioReceived?.Invoke(clientId, length);
        };
        peerManager.EncodedAudioPacketReceived += (socketId, packet) =>
        {
            if (PeerEncodedAudioPacketReceived is not null &&
                peerClientIds.TryGetValue(socketId, out var clientId))
                PeerEncodedAudioPacketReceived.Invoke(clientId, packet);
        };
        peerManager.PeerDataReceived += ApplyPeerData;
        peerManager.PeerDataChannelOpened += remoteSocketId =>
        {
            stalledReconnectAttempts.TryRemove(remoteSocketId, out _);
            failedReconnectAttempts.TryRemove(remoteSocketId, out _);
            // A normal live session does not exchange the diagnostic probe/ack
            // that raises PeerVerified. Send the host settings as soon as this
            // data channel opens, including after either peer reconnects.
            if (IsCurrentHost)
                SendLobbySettingsToPeer(remoteSocketId);
            SendNosRadioReportToPeer(remoteSocketId);
            SendNosPseudocideToPeer(remoteSocketId);
            appVersionSentAt = default;
            if (peerClientIds.TryGetValue(remoteSocketId, out var clientId))
            {
                PeerConnectionStatusChanged?.Invoke(clientId, "data-ready");
            }
        };
        peerManager.PeerDataChannelStalled += (remoteSocketId, peerInstanceId) =>
        {
            _ = RunPeerOperationAsync(() => RecoverStalledPeerAsync(remoteSocketId, peerInstanceId));
        };
        peerManager.PeerConnectionFailed += (remoteSocketId, peerInstanceId) =>
        {
            if (string.CompareOrdinal(socket.Id, remoteSocketId) < 0)
            {
                _ = RunPeerOperationAsync(() => RecoverFailedPeerAsync(remoteSocketId, peerInstanceId));
            }
        };
        peerManager.PeerConnectionStateChanged += (remoteSocketId, state) =>
        {
            if (peerClientIds.TryGetValue(remoteSocketId, out var clientId))
            {
                PeerConnectionStatusChanged?.Invoke(clientId, state.ToString());
            }
        };
        peerManager.PeerQualityChanged += (remoteSocketId, quality) =>
        {
            if (peerClientIds.TryGetValue(remoteSocketId, out var clientId))
            {
                PeerQualityChanged?.Invoke(clientId, quality);
            }
        };
        peerManager.TestToneSent += remoteSocketId =>
        {
            if (peerClientIds.TryGetValue(remoteSocketId, out var clientId))
            {
                PeerTestToneSent?.Invoke(clientId);
            }
        };

        RegisterHandlers();
    }

    public Task Connected => connected.Task;

    public Task PeerVerified => peerVerified.Task;

    internal int AutomaticPeerRecoveryCount => Volatile.Read(ref automaticPeerRecoveryCount);

    internal (long Current, long PerFrameCopy) VerifyConnectedBroadcastAllocations() =>
        peerManager.VerifyConnectedBroadcastAllocations();

    public Task<AudioTestResult> AudioVerified => audioVerified.Task;

    public event Action<AmongUsState>? GameStateApplied;

    /// <summary>3.2.9 version mismatch and older-side update notice; empty when none.</summary>
    public event Action<string>? VersionWarningChanged;

    /// <summary>Release version advertised to peers (X.Y.Z). Empty disables the exchange.</summary>
    public string AppVersion { get; init; } = string.Empty;

    /// <summary>Optional WPF renderer for v3.2.14 NoS images sent to the browser.</summary>
    public Func<AmongUsState, MobileCosmeticFrame>? ObsFrameProvider { get; init; }
    public Func<AmongUsState, MobileCosmeticFrame>? MobileFrameProvider { get; init; }
    public Action<IReadOnlyList<string>?>? MobileCosmeticsRequested { get; init; }

    public string VersionWarning => versionWarning;

    public event Action<LobbySettings?>? LobbySettingsChanged;

    public event Action<int, PeerVoiceMix>? PeerMixChanged;

    public event Action<int, AudioTestResult>? PeerAudioVerified;

    public event Action<int, short[]>? PeerPcmReceived;

    public event Action<int, int>? PeerEncodedAudioReceived;

    internal event Action<int, ReadOnlyMemory<byte>>? PeerEncodedAudioPacketReceived;

    public bool IsCloneTalking(int playerId) => audioSession?.IsCloneTalking(playerId) == true;
    public event Action<bool>? LocalVadChanged;

    public event Action<int, bool>? PeerVadChanged;

    public event Action<int>? LocalAudioFrameSent;

    public event Action<string>? ConnectionStatusChanged;

    public event Action<ConnectionQuality?>? ServerQualityChanged;

    public event Action<int, string>? PeerConnectionStatusChanged;

    public event Action<int, ConnectionQuality>? PeerQualityChanged;

    public event Action<int>? PeerTestToneSent;

    public event Action<int, TohRoleData?>? TohRoleReportReceived;

    public event Action<bool>? ImpostorRadioTransmitChanged;

    public event Action<bool>? ImpostorRadioAvailabilityChanged;

    public bool CanUseImpostorRadio =>
        currentGameState is { GameState: GameState.Tasks or GameState.Discussion } state &&
        state.Players.Any(player => player.IsLocal && !player.IsDead && CanUseRadio(state, player));

    public int? CurrentNosRadioKind
    {
        get { lock (radioTransmitGate) return localRadioKind; }
    }

    internal bool IsNosRadioPending => nosRadioPending;

    public bool IsRemoteRadioVisible(int clientId)
    {
        var state = currentGameState;
        return state is not null && RadioVisibilityPolicy.IsVisible(state, activeLobbySettings,
            clientId, IsImpostorRadioActive(clientId),
            (sender, listener) => CanHearNosRadio(state, sender, listener));
    }

    public LobbySettings? CurrentLobbySettings =>
        hasActiveLobbySettings && currentJoinedLobby != "MENU" &&
        Volatile.Read(ref joinedConnectionVersion) == Volatile.Read(ref serverConnectionVersion)
            ? activeLobbySettings : null;

    public bool IsPeerPresent(int clientId) =>
        peerClientIds.Any(peer => peer.Value == clientId);

    public bool IsPeerDataReady(int clientId) =>
        peerClientIds.Any(peer => peer.Value == clientId && peerManager.HasReadyPeer(peer.Key));

    internal static bool IsOwnClientPeer(AmongUsState state, int peerClientId) =>
        state.ClientId == peerClientId;

    internal bool IsPeerSocketPresent(string socketId) => peerClientIds.ContainsKey(socketId);

    private void CaptureCaption(int? clientId, ReadOnlySpan<short> pcm, int channels, bool audible)
    {
        var state = currentGameState;
        if (state is null || currentJoinedLobby == "MENU" || !socket.Connected ||
            state.GameState is GameState.Menu or GameState.Unknown) return;
        var player = state.Players.FirstOrDefault(player => !player.Disconnected &&
            (clientId is null ? player.IsLocal : player.ClientId == clientId && !player.IsLocal));
        if (player is null) return;
        if (!audible) { Captions?.Reset(player.Id, player.ClientId); return; }
        Captions?.Push(player.Id, player.ClientId, player.Name,
            ObsOverlayWire.CaptionColor(state, player.ColorId), pcm, channels);
    }

    public void PublishObsOverlay(string? secret, AmongUsState state,
        IReadOnlyDictionary<int, ObsPeerState> peers, bool localTalking, bool localUsingRadio,
        IReadOnlyList<ObsPlayerAppearance>? appearances = null, string? assetSession = null)
    {
        if (!socket.Connected || secret is not { Length: 9 } || state.Players.Count == 0 ||
            ((state.GameState is GameState.Unknown or GameState.Menu) &&
             state.OldGameState == state.GameState))
            return;
        Volatile.Write(ref obsSecret, secret);
        var outfits = !state.MixupSabotaged && state.Mod is (AmongUsModType.SuperNewRoles or AmongUsModType.NebulaOnTheShip)
            ? ObsFrameProvider?.Invoke(state) : null;
        var data = obsPayloadCache.BuildIfChanged(secret, state, peers, localTalking, localUsingRadio,
            appearances, assetSession, outfits: outfits);
        if (data is null) return;
        _ = RunPeerOperationAsync(() => socket.EmitAsync("signal", new { to = secret, data = data.Value })
            .WaitAsync(lifetimeToken));
    }

    public event Action<string, string[]>? ObsCosmeticsRequested;

    public void SendObsCosmetic(string recipient, string source, string png)
    {
        if (!socket.Connected || string.IsNullOrEmpty(Volatile.Read(ref obsSecret)) ||
            !IsObsSkinSource(source) || !png.StartsWith("data:image/png;base64,", StringComparison.Ordinal) ||
            png.Length > 750_000) return;
        _ = RunPeerOperationAsync(() => socket.EmitAsync("signal", new
        {
            to = recipient, data = new { type = "obs-cosmetic", source, png }
        }).WaitAsync(lifetimeToken));
    }

    private static bool IsObsSkinSource(string source) => source.Length <= 512 &&
        (source.StartsWith("nos-cosmetic://image/", StringComparison.Ordinal) ||
         source.StartsWith("snr-cosmetic://skin/", StringComparison.Ordinal));

    private bool IsCurrentHost => currentGameState?.IsHost ?? options.IsHost;

    public void SetOwnLobbySettings(LobbySettings settings)
    {
        ownLobbySettings = settings.Normalize();
        if (!IsCurrentHost)
        {
            return;
        }

        ApplyLobbySettings(ownLobbySettings);
        BroadcastLobbySettings();
        _ = RunPeerOperationAsync(PublishPublicLobbyForCurrentStateAsync);
    }

    private async Task PublishPublicLobbyForCurrentStateAsync()
    {
        await gameStateGate.WaitAsync(lifetimeToken);
        try
        {
            if (currentGameState is { } state)
                await PublishPublicLobbyIfChangedAsync(state);
        }
        finally
        {
            gameStateGate.Release();
        }
    }

    private async Task PublishPublicLobbyIfChangedAsync(AmongUsState state)
    {
        if (!state.IsHost || state.GameState is GameState.Menu or GameState.Unknown ||
            state.LobbyCode is "" or "MENU" || !socket.Connected ||
            !string.Equals(currentJoinedLobby, state.LobbyCode, StringComparison.Ordinal) ||
            Volatile.Read(ref joinedConnectionVersion) != Volatile.Read(ref serverConnectionVersion))
            return;

        var payload = PublicLobbyAnnouncement.Build(state, activeLobbySettings);
        var signature = $"{Volatile.Read(ref serverConnectionVersion)}|{state.LobbyCode}|{JsonSerializer.Serialize(payload)}";
        if (signature == lastPublishedPublicLobbySignature) return;
        await socket.EmitAsync("lobby", state.LobbyCode, payload).WaitAsync(lifetimeToken);
        lastPublishedPublicLobbySignature = signature;
    }

    public bool SetImpostorRadioTransmitting(bool active, int kind = NosRadioRules.ImpostorKind,
        bool preserveHeldNosRadio = false)
    {
        if (!active && !preserveHeldNosRadio)
        {
            nosRadioPending = false;
            audioSession?.SetRadioPending(false);
        }
        var state = currentGameState;
        if (active && (!CanUseImpostorRadio || !CanUseLocalRadioKind(state, kind)))
        {
            return false;
        }

        lock (radioTransmitGate)
        {
            var selected = active && state?.Mod == AmongUsModType.NebulaOnTheShip ? kind : (int?)null;
            if (!active && !preserveHeldNosRadio) heldNosRadio.Clear();
            if (impostorRadioTransmitting == active && localRadioKind == selected)
            {
                return true;
            }
            impostorRadioTransmitting = active;
            localRadioKind = selected;
            impostorRadioVersion = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), impostorRadioVersion + 1);
        }

        SendImpostorRadioStatus();
        if (socket.Connected)
        {
            _ = socket.EmitAsync("VAD", !active && !localVadHidden && localVadTalking);
        }
        ImpostorRadioTransmitChanged?.Invoke(active);
        return true;
    }

    public void SetNosRadioPressed(int kind, bool pressed)
    {
        if (currentGameState?.Mod != AmongUsModType.NebulaOnTheShip) return;
        if (kind is not (NosRadioRules.ImpostorKind or NosRadioRules.JackalKind)) return;
        lock (radioTransmitGate)
        {
            heldNosRadio.Set(kind, pressed);
        }
        RefreshHeldNosRadio();
        if (!pressed)
        {
            lock (radioTransmitGate)
            {
                if (heldNosRadio.Kind.HasValue) return;
            }
            SetImpostorRadioTransmitting(false);
        }
    }

    private void RefreshHeldNosRadio()
    {
        var state = currentGameState;
        int? heldKind;
        lock (radioTransmitGate) heldKind = heldNosRadio.Kind;
        if (!heldKind.HasValue && !nosRadioPending) return;

        var local = state?.Players.FirstOrDefault(player => player.IsLocal);
        if (state?.Mod != AmongUsModType.NebulaOnTheShip ||
            state.GameState is not (GameState.Tasks or GameState.Discussion) ||
            local is null || local.IsDead || local.Disconnected ||
            (heldKind.HasValue && !NosRadioRules.IsEnabled(heldKind.Value, activeLobbySettings)))
        {
            lock (radioTransmitGate) heldNosRadio.Clear();
            audioSession?.SetRadioPending(false);
            nosRadioPending = false;
            if (impostorRadioTransmitting) SetImpostorRadioTransmitting(false);
            return;
        }

        if (heldKind.HasValue && CanUseLocalRadioKind(state, heldKind.Value))
        {
            // Turn the radio on before unmasking capture, so no proximity voice escapes.
            if (SetImpostorRadioTransmitting(true, heldKind.Value))
            {
                audioSession?.SetRadioPending(false);
                nosRadioPending = false;
            }
            return;
        }

        // Keep the hotkey held through a temporary missing RadioData snapshot.
        // Capture is muted before the radio is dropped to prevent proximity leakage.
        nosRadioPending = heldKind.HasValue;
        audioSession?.SetRadioPending(nosRadioPending);
        if (impostorRadioTransmitting)
            SetImpostorRadioTransmitting(false, preserveHeldNosRadio: true);
    }

    public void ApplyGameState(AmongUsState state)
    {
        // A shutdown snapshot can retain the NoS phase before its player list is available.
        state.Players ??= [];
        airshipSpawnFallback.Update(state, DateTimeOffset.UtcNow);
        if (state.LobbyCode != tohLobbyCode || state.GameState == GameState.Menu)
        {
            tohLobbyCode = state.LobbyCode;
            tohLobbyEnabled = false;
            tohRoleOverride = null;
            tohRoleReceivedAt = default;
            tohCatalogReceivedAt = default;
            tohRoleCatalog = [];
            tohImpostors.Clear();
            tohReportHostClientId = state.HostId;
            lastTohLobbySentAt = default;
            lastTohLobbySignature = string.Empty;
            lastTohRosterSignature = string.Empty;
            tohRosterRecipients.Clear();
            tohGameStartNames.Clear();
            tohLobbyNames.Clear();
            tohRoleSent.Clear();
        }
        if (state.GameState == GameState.Lobby)
            CaptureTohLobbyNames(state);
        if (state.IsHost && state.Mod == AmongUsModType.TownOfHostForE &&
            state.GameState is GameState.Tasks or GameState.Discussion &&
            tohGameStartNames.Count == 0)
            CaptureTohStartNames(state);
        if (!state.IsHost && tohLobbyEnabled)
            ApplyTohClientOverride(state);
        if (currentGameState?.LobbyCode != state.LobbyCode ||
            state.GameState is GameState.Menu or GameState.Unknown)
        {
            mobileRunning = false;
            lastMobileFrameSentAt = default;
        }
        currentGameState = state;
        if (!TanukiAddon.IsEnabled(state))
        {
            nosVoiceRoleSender.Dispose();
            nosHostVoiceRelay.Dispose();
        }
        audioSession?.UpdateInterviews(state);
        audioSession?.UpdateParrots(options.GameProcessId ?? 0, state, spatialVoiceSettings.CommsSabotage && state.CommsSabotaged && state.Players.FirstOrDefault(p => p.IsLocal)?.IsImpostor != true);
        if (state.Mod != AmongUsModType.NebulaOnTheShip || state.GameState is not (GameState.Tasks or GameState.Discussion))
            audioSession?.ClearDyingVoiceRecordings();
        var localPlayer = state.Players.FirstOrDefault(player => player.IsLocal);
        audioSession?.UpdateLocalMegaphoneRecording(
            state.NosMegaphones.FirstOrDefault(entry => entry.PlayerId == localPlayer?.Id),
            state.Mod == AmongUsModType.NebulaOnTheShip && state.GameState == GameState.Tasks &&
            localPlayer is { Disconnected: false });
        UpdateLocalJamming();
        UpdateLocalVadVisibility();
        SyncNosRadioReports(state);
        SyncNosPseudocide(state);
        SyncAppVersion(state);
        audioSession?.UpdateHeroSpeech(options.GameProcessId ?? 0, state, DelegatedToHost(state));
        SyncTohReports(state);
        if (state.HostId > 0)
        {
            hostClientId = state.HostId;
        }
        RefreshHeldNosRadio();
        if (options.AutoRadioTone && !impostorRadioTransmitting && !nosRadioPending && CanUseImpostorRadio)
        {
            SetImpostorRadioTransmitting(true);
        }
        if (impostorRadioTransmitting && (!CanUseImpostorRadio ||
            !CanUseLocalRadioKind(state, localRadioKind ?? NosRadioRules.ImpostorKind)))
        {
            SetImpostorRadioTransmitting(false, preserveHeldNosRadio: nosRadioPending);
        }
        else if (impostorRadioTransmitting && DateTimeOffset.UtcNow - lastRadioStatusSentAt >= TimeSpan.FromSeconds(1))
        {
            SendImpostorRadioStatus();
        }
        GameStateApplied?.Invoke(state);
        ImpostorRadioAvailabilityChanged?.Invoke(CanUseImpostorRadio);
        RefreshPeerMixes();
    }

    private void CaptureTohLobbyNames(AmongUsState state)
    {
        tohGameStartNames.Clear();
        tohLobbyNames.Clear();
        if (!state.IsHost || state.Mod != AmongUsModType.TownOfHostForE) return;
        foreach (var player in state.Players.Where(player => !player.Disconnected &&
            player.ClientId >= 0 && player.Name.Length <= 100))
            tohLobbyNames[player.ClientId] = player.Name;
    }

    private void CaptureTohStartNames(AmongUsState state)
    {
        if (tohLobbyNames.Count > 0)
        {
            foreach (var (id, name) in tohLobbyNames) tohGameStartNames[id] = name;
            return;
        }
        if (state.HostId != tohReportHostClientId)
        {
            tohReportHostClientId = state.HostId;
            tohRoleOverride = null;
            tohRoleReceivedAt = default;
            tohCatalogReceivedAt = default;
            tohRoleCatalog = [];
            tohImpostors.Clear();
            tohLobbyEnabled = false;
        }
        if (!state.IsHost && tohCatalogReceivedAt != default &&
            DateTimeOffset.UtcNow - tohCatalogReceivedAt > TimeSpan.FromSeconds(5))
        {
            tohRoleCatalog = [];
            tohCatalogReceivedAt = default;
        }
        foreach (var player in state.Players.Where(player => !player.Disconnected &&
            player.ClientId >= 0 && player.Name.Length <= 100))
            tohGameStartNames[player.ClientId] = player.Name;
    }

    private void ApplyTohClientOverride(AmongUsState state)
    {
        state.Mod = AmongUsModType.TownOfHostForE;
        state.TohRoleCatalog = tohRoleCatalog;
        if (state.GameState is not (GameState.Tasks or GameState.Discussion)) return;
        foreach (var player in state.Players)
        {
            if (!tohGameStartNames.TryGetValue(player.ClientId, out var name)) continue;
            player.Name = name;
            player.AppearanceName = name;
        }
        var fresh = DateTimeOffset.UtcNow - tohRoleReceivedAt < TimeSpan.FromSeconds(5);
        foreach (var player in state.Players)
            player.TohImpostor = fresh && tohImpostors.TryGetValue((player.Id, player.ClientId), out var impostor)
                ? impostor : null;
        var local = state.Players.FirstOrDefault(player => player.IsLocal);
        if (local is not null && fresh)
            local.TohRole = tohRoleOverride;
    }

    private void ClearTohHostReports()
    {
        tohRoleOverride = null;
        tohRoleReceivedAt = default;
        tohCatalogReceivedAt = default;
        tohRoleCatalog = [];
        tohImpostors.Clear();
    }

    public void SetExpectedHostClientId(int clientId)
    {
        if (clientId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(clientId));
        }
        hostClientId = clientId;
    }

    public void SetMicrophoneMuted(bool muted)
    {
        microphoneMuted = muted;
        audioSession?.SetMicrophoneMuted(muted);
    }

    private void UpdateLocalJamming() =>
        audioSession?.SetJammed(LocalJammingPolicy.IsJammed(currentGameState, activeLobbySettings));

    private void UpdateLocalVadVisibility()
    {
        var hidden = LocalVadVisibilityPolicy.IsHidden(currentGameState, activeLobbySettings);
        if (localVadHidden == hidden) return;
        localVadHidden = hidden;
        var visibleTalking = !hidden && localVadTalking;
        LocalVadChanged?.Invoke(visibleTalking);
        if (socket.Connected)
            _ = socket.EmitAsync("VAD", visibleTalking && !impostorRadioTransmitting);
    }

    public void SetMasterVolume(double volumePercent)
    {
        masterVolume = Math.Clamp(volumePercent, 0d, 200d);
        audioSession?.SetMasterVolume(masterVolume);
    }

    public void SetVoiceEffectStrength(int strengthPercent)
    {
        voiceEffectStrength = Math.Clamp(strengthPercent, 0, 100);
        RefreshPeerMixes();
    }

    public void SetLocalVoiceEffectStrengths(VoiceEffectStrengths strengths)
    {
        localVoiceEffectStrengths = strengths;
        RefreshPeerMixes();
    }

    public void SetPlayerConfigs(IReadOnlyDictionary<int, PlayerAudioConfig> configs)
    {
        Volatile.Write(ref playerConfigs, configs.ToDictionary(
            pair => pair.Key, pair => pair.Value.Normalize()));
        RefreshPeerMixes();
    }

    public void SetPlayerConfig(int configId, PlayerAudioConfig config)
    {
        var updated = new Dictionary<int, PlayerAudioConfig>(Volatile.Read(ref playerConfigs))
        {
            [configId] = config.Normalize()
        };
        Volatile.Write(ref playerConfigs, updated);
        RefreshPeerMixes();
    }

    public void SetListenerVolumes(double crewAsGhostPercent, double ghostAsImpostorPercent)
    {
        crewVolumeAsGhost = Math.Clamp(crewAsGhostPercent / 100d, 0d, 1d);
        ghostVolumeAsImpostor = Math.Clamp(ghostAsImpostorPercent / 100d, 0d, 1d);
        spatialVoiceSettings = spatialVoiceSettings with
        {
            CrewVolumeAsGhost = crewVolumeAsGhost,
            GhostVolumeAsImpostor = ghostVolumeAsImpostor
        };
        RefreshPeerMixes();
    }

    public void SetSpatialAudio(bool enabled)
    {
        spatialAudioEnabled = enabled;
        spatialVoiceSettings = spatialVoiceSettings with { SpatialAudio = enabled };
        RefreshPeerMixes();
    }

    public void SetMobileHost(bool enabled) => mobileHostEnabled = enabled;

    public bool IsMobileClientDetected => mobileRunning;

    public void SetMicrophoneGain(double gainPercent)
    {
        microphoneGain = Math.Clamp(gainPercent, 0d, 300d);
        audioSession?.SetMicrophoneGain(microphoneGain);
    }

    public void SetInputProcessing(bool echoCancellation, bool noiseSuppression, bool autoGainControl)
    {
        if (audioSession is not null)
        {
            throw new InvalidOperationException("Audio input processing changes require a session restart.");
        }
        this.echoCancellation = echoCancellation;
        this.noiseSuppression = noiseSuppression;
        this.autoGainControl = autoGainControl;
    }

    public void SetMicrophoneSensitivity(bool enabled, double minimumNoiseLevel)
    {
        microphoneSensitivityEnabled = enabled;
        microphoneSensitivity = Math.Clamp(minimumNoiseLevel, 0d, 1d);
        audioSession?.SetMicrophoneSensitivity(enabled, microphoneSensitivity);
    }

    public void SetNatFix(bool enabled) => peerManager.SetNatFix(enabled);

    public void SetMicrophoneActivationMode(MicrophoneActivationMode mode)
    {
        microphoneActivationMode = mode;
        pushToTalkPressed = false;
        audioSession?.SetMicrophoneActivationMode(mode);
    }

    public void SetPushToTalkPressed(bool pressed)
    {
        pushToTalkPressed = pressed;
        audioSession?.SetPushToTalkPressed(pressed);
    }

    public void SetDeafened(bool value)
    {
        deafened = value;
        audioSession?.SetDeafened(value);
    }

    public Task ReconnectClientAsync(int clientId)
    {
        var socketId = peerClientIds.SingleOrDefault(pair => pair.Value == clientId).Key;
        if (string.IsNullOrEmpty(socketId))
        {
            throw new InvalidOperationException($"再接続対象のclient IDが見つかりません: {clientId}");
        }

        Log("INFO", $"音声メディアを再接続 client={clientId}");
        return RunPeerOperationAsync(socketId, () => peerManager.ReconnectAsync(socketId));
    }

    public async Task RejoinCurrentGameLobbyAsync()
    {
        await gameStateGate.WaitAsync(lifetimeToken);
        try
        {
            var state = currentGameState ?? throw new InvalidOperationException("ゲーム状態をまだ取得していません。");
            var localPlayerId = state.Players.FirstOrDefault(player => player.IsLocal)?.Id ?? 0;
            if (impostorRadioTransmitting)
            {
                SetImpostorRadioTransmitting(false);
            }
            await socket.EmitAsync("leave").WaitAsync(lifetimeToken);
            ResetPeerState();
            currentJoinedLobby = "MENU";
            var version = Volatile.Read(ref serverConnectionVersion);
            await Task.Delay(500, lifetimeToken);
            await socket.EmitAsync("id", localPlayerId, state.ClientId, string.Empty, string.Empty, state.ClientId.ToString()).WaitAsync(lifetimeToken);
            await socket.EmitAsync("join", state.LobbyCode, localPlayerId, state.ClientId, state.IsHost).WaitAsync(lifetimeToken);
            if (!socket.Connected || version != Volatile.Read(ref serverConnectionVersion)) return;
            Volatile.Write(ref joinedConnectionVersion, version);
            currentJoinedLobby = state.LobbyCode;
            await Task.Delay(500, lifetimeToken);
            foreach (var remoteSocketId in peerClientIds.Keys.ToArray())
            {
                await RunPeerOperationAsync(remoteSocketId, () => peerManager.InitiateAsync(remoteSocketId));
            }
            Log("INFO", $"復旧試験でロビー再参加 code={state.LobbyCode} client={state.ClientId}");
        }
        finally
        {
            gameStateGate.Release();
        }
    }

    public async Task RestartServerConnectionAsync(CancellationToken cancellationToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeToken);
        cancellationToken = cancellation.Token;
        await gameStateGate.WaitAsync(cancellationToken);
        try
        {
            var state = currentGameState ?? throw new InvalidOperationException("ゲーム状態をまだ取得していません。");

            ResetPeerState();
            currentJoinedLobby = "MENU";
            await socket.DisconnectAsync().WaitAsync(cancellationToken);
            await Task.Delay(500, cancellationToken);
            await socket.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            await currentConnectionReady.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            await SynchronizeGameStateCoreAsync(currentGameState ?? state);
            await Task.Delay(500, cancellationToken);
            foreach (var remoteSocketId in peerClientIds.Keys.ToArray())
            {
                await RunPeerOperationAsync(remoteSocketId, () => peerManager.InitiateAsync(remoteSocketId));
            }

            Log("INFO", $"復旧試験でサーバー再接続 code={state.LobbyCode} client={state.ClientId} socketId={socket.Id}");
        }
        finally
        {
            gameStateGate.Release();
        }
    }

    private void ResetPeerState()
    {
        ClearTohHostReports();
        var previousPeers = peerClientIds.ToArray();
        peerClientIds.Clear();
        peerManager.RemoveAllPeers();
        foreach (var (socketId, clientId) in previousPeers)
        {
            audioSession?.RemovePeer(socketId);
            PeerVadChanged?.Invoke(clientId, false);
            PeerConnectionStatusChanged?.Invoke(clientId, "closed");
        }
        stalledReconnectAttempts.Clear();
        failedReconnectAttempts.Clear();
        pendingOfferFallbacks.Clear();
        peerAppVersions.Clear();
        peerSpeechPlatforms.Clear();
        tohRoleSent.Clear();
        appVersionSentAt = default;
        UpdateVersionWarning();
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var registration = cancellationToken.Register(lifetimeCancellation.Cancel);
        try
        {
            await RunCoreAsync(lifetimeToken);
        }
        finally
        {
            lifetimeCancellation.Cancel();
        }
    }

    private async Task RunCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Log("INFO", $"接続開始: {options.Server}");
        // SocketIOClient 3.1.2 は、接続完了後に渡したトークンをキャンセルすると
        // 内部TaskCompletionSourceを再度完了させようとするため、待機側で制限する。
        await socket.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

        if (options.GameProcessId is { } gameProcessId)
        {
            StartGameTracking(gameProcessId);
        }

        if (options.LiveAudio && !receiveOnly)
        {
            audioSession = new AudioDeviceSession(
                options.InputDevice,
                options.OutputDevice,
                pcm =>
                {
                    if (Captions is { Enabled: true })
                        CaptureCaption(null, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(pcm.Span), 1, true);
                    var peerCount = peerManager.BroadcastMonoPcm48k(
                        pcm.Span,
                        socketId => !impostorRadioTransmitting || CanReceiveRadioAudio(socketId));
                    if (peerCount > 0)
                    {
                        LocalAudioFrameSent?.Invoke(peerCount);
                    }
                },
                talking =>
                {
                    localVadTalking = talking;
                    LocalVadChanged?.Invoke(talking && !localVadHidden);
                    if (socket.Connected)
                    {
                        _ = socket.EmitAsync("VAD", talking && !localVadHidden && !impostorRadioTransmitting);
                    }
                },
                echoCancellation,
                noiseSuppression,
                autoGainControl,
                options.OldSampleDebug,
                (rms, active) => nosVoiceRoleSender.Send(rms, active,
                    options.GameProcessId ?? 0, currentGameState, AppVersion));
            audioSession.SetMicrophoneMuted(microphoneMuted);
            audioSession.SetRadioPending(nosRadioPending);
            audioSession.SetDeafened(deafened);
            UpdateLocalJamming();
            audioSession.SetMasterVolume(masterVolume);
            audioSession.SetMicrophoneGain(microphoneGain);
            audioSession.SetMicrophoneSensitivity(microphoneSensitivityEnabled, microphoneSensitivity);
            audioSession.SetMicrophoneActivationMode(microphoneActivationMode);
            audioSession.SetPushToTalkPressed(pushToTalkPressed);
            if (currentGameState is { } initialState)
            {
                audioSession.UpdateInterviews(initialState);
                audioSession.UpdateParrots(options.GameProcessId ?? 0, initialState, spatialVoiceSettings.CommsSabotage && initialState.CommsSabotaged && initialState.Players.FirstOrDefault(p => p.IsLocal)?.IsImpostor != true);
                audioSession.UpdateHeroSpeech(options.GameProcessId ?? 0, initialState, DelegatedToHost(initialState));
                var local = initialState.Players.FirstOrDefault(player => player.IsLocal);
                audioSession.UpdateLocalMegaphoneRecording(
                    initialState.NosMegaphones.FirstOrDefault(entry => entry.PlayerId == local?.Id),
                    initialState.Mod == AmongUsModType.NebulaOnTheShip &&
                    initialState.GameState == GameState.Tasks && local is { Disconnected: false });
            }
            audioSession.Start();
        }

        if (options.AutoRadioTone)
        {
            _ = SendAutoRadioToneAsync(cancellationToken);
        }

        if (options.LobbyCode is not null)
        {
            await JoinLobbyAsync();
        }
        else
        {
            Log("INFO", options.GameProcessId is null
                ? "疎通確認モードです。ロビー参加は行いません。"
                : "ゲーム状態からロビー参加情報を待機しています。");
        }

        var mobileBeaconTask = MobileHostBeacon.RunAsync(
            () => socket.Connected ? MobileHostBeacon.Create(currentGameState, mobileHostEnabled) : null,
            beacon => socket.EmitAsync("signal", beacon),
            error => Log("WARN", $"Mobile host beacon failed: {error.Message}"),
            cancellationToken);
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        finally
        {
            await mobileBeaconTask;
        }
    }

    private void RegisterHandlers()
    {
        socket.OnConnected += (_, _) =>
        {
            if (lifetimeToken.IsCancellationRequested) return;
            obsPayloadCache.Reset();
            Log("OK", $"Socket.IO接続成功 socketId={socket.Id}");
            ConnectionStatusChanged?.Invoke("ボイスサーバー接続済み");
            currentConnectionReady.TrySetResult();
            if (!connected.TrySetResult())
            {
                _ = RecoverServerSessionAsync();
            }
        };

        socket.OnPong += (_, duration) =>
        {
            if (!socket.Connected || duration < TimeSpan.Zero) return;
            var pingMs = duration.TotalMilliseconds;
            if (double.IsFinite(pingMs))
            {
                ServerQualityChanged?.Invoke(new ConnectionQuality(ServerPingMs: pingMs));
            }
        };

        socket.OnDisconnected += (_, reason) =>
        {
            if (lifetimeToken.IsCancellationRequested) return;
            // A new Socket.IO transport has a new server-side room membership.
            // Keep the game snapshot, but invalidate the old room and its peers.
            Interlocked.Increment(ref serverConnectionVersion);
            currentConnectionReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
            currentJoinedLobby = "MENU";
            ResetPeerState();
            hasActiveLobbySettings = false;
            impostorRadioStates.Clear();
            nosRadioReports.Clear();
            nosPseudocideReports.Clear();
            LobbySettingsChanged?.Invoke(null);
            mobileRunning = false;
            obsPayloadCache.Reset();
            ServerQualityChanged?.Invoke(null);
            Log("WARN", $"切断: {reason}");
            ConnectionStatusChanged?.Invoke($"切断: {reason}");
        };
        socket.OnError += (_, error) =>
        {
            Log("ERROR", error);
            ConnectionStatusChanged?.Invoke($"接続エラー: {error}");
        };
        socket.OnReconnectAttempt += (_, attempt) =>
        {
            Log("INFO", $"再接続試行: {attempt}");
            ConnectionStatusChanged?.Invoke($"再接続中（{attempt}）");
        };

        socket.On("clientPeerConfig", response =>
        {
            var configuration = response.GetValue<JsonElement>();
            peerManager.Configure(configuration);
            Log("EVENT", "clientPeerConfig received (credentials redacted)");
        });
        socket.On("setHost", response =>
        {
            hostClientId = response.GetValue<int>();
            Log("EVENT", $"setHost client={hostClientId}");
        });
        socket.On("setClient", response =>
        {
            var remoteSocketId = response.GetValue<string>(0);
            var client = response.GetValue<JsonElement>(1);
            RegisterPeerClient(remoteSocketId, client);
            ScheduleOfferFallback(remoteSocketId);
        });
        socket.On("setClients", response =>
        {
            var clients = response.GetValue<JsonElement>();
            if (clients.ValueKind != JsonValueKind.Object) return;
            stalledReconnectAttempts.Clear();
            failedReconnectAttempts.Clear();
            var roster = clients.EnumerateObject().ToArray();
            var advertisedSocketIds = roster.Select(client => client.Name).ToHashSet(StringComparer.Ordinal);
            var preferredSocketByClient = new Dictionary<int, string>();
            // A full roster can briefly contain two sockets for one game client.
            // Preserve the socket already selected by a newer setClient event,
            // regardless of the JSON property order in this snapshot.
            foreach (var existing in peerClientIds)
            {
                if (advertisedSocketIds.Contains(existing.Key))
                    preferredSocketByClient.TryAdd(existing.Value, existing.Key);
            }
            var incomingSocketIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var client in roster)
            {
                if (client.Value.TryGetProperty("clientId", out var idElement) &&
                    idElement.TryGetInt32(out var clientId))
                {
                    if (preferredSocketByClient.TryGetValue(clientId, out var preferredSocketId) &&
                        preferredSocketId != client.Name) continue;
                    preferredSocketByClient[clientId] = client.Name;
                }
                incomingSocketIds.Add(client.Name);
                RegisterPeerClient(client.Name, client.Value);
                ScheduleOfferFallback(client.Name);
            }
            foreach (var staleSocketId in peerClientIds.Keys.Where(id => !incomingSocketIds.Contains(id)).ToArray())
            {
                if (!peerClientIds.TryRemove(staleSocketId, out var staleClientId)) continue;
                RemovePeerSocketState(staleSocketId);
                if (!peerClientIds.Values.Contains(staleClientId))
                {
                    if (staleClientId == hostClientId) ClearTohHostReports();
                    impostorRadioStates.TryRemove(staleClientId, out _);
                    nosRadioReports.TryRemove(staleClientId, out _);
                    ClearNosPseudocideForClient(staleClientId);
                    PeerVadChanged?.Invoke(staleClientId, false);
                    PeerConnectionStatusChanged?.Invoke(staleClientId, "closed");
                }
            }
            UpdateVersionWarning();
            Log("EVENT", $"setClients count={peerClientIds.Count}");
        });
        socket.On("join", response =>
        {
            var remoteSocketId = response.GetValue<string>(0);
            RegisterPeerClient(remoteSocketId, response.GetValue<JsonElement>(1));
            Log("EVENT", $"join peer={remoteSocketId}");
            // v3.2.7's existing client always offers to a newly joined peer.
            // Applying the glare tie-break here can leave both sides waiting:
            // the new Electron peer never offers from its setClients handler.
            _ = RunPeerOperationAsync(remoteSocketId, () => peerManager.InitiateAsync(remoteSocketId));
        });
        socket.On("leave", response =>
        {
            var remoteSocketId = response.GetValue<string>();
            Log("EVENT", $"leave peer={remoteSocketId}");
            if (peerClientIds.TryRemove(remoteSocketId, out var departedClientId))
            {
                if (departedClientId == hostClientId && !peerClientIds.Values.Contains(departedClientId))
                    ClearTohHostReports();
                impostorRadioStates.TryRemove(departedClientId, out _);
                nosRadioReports.TryRemove(departedClientId, out _);
                ClearNosPseudocideForClient(departedClientId);
                PeerVadChanged?.Invoke(departedClientId, false);
                PeerConnectionStatusChanged?.Invoke(departedClientId, "closed");
            }
            RemovePeerSocketState(remoteSocketId);
            UpdateVersionWarning();
        });
        socket.On("VAD", response =>
        {
            var payload = response.GetValue<JsonElement>();
            if (payload.ValueKind != JsonValueKind.Object ||
                !payload.TryGetProperty("activity", out var activity) ||
                activity.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !payload.TryGetProperty("client", out var client) ||
                client.ValueKind != JsonValueKind.Object ||
                !client.TryGetProperty("clientId", out var id) ||
                !id.TryGetInt32(out var clientId) ||
                !payload.TryGetProperty("socketId", out var socketIdElement) ||
                socketIdElement.ValueKind != JsonValueKind.String ||
                socketIdElement.GetString() is not { Length: > 0 } socketId ||
                !peerClientIds.TryGetValue(socketId, out var knownClientId) ||
                knownClientId != clientId)
            {
                return;
            }

            PeerVadChanged?.Invoke(clientId, activity.GetBoolean());
        });
        socket.On("signal", response =>
        {
            var envelope = response.GetValue<JsonElement>();
            if (!envelope.TryGetProperty("from", out var fromElement) ||
                !envelope.TryGetProperty("data", out var data) ||
                fromElement.GetString() is not { Length: > 0 } remoteSocketId)
            {
                return;
            }

            if (MobileHostBeacon.IsResponseForLobby(data, currentGameState))
            {
                mobileRunning = true;
                MobileCosmeticsRequested?.Invoke(MobileGameStateWire.RequestedIds(data, currentGameState));
                return;
            }
            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("mobilePlayerInfo", out _))
            {
                return;
            }

            var type = data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
                    ? typeElement.GetString() : "other";
            if (type == "obs-cosmetics-request")
            {
                if (data.TryGetProperty("secret", out var requestSecret) &&
                    requestSecret.ValueKind == JsonValueKind.String &&
                    requestSecret.GetString() == Volatile.Read(ref obsSecret) &&
                    data.TryGetProperty("sources", out var sources) && sources.ValueKind == JsonValueKind.Array &&
                    sources.GetArrayLength() <= 4)
                {
                    var requested = sources.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                        .Select(item => item.GetString()!).Where(IsObsSkinSource).ToArray();
                    if (requested.Length > 0) ObsCosmeticsRequested?.Invoke(remoteSocketId, requested);
                }
                return;
            }
            if (type == "nos-host-voice")
            {
                if (peerClientIds.TryGetValue(remoteSocketId, out var clientId) &&
                    envelope.TryGetProperty("client", out var client) &&
                    nosHostVoiceAdmission.TryAccept(remoteSocketId, client, data,
                        currentGameState, clientId, out var sample) && sample is not null)
                {
                    nosHostVoiceRelay.Send(sample, options.GameProcessId ?? 0, currentGameState, AppVersion);
                    _ = RunPeerOperationAsync(remoteSocketId,
                        () => SendSignalAsync(remoteSocketId, new { type = "nos-host-voice-ack" }));
                }
                return;
            }
            if (type == "bcl-control" && data.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.String)
            {
                ApplyPeerData(remoteSocketId, payload.GetString() ?? string.Empty);
                return;
            }
            if (type == "offer" && string.CompareOrdinal(socket.Id, remoteSocketId) < 0 &&
                peerManager.ShouldDeferIncomingOffer(remoteSocketId))
            {
                Log("EVENT", $"signal offer ignored by glare rule < {remoteSocketId}");
                return;
            }
            var detail = type == "candidate" ? DescribeCandidate(data) : string.Empty;
            Log("EVENT", $"signal {type}{detail} < {remoteSocketId}");
            _ = RunPeerOperationAsync(remoteSocketId, () => peerManager.ApplySignalAsync(remoteSocketId, data.Clone()));
        });
        Observe("error");
    }

    private void RegisterPeerClient(string socketId, JsonElement client)
    {
        if (client.TryGetProperty("clientId", out var clientIdElement) && clientIdElement.TryGetInt32(out var clientId))
        {
            foreach (var staleSocketId in peerClientIds
                         .Where(pair => pair.Value == clientId && pair.Key != socketId)
                         .Select(pair => pair.Key)
                         .ToArray())
            {
                Log("INFO", $"同一clientの旧peerを除去 client={clientId} peer={staleSocketId}");
                peerClientIds.TryRemove(staleSocketId, out _);
                RemovePeerSocketState(staleSocketId);
                PeerVadChanged?.Invoke(clientId, false);
                PeerConnectionStatusChanged?.Invoke(clientId, "closed");
            }
            peerClientIds[socketId] = clientId;
            UpdateVersionWarning();
            RefreshPeerMix(socketId, clientId);
        }
    }

    private void RemovePeerSocketState(string socketId)
    {
        stalledReconnectAttempts.TryRemove(socketId, out _);
        failedReconnectAttempts.TryRemove(socketId, out _);
        pendingOfferFallbacks.TryRemove(socketId, out _);
        peerAppVersions.TryRemove(socketId, out _);
        peerSpeechPlatforms.TryRemove(socketId, out _);
        tohRoleSent.TryRemove(socketId, out _);
        peerManager.RemovePeer(socketId);
        audioSession?.RemovePeer(socketId);
    }

    internal static async Task VerifyPeerSocketMetadataCleanupAsync()
    {
        await using var probe = new VoiceServerProbe(ProbeOptions.Parse(["--self-test"]),
            "socket-state-test", sendDiagnosticProbe: false) { AppVersion = "3.2.27" };
        const string retired = "retired-socket";
        probe.currentGameState = new AmongUsState
        {
            GameState = GameState.Lobby, LobbyCode = "ABCDEF",
            Players = [new Player { ClientId = 20, Name = "remote" }]
        };
        using var version = JsonDocument.Parse("{\"lobbyCode\":\"ABCDEF\",\"version\":\"3.2.26\"}");
        probe.peerClientIds[retired] = 20;
        probe.ApplyAppVersion(retired, 20, version.RootElement);
        if (!probe.peerAppVersions.ContainsKey(retired))
            throw new InvalidOperationException("A current socket did not accept version metadata.");
        probe.peerClientIds.TryRemove(retired, out _);
        probe.peerAppVersions.TryRemove(retired, out _);
        probe.ApplyAppVersion(retired, 20, version.RootElement);
        if (probe.peerAppVersions.ContainsKey(retired))
            throw new InvalidOperationException("A retired socket restored its version metadata.");

        probe.stalledReconnectAttempts[retired] = 1;
        probe.failedReconnectAttempts[retired] = 1;
        probe.pendingOfferFallbacks[retired] = 0;
        probe.peerAppVersions[retired] = "3.2.26";
        probe.tohRoleSent[retired] = ("old-role", DateTimeOffset.UtcNow);
        probe.RemovePeerSocketState(retired);
        if (probe.stalledReconnectAttempts.ContainsKey(retired) ||
            probe.failedReconnectAttempts.ContainsKey(retired) ||
            probe.pendingOfferFallbacks.ContainsKey(retired) ||
            probe.peerAppVersions.ContainsKey(retired) || probe.tohRoleSent.ContainsKey(retired))
            throw new InvalidOperationException("Retired peer metadata was retained.");

        probe.tohRoleSent[retired] = ("old-session", DateTimeOffset.UtcNow);
        probe.ResetPeerState();
        if (!probe.tohRoleSent.IsEmpty)
            throw new InvalidOperationException("A new session retained old TOH role-send metadata.");
        Console.WriteLine("[PASS] Departed and refreshed sockets release version, TOH and recovery metadata");
    }

    private void ScheduleOfferFallback(string remoteSocketId)
    {
        if (!pendingOfferFallbacks.TryAdd(remoteSocketId, 0)) return;
        _ = OfferFallbackAsync(remoteSocketId);
    }

    private async Task RecoverStalledPeerAsync(string remoteSocketId, Guid peerInstanceId)
    {
        // Delay outside the peer operation gate: a new offer from the remote
        // peer must be processed while we wait for its own recovery attempt.
        if (string.CompareOrdinal(socket.Id, remoteSocketId) > 0)
        {
            await Task.Delay(4_000, lifetimeToken);
        }
        if (!socket.Connected || !peerClientIds.ContainsKey(remoteSocketId) ||
            !peerManager.IsCurrentPeer(remoteSocketId, peerInstanceId) ||
            peerManager.HasOpenDataChannel(remoteSocketId)) return;

        var attempt = stalledReconnectAttempts.AddOrUpdate(remoteSocketId, 1, (_, count) => count + 1);
        if (attempt > 1)
        {
            await Task.Delay(Math.Min(1_000 * (1 << Math.Min(attempt - 2, 4)), 15_000), lifetimeToken);
        }
        await RunPeerOperationAsync(remoteSocketId, async () =>
        {
            if (!socket.Connected || !peerClientIds.ContainsKey(remoteSocketId) ||
                !peerManager.IsCurrentPeer(remoteSocketId, peerInstanceId) ||
                peerManager.HasOpenDataChannel(remoteSocketId)) return;
            Log("INFO", $"データチャネル停滞を再接続 peer={remoteSocketId} attempt={attempt}");
            Interlocked.Increment(ref automaticPeerRecoveryCount);
            await peerManager.ReconnectAsync(remoteSocketId);
        });
    }

    private async Task RecoverFailedPeerAsync(string remoteSocketId, Guid peerInstanceId)
    {
        // A relay candidate can arrive after the first ICE checks fail. Do not
        // replace that peer immediately and discard candidates still in flight.
        if (!peerManager.IsFailedPeer(remoteSocketId, peerInstanceId)) return;
        var attempt = failedReconnectAttempts.AddOrUpdate(remoteSocketId, 1, (_, count) => count + 1);
        await Task.Delay(TimeSpan.FromSeconds(Math.Min(2 * (1 << Math.Min(attempt - 1, 3)), 16)), lifetimeToken);
        await RunPeerOperationAsync(remoteSocketId, async () =>
        {
            if (!socket.Connected || !peerClientIds.ContainsKey(remoteSocketId) ||
                !peerManager.IsFailedPeer(remoteSocketId, peerInstanceId)) return;
            Log("INFO", $"失敗したpeerを自動再接続 peer={remoteSocketId}");
            Interlocked.Increment(ref automaticPeerRecoveryCount);
            await peerManager.ReconnectAsync(remoteSocketId);
        });
    }

    private async Task OfferFallbackAsync(string remoteSocketId)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), lifetimeToken);
            if (!socket.Connected || currentJoinedLobby == "MENU" ||
                !peerClientIds.ContainsKey(remoteSocketId)) return;
            await RunPeerOperationAsync(remoteSocketId, async () =>
            {
                if (peerManager.HasPeer(remoteSocketId)) return;
                Log("INFO", $"offer未着のpeerへ接続を開始 peer={remoteSocketId}");
                Interlocked.Increment(ref automaticPeerRecoveryCount);
                await peerManager.InitiateAsync(remoteSocketId);
            });
        }
        catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
        {
        }
        finally
        {
            pendingOfferFallbacks.TryRemove(remoteSocketId, out _);
        }
    }

    private void ApplyPeerData(string remoteSocketId, string message)
    {
        if (!peerClientIds.TryGetValue(remoteSocketId, out var clientId))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(message);
            var data = document.RootElement;
            if (data.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (data.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                type.GetString() == "app-version")
            {
                ApplyAppVersion(remoteSocketId, clientId, data);
                return;
            }

            if (type.ValueKind == JsonValueKind.String && type.GetString() == "nos-radio-data")
            {
                ApplyNosRadioReport(clientId, data);
                return;
            }
            if (type.ValueKind == JsonValueKind.String && type.GetString() == "nos-pseudocide")
            {
                ApplyNosPseudocide(clientId, data);
                return;
            }

            if (type.ValueKind == JsonValueKind.String &&
                type.GetString() is "toh4e-lobby" or "toh4e-roster" or "toh4e-role")
            {
                ApplyTohReport(clientId, data);
                return;
            }

            if (data.TryGetProperty("impostorRadio", out var radio) &&
                radio.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                ApplyImpostorRadioStatus(clientId, data, radio.GetBoolean());
                return;
            }

            if (IsCurrentHost || hostClientId != clientId ||
                !data.TryGetProperty("maxDistance", out var maxDistance) ||
                !maxDistance.TryGetDouble(out _))
            {
                return;
            }
            var received = JsonSerializer.Deserialize<LobbySettings>(message, LobbySettings.WireJsonOptions);
            if (received is not null)
            {
                ApplyLobbySettings(received);
            }
        }
        catch (JsonException)
        {
            // Other peer messages are not necessarily lobby settings.
        }
    }

    private void SyncTohReports(AmongUsState state)
    {
        if (!state.IsHost || state.GameState is GameState.Menu or GameState.Unknown ||
            state.LobbyCode is "" or "MENU") return;
        if (tohPeerNeedsSync)
        {
            tohPeerNeedsSync = false;
            lastTohLobbySentAt = default;
            lastTohRosterSignature = string.Empty;
        }
        var now = DateTimeOffset.UtcNow;
        var enabled = state.Mod == AmongUsModType.TownOfHostForE;
        var roleCatalog = enabled && TohRoleCatalog.IsValid(state.TohRoleCatalog)
            ? state.TohRoleCatalog : [];
        var lobbySignature = $"{state.LobbyCode}|{enabled}|{JsonSerializer.Serialize(roleCatalog)}";
        if (TohSyncSchedule.ShouldSend(lobbySignature, lastTohLobbySignature, lastTohLobbySentAt, now))
        {
            var lobby = JsonSerializer.Serialize(new
            {
                type = "toh4e-lobby", lobbyCode = state.LobbyCode,
                enabled, roleCatalog
            }, LobbySettings.WireJsonOptions);
            foreach (var socketId in peerClientIds.Keys)
                peerManager.TrySendPeerData(socketId, lobby);
            lastTohLobbySentAt = now;
            lastTohLobbySignature = lobbySignature;
        }
        if (state.Mod != AmongUsModType.TownOfHostForE ||
            state.GameState is not (GameState.Tasks or GameState.Discussion)) return;

        foreach (var socketId in tohRoleSent.Keys)
            if (!peerClientIds.ContainsKey(socketId)) tohRoleSent.TryRemove(socketId, out _);

        if (tohGameStartNames.Count > 0)
        {
            SendTohRosterIfNeeded(state);
        }

        foreach (var (socketId, clientId) in peerClientIds)
        {
            var player = state.Players.FirstOrDefault(candidate =>
                candidate.ClientId == clientId && !candidate.IsLocal && !candidate.Disconnected);
            if (player is null) continue;
            var role = player.TohRole;
            var impostors = state.Players.Where(candidate => !candidate.Disconnected).Select(candidate => new
            {
                candidate.Id, candidate.ClientId, IsImpostor = TohRoleCatalog.IsImpostor(candidate)
            });
            var signature = $"{state.LobbyCode}|{player.Id}|{JsonSerializer.Serialize(role)}|{JsonSerializer.Serialize(impostors)}";
            if (tohRoleSent.TryGetValue(socketId, out var sent) &&
                !TohSyncSchedule.ShouldSend(signature, sent.Signature, sent.SentAt, now)) continue;
            var payload = TohRoleWire.Serialize(state.LobbyCode, player, state.Players);
            if (peerManager.TrySendPeerData(socketId, payload))
                tohRoleSent[socketId] = (signature, now);
        }
    }

    private void SendTohRosterIfNeeded(AmongUsState state)
    {
        var roster = JsonSerializer.Serialize(new
        {
            type = "toh4e-roster", lobbyCode = state.LobbyCode,
            players = tohGameStartNames.Select(pair => new
            {
                clientId = pair.Key, name = pair.Value
            }).ToArray()
        });
        if (roster != lastTohRosterSignature)
        {
            lastTohRosterSignature = roster;
            tohRosterRecipients.Clear();
        }
        tohRosterRecipients.RemoveWhere(socketId => !peerClientIds.ContainsKey(socketId));
        foreach (var socketId in peerClientIds.Keys)
            if (!tohRosterRecipients.Contains(socketId) && peerManager.TrySendPeerData(socketId, roster))
                tohRosterRecipients.Add(socketId);
    }

    private void ApplyTohReport(int clientId, JsonElement data)
    {
        var state = currentGameState;
        if (state is null || state.IsHost || clientId != hostClientId ||
            state.GameState is GameState.Menu or GameState.Unknown ||
            !data.TryGetProperty("lobbyCode", out var code) ||
            code.ValueKind != JsonValueKind.String || code.GetString() != state.LobbyCode ||
            !data.TryGetProperty("type", out var type)) return;
        if (type.GetString() == "toh4e-lobby")
        {
            if (!data.TryGetProperty("enabled", out var enabled) ||
                enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return;
            if (data.TryGetProperty("roleCatalog", out var catalog))
            {
                if (catalog.ValueKind != JsonValueKind.Array) return;
                List<TohRoleDefinition>? received;
                try { received = catalog.Deserialize<List<TohRoleDefinition>>(LobbySettings.WireJsonOptions); }
                catch (JsonException) { return; }
                if (!TohRoleCatalog.IsValid(received)) return;
                tohRoleCatalog = enabled.GetBoolean() ? received! : [];
            }
            else tohRoleCatalog = [];
            tohCatalogReceivedAt = DateTimeOffset.UtcNow;
            tohLobbyEnabled = enabled.GetBoolean();
            if (!tohLobbyEnabled)
            {
                tohRoleOverride = null;
                tohRoleReceivedAt = default;
                tohImpostors.Clear();
                tohGameStartNames.Clear();
            }
            return;
        }
        if (type.GetString() == "toh4e-roster")
        {
            if (!data.TryGetProperty("players", out var players) ||
                players.ValueKind != JsonValueKind.Array || players.GetArrayLength() > 20) return;
            var names = new Dictionary<int, string>();
            foreach (var item in players.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("clientId", out var id) || !id.TryGetInt32(out var parsedId) ||
                    !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                    name.GetString() is not { Length: <= 100 } parsedName) return;
                names[parsedId] = parsedName;
            }
            tohGameStartNames.Clear();
            foreach (var (id, name) in names) tohGameStartNames[id] = name;
            tohLobbyEnabled = true;
            return;
        }
        if (type.GetString() != "toh4e-role" ||
            state.GameState is not (GameState.Tasks or GameState.Discussion) ||
            !data.TryGetProperty("targetClientId", out var targetClientId) ||
            !targetClientId.TryGetInt32(out var targetClient) || targetClient != state.ClientId ||
            !data.TryGetProperty("targetPlayerId", out var targetPlayerId) ||
            !targetPlayerId.TryGetInt32(out var targetPlayer) ||
            state.Players.FirstOrDefault(player => player.IsLocal)?.Id != targetPlayer ||
            !TohRoleWire.TryRead(data, out var parsed)) return;
        var receivedImpostors = new Dictionary<(int, int), bool>();
        if (data.TryGetProperty("impostors", out var entries) && entries.ValueKind != JsonValueKind.Null)
        {
            if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() > 20) return;
            var playerIds = new HashSet<int>();
            var clientIds = new HashSet<int>();
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object ||
                    !entry.TryGetProperty("playerId", out var playerId) ||
                    !playerId.TryGetInt32(out var id) || id is < 0 or > 255 ||
                    !entry.TryGetProperty("clientId", out var peerClient) ||
                    !peerClient.TryGetInt32(out var peerId) ||
                    !entry.TryGetProperty("isImpostor", out var impostor) ||
                    impostor.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                    !playerIds.Add(id) || !clientIds.Add(peerId) ||
                    !receivedImpostors.TryAdd((id, peerId), impostor.GetBoolean())) return;
            }
        }
        tohImpostors = receivedImpostors;
        tohRoleOverride = parsed;
        tohRoleReceivedAt = DateTimeOffset.UtcNow;
        tohLobbyEnabled = true;
        state.Mod = AmongUsModType.TownOfHostForE;
        var local = state.Players.FirstOrDefault(player => player.IsLocal);
        if (local is not null) local.TohRole = parsed;
        TohRoleReportReceived?.Invoke(clientId, parsed);
        RefreshPeerMixes();
    }

    internal readonly record struct SpeechPeer(string Lobby, int Client, int Host, string Platform, bool Delegated, long Until)
    {
        internal bool Current(AmongUsState state, int client, long now) =>
            Client == client && Lobby == state.LobbyCode && Host == state.HostId && Until > now;

        internal static SpeechPeer Read(AmongUsState state, int client, string platform, JsonElement data, long now)
        {
            bool delegated = platform == "desktop" && client != state.ClientId && state.HostId > 0 &&
                (state.IsHost
                    ? state.HostId == state.ClientId && data.TryGetProperty("speechHostId", out var target) &&
                        target.ValueKind == JsonValueKind.Number && target.TryGetInt32(out int id) && id == state.ClientId
                    : client == state.HostId && data.TryGetProperty("speechAccepted", out var accepted) &&
                        accepted.ValueKind == JsonValueKind.Array && accepted.GetArrayLength() <= 255 &&
                        accepted.EnumerateArray().Any(n => n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out int value) && value == state.ClientId));
            return new(state.LobbyCode, client, state.HostId, platform, delegated, now + 6500);
        }
    }

    private static int? RequestedSpeechHost(AmongUsState state) =>
        TanukiAddon.IsEnabled(state) && !state.IsHost && state.HostId > 0 && !LocalStoneSpeech.Available ? state.HostId : null;

    private bool DelegatedToHost(AmongUsState state)
    {
        if (RequestedSpeechHost(state) is not int host || !state.Players.Any(p => p.ClientId == host && !p.Disconnected)) return false;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return peerSpeechPlatforms.Any(pair => pair.Value.Delegated && pair.Value.Current(state, host, now) &&
            peerClientIds.TryGetValue(pair.Key, out int client) && client == host);
    }

    private void SyncAppVersion(AmongUsState state)
    {
        if (AppVersion.Length == 0) return;
        var inactive = state.GameState is GameState.Menu or GameState.Unknown;
        var session = $"{state.LobbyCode}|{state.ClientId}|{state.HostId}";
        if (inactive || session != appVersionSession)
        {
            peerAppVersions.Clear();
            peerSpeechPlatforms.Clear();
            appVersionSentAt = default;
            appVersionSession = session;
        }
        var now = DateTimeOffset.UtcNow;
        int? speechHostId = inactive ? null : RequestedSpeechHost(state);
        if (!inactive && (speechHostId != lastSpeechHost || now - appVersionSentAt >= TimeSpan.FromSeconds(3)))
        {
            lastSpeechHost = speechHostId;
            int[]? speechAccepted = state.IsHost && TanukiAddon.IsEnabled(state) && audioSession != null
                ? peerSpeechPlatforms.Where(pair => pair.Value.Delegated && peerClientIds.TryGetValue(pair.Key, out int client) &&
                    pair.Value.Current(state, client, now.ToUnixTimeMilliseconds()) &&
                    state.Players.Any(p => p.ClientId == client && !p.Disconnected))
                    .Select(pair => pair.Value.Client).Distinct().ToArray() : null;
            var payload = JsonSerializer.Serialize(new
            {
                type = "app-version", lobbyCode = state.LobbyCode, version = AppVersion, platform = "desktop",
                speechHostId, speechAccepted
            });
            foreach (var socketId in peerClientIds.Keys)
                peerManager.TrySendPeerData(socketId, payload);
            appVersionSentAt = now;
        }
        UpdateVersionWarning();
    }

    private void ApplyAppVersion(string remoteSocketId, int clientId, JsonElement data)
    {
        var state = currentGameState;
        if (AppVersion.Length == 0 || state is null ||
            !peerClientIds.TryGetValue(remoteSocketId, out var currentClientId) || currentClientId != clientId ||
            !data.TryGetProperty("lobbyCode", out var lobbyCode) ||
            lobbyCode.ValueKind != JsonValueKind.String || lobbyCode.GetString() != state.LobbyCode ||
            !data.TryGetProperty("version", out var versionElement) ||
            versionElement.ValueKind != JsonValueKind.String ||
            versionElement.GetString() is not { } version ||
            AppVersionPolicy.Compare(version, AppVersion) is null ||
            !state.Players.Any(player => player.ClientId == clientId && !player.Disconnected))
            return;
        peerAppVersions[remoteSocketId] = version;
        if (data.TryGetProperty("platform", out var platform) && platform.ValueKind == JsonValueKind.String &&
            platform.GetString() is "desktop" or "web" or "mobile")
        {
            var peer = SpeechPeer.Read(state, clientId, platform.GetString()!, data, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (state.IsHost && peer.Delegated != (peerSpeechPlatforms.TryGetValue(remoteSocketId, out var old) && old.Delegated))
                appVersionSentAt = default;
            peerSpeechPlatforms[remoteSocketId] = peer;
        }
        else peerSpeechPlatforms.TryRemove(remoteSocketId, out _);
        UpdateVersionWarning();
    }

    private void UpdateVersionWarning()
    {
        var state = currentGameState;
        var warning = string.Empty;
        if (AppVersion.Length > 0 && state is not null)
        {
            string? hostVersion = IsCurrentHost ? AppVersion : null;
            var participants = new List<(string Name, string Version)>();
            foreach (var (socketId, version) in peerAppVersions)
            {
                if (!peerClientIds.TryGetValue(socketId, out var clientId)) continue;
                if (!IsCurrentHost && clientId == hostClientId) hostVersion ??= version;
                var player = state.Players.FirstOrDefault(candidate =>
                    candidate.ClientId == clientId && !candidate.Disconnected);
                if (player is not null) participants.Add((player.Name, version));
            }
            warning = AppVersionPolicy.Warning(AppVersion, hostVersion, IsCurrentHost, participants);
        }
        if (warning == versionWarning) return;
        versionWarning = warning;
        VersionWarningChanged?.Invoke(warning);
    }

    private void SyncNosRadioReports(AmongUsState state)
    {
        var local = state.Players.FirstOrDefault(player => player.IsLocal);
        var active = state.Mod == AmongUsModType.NebulaOnTheShip &&
            state.GameState is GameState.Tasks or GameState.Discussion && local is not null;
        var session = active ? $"{state.LobbyCode}|{state.ClientId}" : string.Empty;
        if (nosRadioSession != session)
        {
            nosRadioSession = session;
            lastNosRadioSignature = string.Empty;
            lastNosRadioSentAt = default;
            nosRadioReports.Clear();
        }
        if (!active || local is null) return;

        var now = DateTimeOffset.UtcNow;
        foreach (var (playerId, report) in nosRadioReports)
        {
            if (now - report.ReceivedAt >= TimeSpan.FromSeconds(10) ||
                !state.Players.Any(player => player.Id == playerId && player.ClientId == report.ClientId &&
                    !player.Disconnected))
                nosRadioReports.TryRemove(playerId, out _);
        }

        var signature = JsonSerializer.Serialize(state.NosRadios);
        if (signature == lastNosRadioSignature && now - lastNosRadioSentAt < TimeSpan.FromSeconds(3)) return;
        foreach (var socketId in peerClientIds.Keys)
            SendNosRadioReportToPeer(socketId);
        lastNosRadioSignature = signature;
        lastNosRadioSentAt = now;
    }

    private void SyncNosPseudocide(AmongUsState state)
    {
        var local = state.Players.FirstOrDefault(player => player.IsLocal);
        var active = state.Mod == AmongUsModType.NebulaOnTheShip &&
            state.GameState is GameState.Tasks or GameState.Discussion && local is not null;
        var session = active ? $"{state.LobbyCode}|{state.ClientId}" : string.Empty;
        if (nosPseudocideSession != session)
        {
            nosPseudocideSession = session;
            nosPseudocideReports.Clear();
            lastNosPseudocideSent = null;
            lastNosPseudocideSentAt = default;
        }
        var now = DateTimeOffset.UtcNow;
        foreach (var (playerId, report) in nosPseudocideReports)
            if (now - report.ReceivedAt >= TimeSpan.FromSeconds(10) ||
                !state.Players.Any(player => player.Id == playerId && player.ClientId == report.ClientId &&
                    !player.Disconnected))
                nosPseudocideReports.TryRemove(playerId, out _);
        foreach (var player in state.Players)
            player.NosIsPseudocide = active && player.IsLocal ? state.NosLocalIsPseudocide :
                active && nosPseudocideReports.TryGetValue(player.Id, out var report) &&
                report.ClientId == player.ClientId ? report.Active : null;
        if (!active || !state.NosLocalIsPseudocide.HasValue) return;
        if (lastNosPseudocideSent == state.NosLocalIsPseudocide &&
            now - lastNosPseudocideSentAt < TimeSpan.FromSeconds(3)) return;
        foreach (var socketId in peerClientIds.Keys)
            SendNosPseudocideToPeer(socketId);
        lastNosPseudocideSent = state.NosLocalIsPseudocide;
        lastNosPseudocideSentAt = now;
    }

    private void SendNosPseudocideToPeer(string remoteSocketId)
    {
        var state = currentGameState;
        var local = state?.Players.FirstOrDefault(player => player.IsLocal);
        if (state is null || local is null || state.Mod != AmongUsModType.NebulaOnTheShip ||
            state.GameState is not (GameState.Tasks or GameState.Discussion) ||
            !state.NosLocalIsPseudocide.HasValue || !peerClientIds.ContainsKey(remoteSocketId)) return;
        peerManager.TrySendPeerData(remoteSocketId, JsonSerializer.Serialize(new
        {
            type = "nos-pseudocide",
            lobbyCode = state.LobbyCode,
            playerId = local.Id,
            active = state.NosLocalIsPseudocide.Value
        }));
    }

    private void ApplyNosPseudocide(int clientId, JsonElement data)
    {
        var state = currentGameState;
        var sender = state?.Players.FirstOrDefault(player => player.ClientId == clientId);
        if (state is null || state.Mod != AmongUsModType.NebulaOnTheShip ||
            state.GameState is not (GameState.Tasks or GameState.Discussion) ||
            sender is null || sender.IsLocal || sender.Disconnected ||
            !data.TryGetProperty("lobbyCode", out var lobbyCode) ||
            lobbyCode.ValueKind != JsonValueKind.String || lobbyCode.GetString() != state.LobbyCode ||
            !data.TryGetProperty("playerId", out var playerId) ||
            !playerId.TryGetInt32(out var parsedPlayerId) || parsedPlayerId != sender.Id ||
            !data.TryGetProperty("active", out var flag) ||
            flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return;
        var active = flag.GetBoolean();
        var changed = sender.NosIsPseudocide != active;
        sender.NosIsPseudocide = active;
        nosPseudocideReports[sender.Id] = (sender.ClientId, active, DateTimeOffset.UtcNow);
        if (changed) RefreshPeerMixes();
    }

    private void ClearNosPseudocideForClient(int clientId)
    {
        foreach (var (playerId, report) in nosPseudocideReports)
            if (report.ClientId == clientId) nosPseudocideReports.TryRemove(playerId, out _);
    }

    private void SendNosRadioReportToPeer(string remoteSocketId)
    {
        var state = currentGameState;
        var local = state?.Players.FirstOrDefault(player => player.IsLocal);
        if (state is null || local is null || state.Mod != AmongUsModType.NebulaOnTheShip ||
            state.GameState is not (GameState.Tasks or GameState.Discussion) ||
            !peerClientIds.ContainsKey(remoteSocketId))
            return;
        var payload = JsonSerializer.Serialize(new
        {
            type = "nos-radio-data",
            lobbyCode = state.LobbyCode,
            playerId = local.Id,
            radios = state.NosRadios.Select(radio => new
            {
                kind = radio.Kind,
                hearableMask = radio.HearableMask,
                nameLength = radio.Name.Length,
                name = radio.Name
            })
        });
        peerManager.TrySendPeerData(remoteSocketId, payload);
    }

    private void ApplyNosRadioReport(int clientId, JsonElement data)
    {
        var state = currentGameState;
        var sender = state?.Players.FirstOrDefault(player => player.ClientId == clientId);
        if (state is null || state.Mod != AmongUsModType.NebulaOnTheShip ||
            state.GameState is not (GameState.Tasks or GameState.Discussion) ||
            sender is null || sender.IsLocal || sender.Disconnected ||
            !data.TryGetProperty("lobbyCode", out var lobbyCode) ||
            lobbyCode.ValueKind != JsonValueKind.String || lobbyCode.GetString() != state.LobbyCode ||
            !data.TryGetProperty("playerId", out var playerId) ||
            !playerId.TryGetInt32(out var parsedPlayerId) || parsedPlayerId != sender.Id ||
            !data.TryGetProperty("radios", out var radiosElement) ||
            radiosElement.ValueKind != JsonValueKind.Array || radiosElement.GetArrayLength() > 8)
            return;

        var radios = new List<NosRadioData>();
        foreach (var element in radiosElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object ||
                !element.TryGetProperty("kind", out var kind) || !kind.TryGetInt32(out var parsedKind) ||
                !element.TryGetProperty("hearableMask", out var mask) || !mask.TryGetInt32(out var parsedMask) ||
                !element.TryGetProperty("nameLength", out var nameLength) ||
                !nameLength.TryGetInt32(out var parsedLength) || parsedLength is < 0 or > 32 ||
                !element.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                name.GetString() is not { } parsedName || parsedName.Length != parsedLength)
                return;
            radios.Add(new NosRadioData(parsedKind, parsedMask, parsedName));
        }
        var previous = nosRadioReports.TryGetValue(sender.Id, out var existing) ? existing : null;
        nosRadioReports[sender.Id] = new NosRadioReport(sender.ClientId, radios, DateTimeOffset.UtcNow);
        if (previous is null || !previous.Radios.SequenceEqual(radios))
        {
            Log("INFO", $"NoSラジオ定義: client={sender.ClientId} channels={radios.Count}");
            RefreshPeerMixes();
        }
    }

    private IReadOnlyList<NosRadioData>? GetNosRadios(AmongUsState state, Player player)
    {
        if (state.Mod != AmongUsModType.NebulaOnTheShip) return null;
        if (player.IsLocal) return state.NosRadios;
        if (!nosRadioReports.TryGetValue(player.Id, out var report) || report.ClientId != player.ClientId ||
            DateTimeOffset.UtcNow - report.ReceivedAt >= TimeSpan.FromSeconds(10)) return null;
        return report.Radios;
    }

    public IReadOnlyDictionary<int, NosRadioReport> GetNosRadioReportsSnapshot()
    {
        var now = DateTimeOffset.UtcNow;
        return nosRadioReports
            .Where(entry => now - entry.Value.ReceivedAt < TimeSpan.FromSeconds(10))
            .ToDictionary(entry => entry.Key, entry => entry.Value with
            {
                Radios = entry.Value.Radios.ToArray()
            });
    }

    private int? SenderNosRadioKind(AmongUsState state, Player sender)
    {
        int? selected = sender.IsLocal ? localRadioKind :
            impostorRadioStates.TryGetValue(sender.ClientId, out var status) ? status.NosKind : null;
        return NosRadioRules.ResolveKind(GetNosRadios(state, sender), selected);
    }

    private bool CanHearNosRadio(AmongUsState state, Player sender, Player listener)
    {
        var kind = SenderNosRadioKind(state, sender);
        return kind.HasValue && NosRadioRules.IsEnabled(kind.Value, activeLobbySettings) &&
            NosRadioRules.CanHearChannel(GetNosRadios(state, sender), listener.Id, kind.Value);
    }

    private bool CanHearNosRadioAudio(AmongUsState state, Player sender, Player listener)
    {
        var kind = SenderNosRadioKind(state, sender);
        return kind.HasValue && NosRadioRules.CanHearAudio(GetNosRadios(state, sender), sender, listener,
            kind.Value, activeLobbySettings);
    }

    private bool CanUseLocalRadioKind(AmongUsState? state, int kind)
    {
        if (state is null || kind is not (NosRadioRules.ImpostorKind or NosRadioRules.JackalKind)) return false;
        if (state.Mod != AmongUsModType.NebulaOnTheShip) return kind == NosRadioRules.ImpostorKind;
        var local = state.Players.FirstOrDefault(player => player.IsLocal);
        if (local is null) return false;
        return NosRadioRules.IsEnabled(kind, activeLobbySettings) &&
            NosRadioRules.HasChannel(GetNosRadios(state, local), kind);
    }

    private bool CanUseRadio(AmongUsState state, Player player)
    {
        if (state.Mod == AmongUsModType.NebulaOnTheShip)
            return NosRadioRules.HasEnabledChannel(GetNosRadios(state, player), activeLobbySettings);
        if (state.Mod == AmongUsModType.SuperNewRoles && player.SnrRole?.IsJackalTeam == true)
            return spatialVoiceSettings.JackalRadioEnabled && !spatialVoiceSettings.ImpostorRadioOnlyMode;
        return (state.Mod == AmongUsModType.TownOfHostForE
            ? TohRoleCatalog.IsImpostor(player) : player.IsImpostor) &&
            (spatialVoiceSettings.ImpostorRadioEnabled || spatialVoiceSettings.ImpostorRadioOnlyMode);
    }

    private void ApplyLobbySettings(LobbySettings settings)
    {
        var next = settings.Normalize();
        if (hasActiveLobbySettings && next == activeLobbySettings)
        {
            return;
        }

        activeLobbySettings = next;
        hasActiveLobbySettings = true;
        UpdateLocalJamming();
        UpdateLocalVadVisibility();
        spatialVoiceSettings = spatialVoiceSettings with
        {
            MaxDistance = next.MaxDistance,
            VisionHearing = next.VisionHearing,
            HearImpostorsInVents = next.HearImpostorsInVents,
            ImpostorsHearImpostorsInVents = next.ImpostersHearImpostersInvent,
            ImpostorRadioEnabled = next.ImpostorRadioEnabled,
            ImpostorRadioOnlyMode = next.ImpostorRadioOnlyMode,
            CommsSabotage = next.CommsSabotage,
            HearThroughCameras = next.HearThroughCameras,
            WallsBlockAudio = next.WallsBlockAudio,
            SnrPushReverb = next.SnrPushReverb,
            SnrBuskerReviveHideVoice = next.SnrBuskerReviveHideVoice,
            Haunting = next.Haunting,
            DeadOnly = next.DeadOnly,
            MeetingGhostOnly = next.MeetingGhostOnly,
            NosVoicePositions = next.NosVoicePositions,
            NosGluttonySwallowVoice = next.NosGluttonySwallowVoice,
            NosFixerJammingVoiceBlock = next.NosFixerJammingVoiceBlock,
            NosFixerJammingLowpass = next.NosFixerJammingLowpass,
            JackalRadioEnabled = next.JackalRadioEnabled,
            JackalHaunting = next.JackalHaunting,
            JackalHearOutsideVents = next.JackalHearOutsideVents,
            JackalTalkInVents = next.JackalTalkInVents,
            SidekickHaunting = next.SidekickHaunting,
            SidekickHearOutsideVents = next.SidekickHearOutsideVents,
            SidekickTalkInVents = next.SidekickTalkInVents,
            TohNeutralKillerHaunting = next.TohNeutralKillerHaunting,
            TohGhostRoles = next.TohGhostRoles,
            NosNeutralKillerHaunting = next.NosNeutralKillerHaunting,
            NosBuskerReviveHideVoice = next.NosBuskerReviveHideVoice
        };
        RefreshHeldNosRadio();
        if (options.AutoRadioTone && !impostorRadioTransmitting && !nosRadioPending && CanUseImpostorRadio)
        {
            SetImpostorRadioTransmitting(true);
        }
        if (impostorRadioTransmitting && (!CanUseImpostorRadio ||
            !CanUseLocalRadioKind(currentGameState, localRadioKind ?? NosRadioRules.ImpostorKind)))
        {
            SetImpostorRadioTransmitting(false, preserveHeldNosRadio: nosRadioPending);
        }
        LobbySettingsChanged?.Invoke(next);
        ImpostorRadioAvailabilityChanged?.Invoke(CanUseImpostorRadio);
        Log("INFO", $"ロビー音声設定更新: distance={next.MaxDistance:0.##} vent={next.HearImpostorsInVents} impostorVent={next.ImpostersHearImpostersInvent} impostorRadio={next.ImpostorRadioEnabled}");
        RefreshPeerMixes();
    }

    private void BroadcastLobbySettings()
    {
        if (!IsCurrentHost || currentJoinedLobby == "MENU" || !socket.Connected)
        {
            return;
        }

        foreach (var socketId in peerClientIds.Keys)
        {
            SendLobbySettingsToPeer(socketId);
        }
    }

    private void SendLobbySettingsToPeer(string socketId)
    {
        if (!IsCurrentHost || currentJoinedLobby == "MENU" || !socket.Connected)
        {
            return;
        }

        var payload = ownLobbySettings.ToWireJson();
        peerManager.TrySendPeerData(socketId, payload);
        _ = RunPeerOperationAsync(() => SendSignalAsync(socketId, new { type = "bcl-control", payload }));
    }

    private void SendImpostorRadioStatus()
    {
        var state = currentGameState;
        if (state is null || !socket.Connected)
        {
            return;
        }

        bool active;
        long version;
        int? kind;
        lock (radioTransmitGate)
        {
            active = impostorRadioTransmitting;
            version = impostorRadioVersion;
            kind = localRadioKind;
            lastRadioStatusSentAt = DateTimeOffset.UtcNow;
        }

        var payload = NosRadioStatusWire.Build(active, version,
            state.Mod == AmongUsModType.NebulaOnTheShip ? kind : null);
        foreach (var socketId in peerClientIds.Keys)
        {
            peerManager.TrySendPeerData(socketId, payload);
            _ = RunPeerOperationAsync(() => SendSignalAsync(socketId, new { type = "bcl-control", payload }));
        }
        Log("INFO", $"インポスターラジオ送信: active={active} version={version}");
    }

    private bool CanReceiveRadioAudio(string remoteSocketId)
    {
        if (!peerClientIds.TryGetValue(remoteSocketId, out var clientId))
        {
            return false;
        }

        var state = currentGameState;
        var sender = state?.Players.FirstOrDefault(candidate => candidate.IsLocal);
        var listener = state?.Players.FirstOrDefault(candidate => candidate.ClientId == clientId);
        if (state is null || sender is null || listener is null || listener.Disconnected || listener.Bugged) return false;
        if (IsOwnClientPeer(state, clientId)) return false;
        if (state.Mod == AmongUsModType.NebulaOnTheShip)
            return CanHearNosRadioAudio(state, sender, listener);
        // 3.2.12: SNR jackal radio also reaches ghosts.
        var jackalGhost = SpatialVoicePolicy.CanHearJackalRadioAsGhost(listener, sender, spatialVoiceSettings);
        if (state.Mod == AmongUsModType.SuperNewRoles && sender.SnrRole?.IsJackalTeam == true)
            return spatialVoiceSettings.JackalRadioEnabled && !spatialVoiceSettings.ImpostorRadioOnlyMode &&
                (listener.SnrRole?.IsJackalTeam == true && !listener.IsDead || jackalGhost);
        return listener.IsDead || !listener.IsDead &&
            (state.Mod == AmongUsModType.TownOfHostForE
                ? TohRoleCatalog.IsImpostor(listener) : listener.IsImpostor);
    }

    private async Task SendAutoRadioToneAsync(CancellationToken cancellationToken)
    {
        const int samplesPerFrame = 960;
        var frame = new byte[samplesPerFrame * sizeof(short)];
        long frameNumber = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (impostorRadioTransmitting)
                {
                    SendAutoRadioFrame(frame, frameNumber);
                    frameNumber++;
                }
                await Task.Delay(20, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void SendAutoRadioFrame(byte[] frame, long frameNumber)
    {
        const int samplesPerFrame = 960;
        for (var sample = 0; sample < samplesPerFrame; sample++)
        {
            var value = (short)(Math.Sin(2d * Math.PI * 440d *
                (frameNumber * samplesPerFrame + sample) / 48_000d) * 6000d);
            BitConverter.TryWriteBytes(frame.AsSpan(sample * sizeof(short), sizeof(short)), value);
        }

        var sent = peerManager.BroadcastMonoPcm48k(frame, CanReceiveRadioAudio);
        if (frameNumber % 50 != 0) return;
        var recipientClients = peerClientIds
            .Where(peer => CanReceiveRadioAudio(peer.Key))
            .Select(peer => peer.Value)
            .Distinct()
            .Order()
            .ToArray();
        Log("RADIO-TEST", $"state={currentGameState?.GameState} recipients={sent} clientIds=[{string.Join(',', recipientClients)}] frame={frameNumber}");
    }

    private void ApplyImpostorRadioStatus(int clientId, JsonElement data, bool active)
    {
        int? kind = null;
        if (data.TryGetProperty("nosRadioKind", out var kindElement) &&
            kindElement.ValueKind != JsonValueKind.Null)
        {
            if (!kindElement.TryGetInt32(out var parsedKind) ||
                parsedKind is not (NosRadioRules.ImpostorKind or NosRadioRules.JackalKind)) return;
            kind = parsedKind;
        }
        var sender = currentGameState?.Players.FirstOrDefault(player => player.ClientId == clientId);
        if (active && (sender is null || sender.IsDead || currentGameState is null ||
            currentGameState.Mod != AmongUsModType.NebulaOnTheShip && !CanUseRadio(currentGameState, sender)))
        {
            return;
        }

        var version = data.TryGetProperty("impostorRadioVersion", out var versionElement) &&
                      versionElement.TryGetInt64(out var parsedVersion)
            ? parsedVersion
            : -1;
        if (impostorRadioStates.TryGetValue(clientId, out var previous) && version < previous.Version)
        {
            return;
        }

        impostorRadioStates[clientId] = new RadioStatus(version, active, DateTimeOffset.UtcNow,
            active ? kind : null);
        if (previous?.Active != active || previous?.NosKind != kind)
        {
            Log("INFO", $"インポスターラジオ: client={clientId} active={active}");
            RefreshPeerMixes();
        }
    }

    private bool IsImpostorRadioActive(int clientId) =>
        impostorRadioStates.TryGetValue(clientId, out var status) &&
        status.Active && DateTimeOffset.UtcNow - status.SeenAt < TimeSpan.FromSeconds(3);

    private void RefreshPeerMixes()
    {
        foreach (var (socketId, clientId) in peerClientIds)
        {
            RefreshPeerMix(socketId, clientId);
        }

        LogMixSnapshot();
    }

    private void RefreshPeerMix(string socketId, int clientId)
    {
        audioSession?.SetInterviewPeer(socketId, -1, false);
        audioSession?.SetParrotPeer(socketId, -1, false, 0);
        audioSession?.SetHeroPeer(socketId, -1, false);
        if (currentGameState is null)
        {
            return;
        }

        // As in the released VoiceController, a second voice socket attached
        // to our game client is never an audible remote player.
        if (IsOwnClientPeer(currentGameState, clientId))
        {
            var ownClientMix = new PeerVoiceMix(0d, 0d, 0d, "same-client");
            audioSession?.SetPeerMix(socketId, ownClientMix);
            audioSession?.UpdatePeerMegaphoneRecording(socketId, null, false, 0d);
            audioSession?.UpdatePeerDyingVoice(socketId, null, false, false, 0d);
            PeerMixChanged?.Invoke(clientId, ownClientMix);
            return;
        }

        var me = currentGameState.Players.FirstOrDefault(player => player.IsLocal);
        var other = currentGameState.Players.FirstOrDefault(player => player.ClientId == clientId);
        if (me is null || other is null)
        {
            var unmappedMix = new PeerVoiceMix(0d, 0d, 0d, "unmapped-player");
            audioSession?.SetPeerMix(socketId, unmappedMix);
            audioSession?.UpdatePeerMegaphoneRecording(socketId, null, false, 0d);
            audioSession?.UpdatePeerDyingVoice(socketId, null, false, false, 0d);
            PeerMixChanged?.Invoke(clientId, unmappedMix);
            return;
        }

        var mix = SpatialVoicePolicy.Calculate(currentGameState, me, other, spatialVoiceSettings,
            IsImpostorRadioActive(clientId), CanHearNosRadioAudio(currentGameState, other, me),
            airshipSpawnFallback.IsActive(currentGameState, DateTimeOffset.UtcNow));
        var playerConfig = PlayerAudioConfig.For(other, Volatile.Read(ref playerConfigs));
        mix = RokuroVoicePolicy.Apply(currentGameState, me, other, spatialVoiceSettings, mix,
            localVoiceEffectStrengths.RokuroVoice, activeLobbySettings.NosRokurokubiVoiceEffect,
            IsImpostorRadioActive(clientId), airshipSpawnFallback.IsActive(currentGameState, DateTimeOffset.UtcNow));
        audioSession?.SetInterviewPeer(socketId, other.Id, !other.Disconnected && !playerConfig.IsMuted && playerConfig.Volume > 0d);
        audioSession?.SetParrotPeer(socketId, other.Id, !other.Disconnected && !other.IsDead && !playerConfig.IsMuted && playerConfig.Volume > 0d && !IsImpostorRadioActive(clientId), playerConfig.IsMuted ? 0d : playerConfig.Volume);
        bool remoteSpeech = peerSpeechPlatforms.TryGetValue(socketId, out var speechPeer) &&
            speechPeer.Current(currentGameState, clientId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) &&
            NosHeroSpeech.RecogniseHere(false, currentGameState.IsHost, speechPeer.Platform, speechPeer.Delegated);
        // The addon limits ghost recognition to an open voice-authentication task.
        audioSession?.SetHeroPeer(socketId, other.Id, remoteSpeech && !other.Disconnected);
        mix = playerConfig.Apply(mix);
        var effect = VoiceEffectRuntimePolicy.Select(currentGameState, me, other,
            activeLobbySettings, spatialVoiceSettings, mix, localVoiceEffectStrengths,
            voiceEffectStrength, IsImpostorRadioActive(clientId));
        // The existing falling mix uses a living voice copy, so this reverb is
        // the push effect, never the separate ghost-hearing response.
        if (effect.PushActive) mix = mix with { Reverb = false };
        var deathEchoActive = VoiceEffectRuntimePolicy.ShouldRecordBibiri(currentGameState, effect.BibiriTuning) &&
            !other.Disconnected && !playerConfig.IsMuted && playerConfig.Volume > 0d && !deafened;
        var deathEchoEvent = currentGameState.NosBibiriEchoes
            .FirstOrDefault(item => item.PlayerId == other.Id)?.UnixMs;
        audioSession?.SetPeerMix(socketId, mix, effect.Tuning, effect.Grit,
            deathEchoActive, other.IsDead, deathEchoEvent, effect.BibiriTuning, NosBitCharacterState.For(currentGameState, other));
        audioSession?.UpdatePeerMegaphoneRecording(socketId,
            currentGameState.NosMegaphones.FirstOrDefault(entry => entry.PlayerId == other.Id),
            currentGameState.Mod == AmongUsModType.NebulaOnTheShip &&
            currentGameState.GameState == GameState.Tasks && !other.Disconnected &&
            !(SpatialVoicePolicy.IsGluttonySwallowed(currentGameState, other) &&
              spatialVoiceSettings.NosGluttonySwallowVoice == "mute"),
            playerConfig.IsMuted ? 0d : playerConfig.Volume *
                (SpatialVoicePolicy.IsGluttonySwallowed(currentGameState, other) &&
                 spatialVoiceSettings.NosGluttonySwallowVoice == "quiet" ? 0.1d : 1d),
            SpatialVoicePolicy.IsGluttonySwallowed(currentGameState, other) &&
            spatialVoiceSettings.NosGluttonySwallowVoice == "quiet");
        var dyingVoice = currentGameState.NosDyingVoices.FirstOrDefault(entry => entry.PlayerId == other.Id);
        double dyingVoiceGain = NosDyingVoiceRecording.DistanceGain(dyingVoice, me, currentGameState.GameState);
        audioSession?.UpdatePeerDyingVoice(socketId, dyingVoice,
            currentGameState.Mod == AmongUsModType.NebulaOnTheShip &&
            currentGameState.GameState is GameState.Tasks or GameState.Discussion &&
            other.IsDead && !other.Disconnected && !playerConfig.IsMuted,
            dyingVoiceGain > 0, playerConfig.Volume * dyingVoiceGain);
        PeerMixChanged?.Invoke(clientId, mix);
    }

    private void StartGameTracking(int processId)
    {
        using var process = Process.GetProcessById(processId);
        var processInfo = GameProcessScanner.CreateProcessInfo(process);
        gameReader = new AmongUsMemoryReaderService();
        gameReader.Error += (_, message) => Log("ERROR", $"game reader: {message}");
        gameReader.StateChanged += (_, state) => _ = SynchronizeGameStateAsync(state);
        gameReader.SetProcess(processInfo);
        gameReader.Start();
        Log("INFO", $"Among Us状態追跡開始 pid={processId}");
    }

    private async Task SynchronizeGameStateAsync(AmongUsState state)
    {
        if (lifetimeToken.IsCancellationRequested) return;
        var acquired = false;
        try
        {
            await gameStateGate.WaitAsync(lifetimeToken);
            acquired = true;
            await SynchronizeGameStateCoreAsync(state);
        }
        catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Log("ERROR", $"ゲーム状態同期失敗: {exception.Message}");
        }
        finally
        {
            if (acquired) gameStateGate.Release();
        }
    }

    private async Task SynchronizeGameStateCoreAsync(AmongUsState state)
    {
        var wasHost = currentGameState?.IsHost == true;
        ApplyGameState(state);
        if (!socket.Connected) return;
        if (mobileHostEnabled && mobileRunning && state.GameState is not (GameState.Menu or GameState.Unknown) &&
            DateTimeOffset.UtcNow - lastMobileFrameSentAt >= TimeSpan.FromMilliseconds(100))
        {
            try
            {
                var frame = MobileGameStateWire.Create(state, activeLobbySettings, MobileFrameProvider?.Invoke(state));
                await socket.EmitAsync("signal", new { to = state.LobbyCode + "_mobile", data = frame })
                    .WaitAsync(lifetimeToken);
                lastMobileFrameSentAt = DateTimeOffset.UtcNow;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                lastMobileFrameSentAt = DateTimeOffset.UtcNow;
                Log("WARN", $"Web版へのゲーム状態送信失敗: {error.Message}");
            }
        }
        var local = state.Players.FirstOrDefault(player => player.IsLocal);
        // The released controller remains in the known lobby when the
        // end-game screen temporarily has no local PlayerControl. It uses
        // player ID 0 if a reconnect happens before the new roster appears.
        var targetLobby = state.GameState is GameState.Menu or GameState.Unknown ? "MENU" : state.LobbyCode;
        var version = Volatile.Read(ref serverConnectionVersion);
        if (string.Equals(targetLobby, currentJoinedLobby, StringComparison.Ordinal) &&
            (targetLobby == "MENU" || Volatile.Read(ref joinedConnectionVersion) == version))
        {
            if (state.IsHost && !wasHost)
            {
                ApplyLobbySettings(ownLobbySettings);
                BroadcastLobbySettings();
            }
            await PublishPublicLobbyIfChangedAsync(state);
            return;
        }

        if (impostorRadioTransmitting) SetImpostorRadioTransmitting(false);
        await socket.EmitAsync("leave").WaitAsync(lifetimeToken);
        currentJoinedLobby = "MENU";
        lastPublishedPublicLobbySignature = string.Empty;
        ResetPeerState();
        spatialVoiceSettings = new SpatialVoiceSettings(
            SpatialAudio: spatialAudioEnabled,
            CrewVolumeAsGhost: crewVolumeAsGhost,
            GhostVolumeAsImpostor: ghostVolumeAsImpostor);
        activeLobbySettings = new LobbySettings();
        hasActiveLobbySettings = false;
        UpdateLocalJamming();
        UpdateLocalVadVisibility();
        LobbySettingsChanged?.Invoke(null);
        hostClientId = state.HostId > 0 ? state.HostId : null;
        impostorRadioStates.Clear();
        nosRadioReports.Clear();
        nosPseudocideReports.Clear();
        nosRadioSession = string.Empty;
        nosPseudocideSession = string.Empty;
        if (targetLobby == "MENU")
        {
            Log("INFO", "ゲーム状態に追従してロビー退出");
            return;
        }

        var localPlayerId = local?.Id ?? 0;
        await socket.EmitAsync("id", localPlayerId, state.ClientId, string.Empty, string.Empty, state.ClientId.ToString()).WaitAsync(lifetimeToken);
        await socket.EmitAsync("join", targetLobby, localPlayerId, state.ClientId, state.IsHost).WaitAsync(lifetimeToken);
        // A disconnect can run while the send is awaiting transport I/O.
        // Never restore membership belonging to that disconnected socket.
        if (!socket.Connected || version != Volatile.Read(ref serverConnectionVersion)) return;
        Volatile.Write(ref joinedConnectionVersion, version);
        currentJoinedLobby = targetLobby;
        Log("INFO", $"ゲーム状態に追従してロビー参加 code={targetLobby} client={state.ClientId} player={localPlayerId}");
        if (state.IsHost)
        {
            ApplyLobbySettings(ownLobbySettings);
            BroadcastLobbySettings();
        }
        await PublishPublicLobbyIfChangedAsync(state);
        LobbySettingsChanged?.Invoke(CurrentLobbySettings);
    }

    private async Task RecoverServerSessionAsync()
    {
        if (lifetimeToken.IsCancellationRequested) return;
        var acquired = false;
        try
        {
            await gameStateGate.WaitAsync(lifetimeToken);
            acquired = true;
            // Read the latest snapshot after acquiring the gate; an old snapshot
            // captured by OnConnected could otherwise rejoin a lobby already left.
            if (currentGameState is { } state)
                await SynchronizeGameStateCoreAsync(state);
            else if (options.LobbyCode is { } lobby && socket.Connected &&
                (currentJoinedLobby != lobby || Volatile.Read(ref joinedConnectionVersion) != Volatile.Read(ref serverConnectionVersion)))
                await JoinLobbyCoreAsync();
        }
        catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Log("ERROR", $"サーバー再接続後のロビー復旧失敗: {exception.Message}");
        }
        finally
        {
            if (acquired) gameStateGate.Release();
        }
    }

    private void LogMixSnapshot()
    {
        if (currentGameState is null || peerClientIds.Count == 0)
        {
            return;
        }

        var me = currentGameState.Players.FirstOrDefault(player => player.IsLocal);
        if (me is null)
        {
            return;
        }

        var mixes = peerClientIds
            .Select(pair =>
            {
                if (IsOwnClientPeer(currentGameState, pair.Value))
                    return $"{pair.Value}:0.000:0.00:same-client";
                var player = currentGameState.Players.FirstOrDefault(candidate => candidate.ClientId == pair.Value);
                var mix = player is null
                    ? new PeerVoiceMix(0d, 0d, 0d, "unmapped-player")
                    : SpatialVoicePolicy.Calculate(currentGameState, me, player, spatialVoiceSettings,
                        IsImpostorRadioActive(pair.Value), CanHearNosRadioAudio(currentGameState, player, me),
                        airshipSpawnFallback.IsActive(currentGameState, DateTimeOffset.UtcNow));
                return $"{pair.Value}:{mix.Gain:0.000}:{mix.Pan:0.00}:{mix.Reason}";
            })
            .Order(StringComparer.Ordinal)
            .ToArray();
        var signature = string.Join('|', mixes);
        if (signature == lastMixSignature)
        {
            return;
        }

        lastMixSignature = signature;
        Log("MIX", signature);
    }

    private async Task RunPeerOperationAsync(Func<Task> operation)
    {
        try
        {
            lifetimeToken.ThrowIfCancellationRequested();
            await operation();
        }
        catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Log("ERROR", $"WebRTC処理失敗: {exception.Message}");
        }
    }

    private async Task RunPeerOperationAsync(string remoteSocketId, Func<Task> operation)
    {
        if (lifetimeToken.IsCancellationRequested) return;
        PeerOperationGate gate;
        lock (peerOperationGateLock)
        {
            if (lifetimeToken.IsCancellationRequested) return;
            if (!peerOperationGates.TryGetValue(remoteSocketId, out gate!))
                peerOperationGates[remoteSocketId] = gate = new PeerOperationGate();
            gate.Users++;
            if (++inFlightPeerOperations == 1)
                peerOperationsDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        var acquired = false;
        try
        {
            await gate.Semaphore.WaitAsync(lifetimeToken);
            acquired = true;
            await RunPeerOperationAsync(operation);
        }
        catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (acquired) gate.Semaphore.Release();
            lock (peerOperationGateLock)
            {
                if (--gate.Users == 0)
                {
                    peerOperationGates.Remove(remoteSocketId);
                    gate.Semaphore.Dispose();
                }
                if (--inFlightPeerOperations == 0) peerOperationsDrained.TrySetResult();
            }
        }
    }

    internal static async Task VerifyPeerOperationGateLifetimeAsync()
    {
        await using var probe = new VoiceServerProbe(ProbeOptions.Parse(["--self-test"]),
            "peer-gate-test", sendDiagnosticProbe: false);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<int>();
        var first = probe.RunPeerOperationAsync("same-peer", async () =>
        {
            order.Add(1);
            firstEntered.TrySetResult();
            await releaseFirst.Task;
            order.Add(2);
        });
        await firstEntered.Task;
        var second = probe.RunPeerOperationAsync("same-peer", () =>
        {
            order.Add(3);
            return Task.CompletedTask;
        });
        int overlappingGateCount;
        lock (probe.peerOperationGateLock) overlappingGateCount = probe.peerOperationGates.Count;
        var ranEarly = order.Count != 1;
        releaseFirst.TrySetResult();
        await Task.WhenAll(first, second);
        if (overlappingGateCount != 1 || ranEarly || !order.SequenceEqual([1, 2, 3]))
            throw new InvalidOperationException("Operations for one peer were not serialized.");

        var churn = Enumerable.Range(0, 1_000).Select(index =>
            probe.RunPeerOperationAsync($"departed-{index}", async () => await Task.Yield()));
        await Task.WhenAll(churn);
        lock (probe.peerOperationGateLock)
        {
            if (probe.peerOperationGates.Count != 0 || probe.inFlightPeerOperations != 0)
                throw new InvalidOperationException("Completed peer operations retained their gates.");
        }
        var disposeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = probe.RunPeerOperationAsync("during-dispose", async () =>
        {
            disposeEntered.TrySetResult();
            await releaseDispose.Task;
        });
        await disposeEntered.Task;
        var disposal = probe.DisposeAsync().AsTask();
        var disposedEarly = disposal.IsCompleted;
        var lateOperationRan = false;
        await probe.RunPeerOperationAsync("after-dispose", () =>
        {
            lateOperationRan = true;
            return Task.CompletedTask;
        });
        releaseDispose.TrySetResult();
        await Task.WhenAll(pending, disposal);
        if (disposedEarly || lateOperationRan)
            throw new InvalidOperationException("Disposal did not drain active peer operations safely.");
        Console.WriteLine("[PASS] Peer operations serialize, release 1,000 departed socket gates, and drain on disposal");
    }

    private Task SendSignalAsync(string remoteSocketId, object data)
    {
        if (lifetimeToken.IsCancellationRequested) return Task.FromCanceled(lifetimeToken);
        return socket.EmitAsync("signal", new { to = remoteSocketId, data }).WaitAsync(lifetimeToken);
    }

    private static string DescribeCandidate(JsonElement signal)
    {
        if (!signal.TryGetProperty("candidate", out var candidate))
        {
            return string.Empty;
        }
        var text = candidate.ValueKind == JsonValueKind.String
            ? candidate.GetString()
            : candidate.TryGetProperty("candidate", out var value) ? value.GetString() : null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var typeIndex = Array.IndexOf(parts, "typ");
        var candidateType = typeIndex >= 0 && typeIndex + 1 < parts.Length ? parts[typeIndex + 1] : "unknown";
        var protocol = parts.Length > 2 && parts[2].Equals("udp", StringComparison.OrdinalIgnoreCase)
            ? "udp"
            : parts.Length > 2 && parts[2].Equals("tcp", StringComparison.OrdinalIgnoreCase) ? "tcp" : "other";
        var component = parts.Length > 1 && ushort.TryParse(parts[1], out var parsedComponent)
            ? parsedComponent.ToString() : "?";
        var addressKind = parts.Length > 4 && parts[4].EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            ? "mdns"
            : "ip";
        var lineIndex = candidate.ValueKind == JsonValueKind.Object &&
            candidate.TryGetProperty("sdpMLineIndex", out var line) && line.TryGetInt32(out var index)
                ? index.ToString() : "?";
        return $"({candidateType}/{protocol}/component={component}/{addressKind}/mline={lineIndex})";
    }

    private void Observe(string eventName)
    {
        socket.On(eventName, response =>
        {
            var payload = response.GetValue<JsonElement>();
            Log("EVENT", $"{eventName} {payload.GetRawText()}");
        });
    }

    private async Task JoinLobbyAsync()
    {
        await gameStateGate.WaitAsync(lifetimeToken);
        try
        {
            if (socket.Connected && (currentJoinedLobby != options.LobbyCode ||
                Volatile.Read(ref joinedConnectionVersion) != Volatile.Read(ref serverConnectionVersion)))
                await JoinLobbyCoreAsync();
        }
        finally
        {
            gameStateGate.Release();
        }
    }

    private async Task JoinLobbyCoreAsync()
    {
        Log(
            "INFO",
            $"ロビー参加: code={options.LobbyCode} playerId={options.PlayerId} clientId={options.ClientId} host={options.IsHost}");

        var version = Volatile.Read(ref serverConnectionVersion);
        // TanukiBCL v3.2.7 ConnectionController.joinLobby と同じ送信順序・引数。
        await socket.EmitAsync("leave").WaitAsync(lifetimeToken);
        await socket.EmitAsync("id", options.PlayerId, options.ClientId, string.Empty, string.Empty, string.Empty).WaitAsync(lifetimeToken);
        await socket.EmitAsync("join", options.LobbyCode!, options.PlayerId, options.ClientId, options.IsHost).WaitAsync(lifetimeToken);
        if (!socket.Connected || version != Volatile.Read(ref serverConnectionVersion)) return;
        Volatile.Write(ref joinedConnectionVersion, version);
        currentJoinedLobby = options.LobbyCode!;
        if (currentGameState is { } state)
            await PublishPublicLobbyIfChangedAsync(state);
    }

    public ValueTask DisposeAsync()
    {
        lock (disposalGate)
        {
            return new ValueTask(disposalTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        TryCleanup("session cancellation", lifetimeCancellation.Cancel);
        TryCleanup("game reader", () => gameReader?.Dispose());
        // Drain the in-flight game join/reload. Its socket waits use lifetimeToken.
        await gameStateGate.WaitAsync();
        try
        {
            // Cancellation stops new registrations under the gate lock. Drain all
            // registered operations before disposing the peer manager they use.
            Task peerDrain;
            lock (peerOperationGateLock) peerDrain = peerOperationsDrained.Task;
            await peerDrain;
            if (socket.Connected)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await socket.EmitAsync("leave").WaitAsync(timeout.Token);
                    await socket.DisconnectAsync().WaitAsync(timeout.Token);
                }
                catch (Exception exception)
                {
                    Log("WARN", $"終了処理: {exception.Message}");
                }
            }

            TryCleanup("audio session", () => audioSession?.Dispose());
            TryCleanup("NoS voice-role sender", nosVoiceRoleSender.Dispose);
            TryCleanup("NoS host voice relay", nosHostVoiceRelay.Dispose);
            TryCleanup("peer manager", peerManager.Dispose);
            TryCleanup("voice socket", socket.Dispose);
        }
        finally
        {
            gameStateGate.Release();
            // Memory-reader callbacks can already be queued when Dispose is
            // called. Leave this managed semaphore alive so late callbacks can
            // observe cancellation instead of touching a disposed gate.
        }
    }

    private void TryCleanup(string resource, Action cleanup)
    {
        try { cleanup(); }
        catch (Exception exception) { Log("WARN", $"終了処理 ({resource}): {exception.Message}"); }
    }

    private void Log(string level, string message)
    {
        Console.WriteLine($"{DateTimeOffset.Now:HH:mm:ss.fff} [{label}/{level}] {message}");
    }

    private sealed record RadioStatus(long Version, bool Active, DateTimeOffset SeenAt, int? NosKind);

    private sealed class PeerOperationGate
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    public sealed record NosRadioReport(int ClientId, IReadOnlyList<NosRadioData> Radios, DateTimeOffset ReceivedAt);
}
