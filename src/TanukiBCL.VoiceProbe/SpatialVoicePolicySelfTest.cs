using System.Buffers;
using System.Text.Json;
using NAudio.Wave;
using SIPSorcery.Net;
using TanukiBCL.VoiceProbe.GameMemory;

namespace TanukiBCL.VoiceProbe;

internal static class SpatialVoicePolicySelfTest
{
    public static int Run()
    {
        PublicLobbyAnnouncement.Verify();
        RokuroVoiceSelfTest.Verify();
        SnrMeetingSelfTest.Verify();
        ObsOverlaySelfTest.Verify();
        var failures = 0;
        Check("Voice tuning:11effects, signed pitch, independent axes, normalization and persistence", true,
            VoiceEffectTuningSelfTest.Verify());
        VoiceEffectRuntimeSelfTest.Verify(Check);
        EffectTransitionSelfTest.Verify(Check);
        EffectPeakSafetySelfTest.Verify(Check);
        var buskerListener = new Player { Id = 1, ClientId = 1, IsImpostor = true };
        var kiteState = new AmongUsState { GameState = GameState.Tasks, Mod = AmongUsModType.NebulaOnTheShip,
            NosAddonIds = ["tanuki.bcl.roles"], NosKites = [1] };
        var kiteTarget = new Player { Id = 2, ClientId = 2, X = 1 };
        PeerVoiceMix ListenToKite() => SpatialVoicePolicy.Calculate(kiteState, buskerListener, kiteTarget, new SpatialVoiceSettings());
        var ground = ListenToKite();
        kiteState.NosKites.Add(2);
        var airborne = ListenToKite();
        Check("Kite speaker only: distance, echo and reverb", true, ground.Audible && !ground.RadioEcho &&
            airborne.Gain == ground.Gain * 0.45d && airborne.RadioEcho && airborne.Reverb && airborne.ReverbStrength == 35);
        kiteState.NosLimitSpeechMuted.Add(2);
        Check("Kite mute preserved", false, ListenToKite().Audible);
        kiteState.NosLimitSpeechMuted.Clear();
        kiteState.GameState = GameState.Discussion;
        Check("Kite meeting reset", false, ListenToKite().RadioEcho);
        kiteState.GameState = GameState.Tasks;
        kiteState.NosKites.Clear();
        Check("Kite landing reset", true, ListenToKite() == ground);
        var snrBusker = new Player { Id = 2, ClientId = 2, X = 1, IsDead = true,
            SnrRole = new SnrRoleData(1, "Busker", null, null, null, null,
                BuskerPseudocideActive: true) };
        var snrBuskerState = new AmongUsState { GameState = GameState.Tasks,
            Mod = AmongUsModType.SuperNewRoles };
        var snrBuskerSettings = new SpatialVoiceSettings(Haunting: true,
            SnrBuskerReviveHideVoice: true);
        Check("SNR Busker effect state is required", true,
            !SpatialVoicePolicy.Calculate(snrBuskerState, buskerListener, snrBusker, snrBuskerSettings).Audible &&
            SpatialVoicePolicy.Calculate(snrBuskerState, buskerListener,
                new Player { Id = 2, ClientId = 2, X = 1, IsDead = true,
                    SnrRole = snrBusker.SnrRole with { BuskerPseudocideActive = null } },
                snrBuskerSettings).Audible);
        Check("SNR Busker effect state controls fake death", true,
            SpatialVoicePolicy.Calculate(snrBuskerState, buskerListener,
                new Player { Id = 2, ClientId = 2, X = 1, IsDead = true,
                    SnrRole = snrBusker.SnrRole with { BuskerPseudocideActive = false } },
                snrBuskerSettings).Audible &&
            !SpatialVoicePolicy.Calculate(snrBuskerState, buskerListener,
                new Player { Id = 2, ClientId = 2, X = 1, IsDead = false,
                    SnrRole = snrBusker.SnrRole with { BuskerPseudocideActive = true } },
                snrBuskerSettings).Audible);
        var nosBusker = new Player { Id = 2, ClientId = 2, X = 1, IsDead = true,
            NosRole = new NosRoleData(1, "busker", "バスカー", "Busker.Ability", false),
            NosIsPseudocide = true };
        var nosBuskerState = new AmongUsState { GameState = GameState.Tasks,
            Mod = AmongUsModType.NebulaOnTheShip };
        Check("NoS Busker fake death is hidden only while active", true,
            !SpatialVoicePolicy.Calculate(nosBuskerState, buskerListener, nosBusker,
                new SpatialVoiceSettings(Haunting: true, NosBuskerReviveHideVoice: true)).Audible &&
            SpatialVoicePolicy.Calculate(nosBuskerState, buskerListener, nosBusker,
                new SpatialVoiceSettings(Haunting: true)).Audible);
        Check("NoS published pseudocide is required", true,
            SpatialVoicePolicy.Calculate(nosBuskerState, buskerListener,
                new Player { Id = 2, ClientId = 2, X = 1, IsDead = true,
                    NosRole = nosBusker.NosRole, NosIsPseudocide = false },
                new SpatialVoiceSettings(Haunting: true, NosBuskerReviveHideVoice: true)).Audible &&
            SpatialVoicePolicy.Calculate(nosBuskerState, buskerListener,
                new Player { Id = 2, ClientId = 2, X = 1, IsDead = true,
                    NosRole = nosBusker.NosRole },
                new SpatialVoiceSettings(Haunting: true, NosBuskerReviveHideVoice: true)).Audible &&
            !SpatialVoicePolicy.Calculate(nosBuskerState, buskerListener,
                new Player { Id = 2, ClientId = 2, X = 1, IsDead = false,
                    NosRole = nosBusker.NosRole,
                    NosIsPseudocide = true },
                new SpatialVoiceSettings(Haunting: true, NosBuskerReviveHideVoice: true)).Audible);
        var duplicateClientState = new AmongUsState { ClientId = 2 };
        Check("duplicate voice sessions on one game client stay muted", true,
            VoiceServerProbe.IsOwnClientPeer(duplicateClientState, 2) &&
            !VoiceServerProbe.IsOwnClientPeer(duplicateClientState, 3));
        Check("ghost reverb: impulse, tail, bypass, and reset", true,
            GhostReverbSelfTest.Verify());
        var overlayState = new AmongUsState { GameState = GameState.Tasks, Players =
        [
            new Player { Id = 0, ClientId = 1, IsLocal = true },
            new Player { Id = 1, ClientId = 2, InVent = true },
            new Player { Id = 2, ClientId = 3, IsDead = true }
        ] };
        var overlayPeers = new Dictionary<int, OverlayPeerStatus>
        {
            [2] = new(true, true, false), [3] = new(true, true, false)
        };
        var overlayPlayers = OverlaySelection.Select(overlayState, overlayPeers, false, false, true);
        var proximityState = new AmongUsState { GameState = GameState.Tasks, Players =
        [
            new Player { Id = 0, ClientId = 1, IsLocal = true },
            new Player { Id = 1, ClientId = 2 },
            new Player { Id = 2, ClientId = 3 }
        ] };
        var proximityPeers = new Dictionary<int, OverlayPeerStatus>
        {
            [2] = new(true, true, false, true),
            [3] = new(true, true, false, false)
        };
        Check("overlay: tasks only audible speakers glow", true,
            OverlaySelection.Select(proximityState, proximityPeers, false, false, false)
                .Where(entry => entry.Talking).Select(entry => entry.Player.ClientId).SequenceEqual([2]));
        Check("overlay: compact excludes distant active speakers", true,
            OverlaySelection.Select(proximityState, proximityPeers, false, false, true)
                .Select(entry => entry.Player.ClientId).SequenceEqual([2]));
        proximityPeers[3] = new(true, true, false, true);
        Check("overlay: approaching speaker becomes visible", true,
            OverlaySelection.Select(proximityState, proximityPeers, false, false, true).Count == 2);
        proximityPeers[3] = new(true, true, false, false);
        proximityState.GameState = GameState.Discussion;
        Check("overlay: discussion retains VAD regardless of task proximity", true,
            OverlaySelection.Select(proximityState, proximityPeers, false, false, false)
                .Single(entry => entry.Player.ClientId == 3).Talking);
        Check("overlay: local radio enabled without forcing VAD", true,
            OverlaySelection.Select(overlayState, overlayPeers, false, false, false, true)
                .Single(entry => entry.Player.IsLocal) is { UsingRadio: true, VoiceActive: false });
        Check("overlay: local radio release clears badge", false,
            OverlaySelection.Select(overlayState, overlayPeers, true, false, false, false)
                .Single(entry => entry.Player.IsLocal).UsingRadio);
        Check("overlay: radio alone does not bypass compact VAD filter", false,
            OverlaySelection.Select(overlayState, overlayPeers, false, false, true, true)
                .Any(entry => entry.Player.IsLocal));
        overlayPeers[2] = new(true, true, true);
        Check("overlay: simultaneous radio users retain independent state", true,
            OverlaySelection.Select(overlayState, overlayPeers, true, false, false, true)
                .Count(entry => entry.UsingRadio) == 2);
        overlayPeers[2] = new(true, true, false);
        Check("overlay: compact selects active vent voice without speaking ring", true,
            overlayPlayers.Count == 1 && overlayPlayers[0] is { VoiceActive: true, Talking: false } &&
            overlayPlayers[0].Player.ClientId == 2);
        overlayState.Players[0].IsDead = true;
        Check("overlay: ghosts see other ghost participants", true,
            OverlaySelection.Select(overlayState, overlayPeers, false, false, true)
                .Any(player => player.Player.ClientId == 3));
        overlayState.Players[0].IsDead = false;
        Check("overlay: unrevealed task death remains visible to living players", true,
            OverlaySelection.Select(overlayState, overlayPeers, false, false, false, false,
                new Dictionary<int, bool> { [3] = false }).Any(player => player.Player.ClientId == 3));
        Check("overlay: discussion-revealed death is hidden from living players", false,
            OverlaySelection.Select(overlayState, overlayPeers, false, false, false, false,
                new Dictionary<int, bool> { [3] = true }).Any(player => player.Player.ClientId == 3));
        var radioLocal = new Player { Id = 0, ClientId = 1, IsLocal = true, IsImpostor = true };
        var radioRemote = new Player { Id = 1, ClientId = 2, IsImpostor = true };
        var radioState = new AmongUsState { GameState = GameState.Tasks,
            Players = [radioLocal, radioRemote] };
        var radioSettings = new LobbySettings { ImpostorRadioEnabled = true };
        bool Visible(bool active) => RadioVisibilityPolicy.IsVisible(radioState, radioSettings, 2,
            active, (_, _) => false);
        Check("radio badge: visible partner remains marked without audio-mix input", true, Visible(true));
        Check("radio badge: inactive partner is unmarked", false, Visible(false));
        radioLocal.IsImpostor = false;
        Check("radio badge: crewmate cannot see impostor channel", false, Visible(true));
        radioLocal.IsImpostor = true;
        radioRemote.Disconnected = true;
        Check("radio badge: disconnected sender is unmarked", false, Visible(true));
        radioRemote.Disconnected = false;
        radioState.Mod = AmongUsModType.SuperNewRoles;
        radioLocal.IsImpostor = radioRemote.IsImpostor = false;
        radioLocal.SnrRole = new SnrRoleData(7, "Jackal", null, null, null, null);
        radioRemote.SnrRole = new SnrRoleData(9, "Sidekick", null, null, null, null);
        radioSettings = new LobbySettings { JackalRadioEnabled = true };
        Check("radio badge: SNR jackal partners", true, Visible(true));
        radioSettings = radioSettings with { ImpostorRadioOnlyMode = true };
        Check("radio badge: radio-only mode excludes jackal channel", false, Visible(true));
        radioState.Mod = AmongUsModType.NebulaOnTheShip;
        radioLocal.SnrRole = radioRemote.SnrRole = null;
        radioLocal.IsImpostor = true;
        radioSettings = new LobbySettings { JackalRadioEnabled = true, ImpostorRadioEnabled = true };
        Check("radio badge: NoS jackal receiver mask", true,
            RadioVisibilityPolicy.IsVisible(radioState, radioSettings, 2, true,
                (sender, listener) => sender.ClientId == 2 && listener.ClientId == 1));
        Check("radio badge: NoS jackal receiver outside mask", false,
            RadioVisibilityPolicy.IsVisible(radioState, radioSettings, 2, true,
                (_, _) => false));
        var obsState = new AmongUsState
        {
            Mod = AmongUsModType.NebulaOnTheShip,
            GameState = GameState.Tasks,
            OldMeetingHud = true,
            PlayerColors = [new PlayerColorPair { Main = 0x00332211, Shadow = 0x00665544 }],
            Players =
            [
                new Player { Id = 0, ClientId = 1, IsLocal = true, ColorId = 0 },
                new Player { Id = 1, ClientId = 2, Name = "Ghost", IsDead = true, ColorId = 0,
                    PetId = 42, Bugged = true,
                    NosPlayer = new NosPlayerData { ColorR = 1, ColorG = 0.5, ColorB = 0 } }
            ]
        };
        var obs = ObsOverlayWire.Build(obsState,
            new Dictionary<int, ObsPeerState> { [2] = new(true, true, true) }, true, true);
        var obsBuffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(obsBuffer))
            ObsOverlayWire.Write(writer, obsState,
                new Dictionary<int, ObsPeerState> { [2] = new(true, true, true) }, true, true);
        using var streamedObs = JsonDocument.Parse(obsBuffer.WrittenMemory);
        Check("OBS: reusable writer matches element serializer", true,
            streamedObs.RootElement.GetRawText() == obs.GetRawText());
        var duplicateObsState = new AmongUsState
        {
            GameState = GameState.Tasks,
            PlayerColors = [new PlayerColorPair { Main = 0x00332211, Shadow = 0x00665544 }],
            Players =
            [
                new Player { Id = 0, ClientId = 1, IsLocal = true, ColorId = 0, Name = "日本語" },
                new Player { Id = 1, ClientId = 2, ColorId = 0, ShiftedColor = 3,
                    Name = "first", HatId = "hat_A", SkinId = "skin_B", VisorId = "visor_C",
                    PetId = 7, InVent = true, Disconnected = true, Bugged = true, IsDead = false },
                new Player { Id = 2, ClientId = 2, ColorId = -1, Name = "last", IsDead = true },
                new Player { Id = 3, ClientId = -4, ColorId = 5, Name = "negative id" }
            ]
        };
        Check("OBS: vanilla colors, duplicate clients and negative IDs match released JSON", true,
            ObsWriterMatchesReference(duplicateObsState,
                new Dictionary<int, ObsPeerState> { [2] = new(true, true, false) }, true, false));
        Check("OBS: empty player map matches released JSON", true,
            ObsWriterMatchesReference(new AmongUsState { GameState = GameState.Menu },
                new Dictionary<int, ObsPeerState>(), false, false));
        var obsCache = new ObsOverlayPayloadCache();
        TohSyncSchedule.Verify();
        var obsPeers = new Dictionary<int, ObsPeerState> { [2] = new(true, true, true) };
        var firstObs = obsCache.BuildIfChanged("ABC123XYZ", obsState, obsPeers, true, true);
        Check("OBS: repeated payload is not rebuilt", true,
            firstObs?.GetRawText() == obs.GetRawText() &&
            obsCache.BuildIfChanged("ABC123XYZ", obsState, obsPeers, true, true) is null);
        obsPeers[2] = new ObsPeerState(true, false, true);
        var changedObs = obsCache.BuildIfChanged("ABC123XYZ", obsState, obsPeers, true, true);
        Check("OBS: peer activity invalidates cached payload", true,
            changedObs?.GetProperty("otherTalking").GetProperty("2").GetBoolean() == false);
        Check("OBS: secret change sends unchanged state", true,
            obsCache.BuildIfChanged("XYZ123ABC", obsState, obsPeers, true, true) is not null);
        var customAppearance = new[]
        {
            new ObsPlayerAppearance("hat_A", "skin_B", "visor_C", "snr-cosmetic://skin/skin_B"),
            new ObsPlayerAppearance("hat_D", "skin_E", "visor_F", "nos-cosmetic://image/skin",
                "nos-cosmetic://image/mask")
        };
        var customObs = ObsOverlayWire.Build(obsState, obsPeers, true, true, customAppearance, "ABCDEF:NoS");
        var customBuffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(customBuffer))
            ObsOverlayWire.Write(writer, obsState, obsPeers, true, true, customAppearance, "ABCDEF:NoS");
        using var customStream = JsonDocument.Parse(customBuffer.WrittenMemory);
        Check("OBS: 3.2.32 skin sources, body mask and session match streamed JSON", true,
            customStream.RootElement.GetRawText() == customObs.GetRawText() &&
            customObs.GetProperty("assetSession").GetString() == "ABCDEF:NoS" &&
            customObs.GetProperty("overlayState").GetProperty("players")[1]
                .GetProperty("bodyMaskSource").GetString() == "nos-cosmetic://image/mask");
        var refreshCache = new ObsOverlayPayloadCache();
        var refreshAt = DateTimeOffset.UtcNow;
        Check("OBS: unchanged state refreshes for browser reload after five seconds", true,
            refreshCache.BuildIfChanged("ABC123XYZ", obsState, obsPeers, true, true,
                customAppearance, "ABCDEF:NoS", refreshAt) is not null &&
            refreshCache.BuildIfChanged("ABC123XYZ", obsState, obsPeers, true, true,
                customAppearance, "ABCDEF:NoS", refreshAt.AddSeconds(4)) is null &&
            refreshCache.BuildIfChanged("ABC123XYZ", obsState, obsPeers, true, true,
                customAppearance, "ABCDEF:NoS", refreshAt.AddSeconds(5)) is not null);
        obsCache.Reset();
        Check("OBS: reconnection resends unchanged state", true,
            obsCache.BuildIfChanged("XYZ123ABC", obsState, obsPeers, true, true) is not null);
        for (var i = 0; i < 100; i++)
        {
            _ = ObsOverlayWire.Build(obsState, obsPeers, true, true).GetRawText();
            _ = obsCache.BuildIfChanged("XYZ123ABC", obsState, obsPeers, true, true);
        }
        var obsAllocStart = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            _ = ObsOverlayWire.Build(obsState, obsPeers, true, true).GetRawText();
        var oldObsAlloc = GC.GetAllocatedBytesForCurrentThread() - obsAllocStart;
        obsAllocStart = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            _ = obsCache.BuildIfChanged("XYZ123ABC", obsState, obsPeers, true, true);
        var cachedObsAlloc = GC.GetAllocatedBytesForCurrentThread() - obsAllocStart;
        Console.WriteLine($"OBS unchanged payload: {cachedObsAlloc:N0} vs {oldObsAlloc:N0} B / 1,000 updates");
        Check("OBS: unchanged payload allocates less", true, cachedObsAlloc < oldObsAlloc);
        Check("OBS: v3.2.7 state and NoS color", true,
            obs.GetProperty("overlayState").GetProperty("gameState").GetInt32() == (int)GameState.Tasks &&
            obs.GetProperty("mod").GetString() == "NoS" &&
            obs.GetProperty("oldMeetingHud").GetBoolean() &&
            obs.GetProperty("overlayState").GetProperty("players")[1]
                .GetProperty("realColor")[0].GetString() == "#112233" &&
            obs.GetProperty("overlayState").GetProperty("players")[1]
                .GetProperty("nosColor").GetString() == "#ff8000");
        Check("OBS: peer activity, death and radio", true,
            obs.GetProperty("otherTalking").GetProperty("2").GetBoolean() &&
            obs.GetProperty("otherDead").GetProperty("2").GetBoolean() &&
            obs.GetProperty("overlayState").GetProperty("players")[1]
                .GetProperty("connected").GetBoolean() &&
            obs.GetProperty("overlayState").GetProperty("players")[1]
                .GetProperty("petId").GetInt32() == 42 &&
            obs.GetProperty("overlayState").GetProperty("players")[1]
                .GetProperty("bugged").GetBoolean() &&
            obs.GetProperty("overlayState").GetProperty("players")[0]
                .GetProperty("usingRadio").GetBoolean());
        obsState.GameState = GameState.Lobby;
        obsState.Players[1].NosLobbyColor = "#20ff00";
        var lobbyObs = ObsOverlayWire.Build(obsState, new Dictionary<int, ObsPeerState>(), false, false);
        Check("OBS: NoS lobby color overrides snapshot", true,
            lobbyObs.GetProperty("overlayState").GetProperty("players")[1].GetProperty("nosColor").GetString() == "#20ff00");
        obsState.Players[1].NosLobbyColor = null;
        obsState.Players[1].NosPlayer = null;
        var missingObs = ObsOverlayWire.Build(obsState, new Dictionary<int, ObsPeerState>(), false, false);
        Check("OBS: missing NoS color is omitted", true,
            !missingObs.GetProperty("overlayState").GetProperty("players")[1].TryGetProperty("nosColor", out _));
        Check("OBS: missing peer remains disconnected and radio silent", true,
            !missingObs.GetProperty("overlayState").GetProperty("players")[1]
                .GetProperty("connected").GetBoolean() &&
            !missingObs.GetProperty("overlayState").GetProperty("players")[1]
                .GetProperty("usingRadio").GetBoolean() &&
            !missingObs.GetProperty("otherTalking").GetProperty("2").GetBoolean());
        var vanillaObs = ObsOverlayWire.Build(new AmongUsState
        {
            GameState = GameState.Lobby,
            Players = [new Player { ClientId = 1, ColorId = 0 }]
        }, new Dictionary<int, ObsPeerState>(), false, false);
        Check("OBS: vanilla player uses default palette", true,
            vanillaObs.GetProperty("mod").GetString() == "NONE" &&
            !vanillaObs.GetProperty("overlayState").GetProperty("players")[0]
                .TryGetProperty("nosColor", out _) &&
            vanillaObs.GetProperty("overlayState").GetProperty("players")[0]
                .GetProperty("realColor")[0].GetString() == "#C51111");
        var spatialState = new AmongUsState { GameState = GameState.Tasks };
        var spatialMe = new Player();
        var spatialOther = new Player { X = 2d };
        var spatialOn = SpatialVoicePolicy.Calculate(spatialState, spatialMe, spatialOther,
            new SpatialVoiceSettings(MaxDistance: 5d));
        var spatialOff = SpatialVoicePolicy.Calculate(spatialState, spatialMe, spatialOther,
            new SpatialVoiceSettings(MaxDistance: 5d, SpatialAudio: false));
        Check("spatial off: in-range voice is centered without attenuation", true,
            spatialOn.Gain < 1d && spatialOn.Pan > 0d &&
            Math.Abs(spatialOff.Gain - 1d) < 0.0001d && spatialOff.Pan == 0d);
        spatialOther.X = 5d;
        Check("spatial off: boundary remains audible", true,
            SpatialVoicePolicy.Calculate(spatialState, spatialMe, spatialOther,
                new SpatialVoiceSettings(MaxDistance: 5d, SpatialAudio: false)).Audible);
        spatialOther.X = 5.01d;
        Check("spatial off: outside range is still blocked", false,
            SpatialVoicePolicy.Calculate(spatialState, spatialMe, spatialOther,
                new SpatialVoiceSettings(MaxDistance: 5d, SpatialAudio: false)).Audible);
        var lobbyState = new AmongUsState { GameState = GameState.Lobby };
        spatialOther.X = 2d;
        var lobbyNear = SpatialVoicePolicy.Calculate(lobbyState, spatialMe, spatialOther,
            new SpatialVoiceSettings(MaxDistance: 5d));
        Check("lobby: released panner attenuates and positions nearby players", true,
            lobbyNear is { Audible: true, Pan: > 0d, Gain: > 0d and < 1d });
        var lobbyCentered = SpatialVoicePolicy.Calculate(lobbyState, spatialMe, spatialOther,
            new SpatialVoiceSettings(MaxDistance: 5d, SpatialAudio: false));
        Check("lobby: disabling spatial audio centers without attenuation", true,
            lobbyCentered is { Audible: true, Pan: 0d, Gain: 1d });
        spatialOther.X = 6d;
        Check("lobby: out-of-range player stays silent even without spatial audio", false,
            SpatialVoicePolicy.Calculate(lobbyState, spatialMe, spatialOther,
                new SpatialVoiceSettings(MaxDistance: 5d, SpatialAudio: false,
                    HearThroughCameras: true)).Audible);
        Check("lobby: dead-only setting silences living players", false,
            SpatialVoicePolicy.Calculate(lobbyState, spatialMe, new Player(),
                new SpatialVoiceSettings(DeadOnly: true)).Audible);
        var distantGhost = new Player { X = 100d, IsDead = true };
        var deadOnlySettings = new SpatialVoiceSettings(MaxDistance: 5d, DeadOnly: true);
        Check("dead-only: lobby ghosts have room-wide centered audio", true,
            SpatialVoicePolicy.Calculate(lobbyState, new Player { IsDead = true }, distantGhost,
                deadOnlySettings) is { Gain: 1d, Pan: 0d });
        Check("dead-only: task ghosts have room-wide centered audio", true,
            SpatialVoicePolicy.Calculate(spatialState, new Player { IsDead = true }, distantGhost,
                deadOnlySettings) is { Gain: 1d, Pan: 0d });
        Check("dead-only: stale radio flag does not silence ghost conversation", true,
            SpatialVoicePolicy.Calculate(spatialState, new Player { IsDead = true }, distantGhost,
                deadOnlySettings, otherUsingImpostorRadio: true).Audible);
        Check("dead-only: meeting radio flag still stays private", false,
            SpatialVoicePolicy.Calculate(new AmongUsState { GameState = GameState.Discussion },
                new Player { IsDead = true }, distantGhost, deadOnlySettings,
                otherUsingImpostorRadio: true).Audible);
        Check("dead-only: meeting-ghost-only still blocks task ghosts", false,
            SpatialVoicePolicy.Calculate(spatialState, new Player { IsDead = true }, distantGhost,
                deadOnlySettings with { MeetingGhostOnly = true }).Audible);
        Check("dead-only: ordinary task ghosts still obey proximity", false,
            SpatialVoicePolicy.Calculate(spatialState, new Player { IsDead = true }, distantGhost,
                deadOnlySettings with { DeadOnly = false }).Audible);
        var snrReader = SnrLiveRoleReaderSelfTest.Verify();
        Check("SNR live reader: role and modifier names", true, snrReader.Role);
        Check("SNR live reader: Jumbo size", true, snrReader.Jumbo);
        Check("SNR live reader: torn role sample rejected", true, snrReader.TornSampleRejected);
        Check("SNR live reader: Busker effect state", true, snrReader.Busker);
        var tohReader = TohLiveRoleReaderSelfTest.Verify();
        Check("TOH live reader: Opportunist and CanKill", true, tohReader.Role);
        Check("TOH live reader: active IKiller", true, tohReader.Killer);
        Check("TOH live reader: torn role sample rejected", true, tohReader.TornSampleRejected);
        var tohWirePlayer = new Player { Id = 5, ClientId = 3,
            TohRole = new TohRoleData(20, "Jackal", true, true) };
        using (var tohWire = JsonDocument.Parse(TohRoleWire.Serialize("ABCD", tohWirePlayer)))
        {
            Check("TOH wire: absent Opportunist flag stays omitted", true,
                !tohWire.RootElement.GetProperty("role").TryGetProperty("opportunistCanKill", out _));
            Check("TOH wire: role round-trips", true,
                TohRoleWire.TryRead(tohWire.RootElement, out var parsed) && parsed == tohWirePlayer.TohRole);
        }
        tohWirePlayer.TohRole = null;
        using (var tohWire = JsonDocument.Parse(TohRoleWire.Serialize("ABCD", tohWirePlayer)))
            Check("TOH wire: unavailable role is explicit null", true,
                tohWire.RootElement.GetProperty("role").ValueKind == JsonValueKind.Null);
        foreach (var gameState in new[] { GameState.Tasks, GameState.Discussion })
        {
            var state = new AmongUsState { GameState = gameState };
            var settings = new SpatialVoiceSettings(ImpostorRadioEnabled: true);
            var sender = new Player { IsImpostor = true, X = 20 };

            Check($"{gameState}: impostor receives radio", true,
                SpatialVoicePolicy.Calculate(state, new Player { IsImpostor = true }, sender, settings, true).Audible);
            var radioMix = SpatialVoicePolicy.Calculate(state, new Player { IsImpostor = true }, sender, settings, true);
            Check($"{gameState}: radio high-pass", true, radioMix.RadioHighPass);
            Check($"{gameState}: radio echo", true, radioMix.RadioEcho);
            Check($"{gameState}: crewmate cannot receive radio", false,
                SpatialVoicePolicy.Calculate(state, new Player(), sender, settings, true).Audible);
            Check($"{gameState}: ghost receives radio", true,
                SpatialVoicePolicy.Calculate(state, new Player { IsDead = true }, sender, settings, true).Audible);
            Check($"{gameState}: radio stops when disabled", false,
                SpatialVoicePolicy.Calculate(state, new Player(), sender,
                    settings with { ImpostorRadioEnabled = false }, true).Audible);
            Check($"{gameState}: living cannot hear dead radio sender", false,
                SpatialVoicePolicy.Calculate(state, new Player { IsImpostor = true },
                    sender.WithDead(), settings, true).Audible);
        }

        var discussion = new AmongUsState { GameState = GameState.Discussion };
        Check("meeting: normal living conversation remains audible", true,
            SpatialVoicePolicy.Calculate(discussion, new Player(), new Player(), new SpatialVoiceSettings()).Audible);
        Check("meeting: normal ghost voice remains private", false,
            SpatialVoicePolicy.Calculate(discussion, new Player(), new Player { IsDead = true },
                new SpatialVoiceSettings()).Audible);

        var nosTasks = new AmongUsState
        {
            Mod = AmongUsModType.NebulaOnTheShip,
            GameState = GameState.Tasks,
            NosLocalMicPosition = new VoicePosition(20d, 0d)
        };
        Check("NoS role audio: head positions and Berserker echo", true, NosRoleAudioSelfTest.Verify());
        var nosSpeaker = new Player
        {
            X = 50d,
            NosPlayer = new NosPlayerData { SpeakerPositionX = 21d, SpeakerPositionY = 0d }
        };
        var nosPolicy = new SpatialVoiceSettings(NosVoicePositions: true);
        Check("NoS: published microphone and speaker positions determine proximity", true,
            SpatialVoicePolicy.Calculate(nosTasks, new Player(), nosSpeaker, nosPolicy).Audible);
        Check("NoS: saved OFF option cannot disable published coordinates", true,
            SpatialVoicePolicy.Calculate(nosTasks, new Player(), nosSpeaker,
                nosPolicy with { NosVoicePositions = false }).Audible);
        Check("NoS: published position places speaker out of range", false,
            SpatialVoicePolicy.Calculate(nosTasks, new Player(),
                new Player { X = 1d, NosPlayer = new NosPlayerData { SpeakerPositionX = 30d } },
                nosPolicy).Audible);
        Check("NoS: non-NoS game ignores published positions", false,
            SpatialVoicePolicy.Calculate(new AmongUsState { GameState = GameState.Tasks },
                new Player(), nosSpeaker, nosPolicy).Audible);
        var gluttonyState = new AmongUsState { Mod = AmongUsModType.NebulaOnTheShip,
            GameState = GameState.Tasks, NosAddonIds = ["UchuAddon"] };
        var swallowedSpeaker = new Player { X = 1d, NosPlayer = new NosPlayerData
            { SpeakerPositionX = 1000d, SpeakerPositionY = 1000d, AddonData = 100 } };
        var gluttonySettings = new SpatialVoiceSettings();
        var nearbySwallowed = new Player { X = 1d,
            NosPlayer = new NosPlayerData { SpeakerPositionX = 1d, AddonData = 100 } };
        foreach (var usePositions in new[] { false, true })
        {
            var muteSettings = gluttonySettings with { NosVoicePositions = usePositions };
            Check("Uchu Gluttony: mute preserves swallower hearing its own victim", true,
                SpatialVoicePolicy.Calculate(gluttonyState, new Player(), nearbySwallowed, muteSettings).Audible);
            Check("Uchu Gluttony: mute hides victim from nearby bystander", false,
                SpatialVoicePolicy.Calculate(gluttonyState, new Player(), swallowedSpeaker, muteSettings).Audible);
            var swallowRadioSettings = muteSettings with { ImpostorRadioEnabled = true };
            Check("Uchu Gluttony: swallower retains authorized radio", true,
                SpatialVoicePolicy.Calculate(gluttonyState, new Player(), nearbySwallowed, swallowRadioSettings,
                    otherUsingImpostorRadio: true, nosJackalRadioHearable: true).Audible);
            Check("Uchu Gluttony: radio must not leak hidden victim to bystander", false,
                SpatialVoicePolicy.Calculate(gluttonyState, new Player(), swallowedSpeaker, swallowRadioSettings,
                    otherUsingImpostorRadio: true, nosJackalRadioHearable: true).Audible);
        }
        Check("Uchu Gluttony: explicit data keeps an allowed NoS endpoint audible", true,
            SpatialVoicePolicy.Calculate(gluttonyState, new Player(), nearbySwallowed, gluttonySettings).Audible);
        var nearbyQuiet = SpatialVoicePolicy.Calculate(gluttonyState, new Player(), nearbySwallowed,
            gluttonySettings with { NosGluttonySwallowVoice = "quiet" });
        var nearbyNormal = SpatialVoicePolicy.Calculate(gluttonyState, new Player(), nearbySwallowed,
            gluttonySettings with { NosGluttonySwallowVoice = "normal" });
        Check("Uchu Gluttony: explicit data applies quiet and low-pass", true,
            nearbyQuiet.Audible && nearbyQuiet.GluttonyLowpass && Math.Abs(nearbyQuiet.Gain - nearbyNormal.Gain * 0.1d) < 0.000001d);
        Check("Uchu Gluttony: explicit data allows normal mode", true,
            SpatialVoicePolicy.Calculate(gluttonyState, new Player(), nearbySwallowed,
                gluttonySettings with { NosGluttonySwallowVoice = "normal" }).Audible);
        foreach (int? addonData in new int?[] { null, 0, 1, 36, 64, 99, 101, 128, 164, -100 })
        {
            var unmarked = new Player { NosPlayer = new NosPlayerData
                { SpeakerPositionX = 1000d, SpeakerPositionY = 1000d, AddonData = addonData } };
            Check($"NoS: coordinates never identify swallowing ({addonData})", false,
                SpatialVoicePolicy.IsGluttonySwallowed(gluttonyState, unmarked));
            Check($"NoS: hidden-position role keeps radio ({addonData})", true,
                SpatialVoicePolicy.Calculate(gluttonyState, new Player(), unmarked,
                    gluttonySettings with { ImpostorRadioEnabled = true },
                    otherUsingImpostorRadio: true, nosJackalRadioHearable: true).Audible);
        }
        foreach (var addonData in new[] { 0, 100, 0 })
        {
            nearbySwallowed.NosPlayer!.AddonData = addonData;
            Check($"Uchu Gluttony: immediate lifecycle value {addonData}", addonData == 100,
                SpatialVoicePolicy.IsGluttonySwallowed(gluttonyState, nearbySwallowed));
        }
        nearbySwallowed.NosPlayer!.AddonData = 100;
        Check("Uchu Gluttony: value ignored without UchuAddon", false,
            SpatialVoicePolicy.IsGluttonySwallowed(new AmongUsState
                { Mod = AmongUsModType.NebulaOnTheShip, GameState = GameState.Tasks }, nearbySwallowed));
        Check("Uchu Gluttony: value ignored outside NoS", false,
            SpatialVoicePolicy.IsGluttonySwallowed(new AmongUsState
                { GameState = GameState.Tasks, NosAddonIds = ["UchuAddon"] }, nearbySwallowed));
        Check("Uchu Gluttony: default mutes swallowed voice", false,
            SpatialVoicePolicy.Calculate(gluttonyState, new Player(), swallowedSpeaker, gluttonySettings).Audible);
        var normalSwallowedMix = SpatialVoicePolicy.Calculate(gluttonyState, new Player(),
            swallowedSpeaker, gluttonySettings with { NosGluttonySwallowVoice = "normal" });
        var quietSwallowedMix = SpatialVoicePolicy.Calculate(gluttonyState, new Player(),
            swallowedSpeaker, gluttonySettings with { NosGluttonySwallowVoice = "quiet" });
        Check("Uchu Gluttony: legacy quiet/normal cannot bypass published hidden position", true,
            !normalSwallowedMix.Audible && !quietSwallowedMix.Audible);
        Check("Uchu Gluttony: published position remains authoritative", false,
            SpatialVoicePolicy.Calculate(gluttonyState, new Player(), swallowedSpeaker,
                gluttonySettings with { NosVoicePositions = true, NosGluttonySwallowVoice = "normal" }).Audible);
        Check("Uchu Gluttony: other speaker unaffected", true,
            SpatialVoicePolicy.Calculate(gluttonyState, new Player(), new Player { X = 1d }, gluttonySettings).Audible);
        Check("NoS: hidden position applies with no matching addon", false,
            SpatialVoicePolicy.Calculate(new AmongUsState { Mod = AmongUsModType.NebulaOnTheShip,
                GameState = GameState.Tasks }, new Player(),
                swallowedSpeaker, gluttonySettings).Audible);
        Check("Uchu Gluttony: meeting does not mute", true,
            SpatialVoicePolicy.Calculate(new AmongUsState { Mod = AmongUsModType.NebulaOnTheShip,
                GameState = GameState.Discussion, NosAddonIds = ["UchuAddon"] },
                new Player(), swallowedSpeaker, gluttonySettings).Audible);
        Check("NoS: dead speaker still follows published position", false,
            SpatialVoicePolicy.Calculate(gluttonyState, new Player { IsDead = true },
                new Player { X = 1d, IsDead = true, NosPlayer = swallowedSpeaker.NosPlayer },
                gluttonySettings).Audible);
        Check("Uchu Gluttony: mute also wins over radio", false,
            SpatialVoicePolicy.Calculate(gluttonyState, new Player { IsImpostor = true },
                swallowedSpeaker, gluttonySettings with { ImpostorRadioEnabled = true },
                otherUsingImpostorRadio: true).Audible);
        Check("Uchu Gluttony DSP: 450 Hz low-pass attenuates 4 kHz", true,
            MeasureGluttonyFilteredRms(4000d) < MeasureGluttonyFilteredRms(400d) * 0.15d);
        var nosEffectsTasks = new AmongUsState { Mod = AmongUsModType.NebulaOnTheShip, GameState = GameState.Tasks };
        var jammedSpeaker = new Player { NosPlayer = new NosPlayerData { IsJammed = true } };
        var jammedListener = new Player { NosPlayer = new NosPlayerData { IsJammed = true } };
        Check("NoS: jammed speaker is silent in meeting", false,
            SpatialVoicePolicy.Calculate(new AmongUsState
                { Mod = AmongUsModType.NebulaOnTheShip, GameState = GameState.Discussion },
                new Player(), jammedSpeaker, nosPolicy).Audible);
        Check("NoS: jammed listener hears nothing in lobby", false,
            SpatialVoicePolicy.Calculate(new AmongUsState
                { Mod = AmongUsModType.NebulaOnTheShip, GameState = GameState.Lobby },
                jammedListener, new Player(), nosPolicy).Audible);
        Check("NoS: disabled fixer block restores speech", true,
            SpatialVoicePolicy.Calculate(nosEffectsTasks, new Player(), jammedSpeaker,
                nosPolicy with { NosVoicePositions = false, NosFixerJammingVoiceBlock = false }).Audible);
        var lowpassPolicy = nosPolicy with { NosVoicePositions = false,
            NosFixerJammingVoiceBlock = false, NosFixerJammingLowpass = true };
        Check("NoS: jammed speaker gets 1200 Hz low-pass", true,
            SpatialVoicePolicy.Calculate(nosEffectsTasks, new Player(), jammedSpeaker, lowpassPolicy).FixerLowpass);
        Check("NoS: jammed listener gets 1200 Hz low-pass", true,
            SpatialVoicePolicy.Calculate(nosEffectsTasks, jammedListener, new Player(), lowpassPolicy).FixerLowpass);
        Check("NoS: blocker takes priority over low-pass", false,
            SpatialVoicePolicy.Calculate(nosEffectsTasks, new Player(), jammedSpeaker,
                lowpassPolicy with { NosFixerJammingVoiceBlock = true }).Audible);
        Check("NoS DSP: Fixer low-pass attenuates 4 kHz more than 400 Hz", true,
            MeasureFixerFilteredRms(4000d) < MeasureFixerFilteredRms(400d) * 0.3d);
        Check("NoS: non-NoS game ignores fixer flags", true,
            SpatialVoicePolicy.Calculate(new AmongUsState { GameState = GameState.Tasks },
                new Player(), jammedSpeaker, nosPolicy).Audible);
        var nosNeutralKiller = new Player { NosPlayer = new NosPlayerData
            { IsNeutral = true, IsKiller = true, IsImpostor = false } };
        Check("NoS haunting: neutral killer hears ghosts when enabled", true,
            SpatialVoicePolicy.Calculate(nosEffectsTasks, nosNeutralKiller,
                new Player { IsDead = true },
                new SpatialVoiceSettings(NosNeutralKillerHaunting: true)).Audible);
        Check("NoS haunting: neutral non-killer cannot hear ghosts", false,
            SpatialVoicePolicy.Calculate(nosEffectsTasks, new Player { NosPlayer = new NosPlayerData
                { IsNeutral = true, IsKiller = false } }, new Player { IsDead = true },
                new SpatialVoiceSettings(NosNeutralKillerHaunting: true)).Audible);
        var noSRadioOnlyHaunting = new SpatialVoiceSettings(
            NosNeutralKillerHaunting: true, ImpostorRadioOnlyMode: true,
            MeetingGhostOnly: true);
        Check("NoS radio-only: neutral killer still hears ghost", true,
            SpatialVoicePolicy.Calculate(nosEffectsTasks, nosNeutralKiller,
                new Player { IsDead = true }, noSRadioOnlyHaunting).Audible);
        Check("NoS radio-only: neutral killer does not hear living proximity", false,
            SpatialVoicePolicy.Calculate(nosEffectsTasks, nosNeutralKiller,
                new Player(), noSRadioOnlyHaunting).Audible);
        var nosRadioPolicy = new SpatialVoiceSettings(JackalRadioEnabled: true);
        var distantNosSender = new Player { X = 20d };
        Check("NoS radio: masked recipient hears distant sender", true,
            SpatialVoicePolicy.Calculate(nosTasks, new Player(), distantNosSender,
                nosRadioPolicy, true, true).Audible);
        Check("NoS radio: unmasked recipient cannot hear sender", false,
            SpatialVoicePolicy.Calculate(nosTasks, new Player(), distantNosSender,
                nosRadioPolicy, true, false).Audible);
        Check("NoS radio: meeting recipient hears sender", true,
            SpatialVoicePolicy.Calculate(new AmongUsState
                { Mod = AmongUsModType.NebulaOnTheShip, GameState = GameState.Discussion },
                new Player(), distantNosSender, nosRadioPolicy, true, true).Audible);
        Check("NoS radio: ghost in mask hears sender", true,
            SpatialVoicePolicy.Calculate(nosTasks, new Player { IsDead = true }, distantNosSender,
                nosRadioPolicy, true, true).Audible);
        Check("NoS radio: prevalidated sender mask is authoritative", true,
            SpatialVoicePolicy.Calculate(nosTasks, new Player(), distantNosSender,
                nosRadioPolicy with { JackalRadioEnabled = false }, true, true).Audible);
        Check("NoS radio: policy uses prevalidated channel eligibility", true,
            SpatialVoicePolicy.Calculate(nosTasks, new Player(), distantNosSender,
                nosRadioPolicy with { ImpostorRadioOnlyMode = true }, true, true).Audible);
        Check("NoS radio: non-NoS game ignores recipient mask", false,
            SpatialVoicePolicy.Calculate(new AmongUsState { GameState = GameState.Tasks },
                new Player(), distantNosSender, nosRadioPolicy, true, true).Audible);
        var snrTasks = new AmongUsState { Mod = AmongUsModType.SuperNewRoles,
            GameState = GameState.Tasks };
        var snrJackal = new Player { SnrRole = new SnrRoleData(7, "Jackal", null, null,
            null, null) };
        var snrSidekick = new Player { X = 20d,
            SnrRole = new SnrRoleData(9, "Sidekick", null, null, null, null) };
        Check("SNR radio: Jackal hears distant Sidekick", true,
            SpatialVoicePolicy.Calculate(snrTasks, snrJackal, snrSidekick,
                new SpatialVoiceSettings(JackalRadioEnabled: true), true).Audible);
        Check("SNR radio: crewmate cannot hear Sidekick", false,
            SpatialVoicePolicy.Calculate(snrTasks, new Player(), snrSidekick,
                new SpatialVoiceSettings(JackalRadioEnabled: true), true).Audible);
        // 3.2.12: radio voices reach only the same team's living players and ghosts.
        Check("3.2.12 SNR radio: ghost hears Jackal channel", true,
            SpatialVoicePolicy.Calculate(snrTasks, new Player { IsDead = true,
                SnrRole = snrJackal.SnrRole }, snrSidekick,
                new SpatialVoiceSettings(JackalRadioEnabled: true), true).Audible);
        Check("3.2.12 SNR radio: crew ghost hears Jackal channel", true,
            SpatialVoicePolicy.Calculate(snrTasks, new Player { IsDead = true }, snrSidekick,
                new SpatialVoiceSettings(JackalRadioEnabled: true), true).Audible);
        Check("3.2.12 SNR radio: ghost does not hear disabled Jackal channel", false,
            SpatialVoicePolicy.Calculate(snrTasks, new Player { IsDead = true }, snrSidekick,
                new SpatialVoiceSettings(), true).Audible);
        Check("3.2.12 SNR radio: radio-only mode keeps Jackal channel from ghosts", false,
            SpatialVoicePolicy.Calculate(snrTasks, new Player { IsDead = true }, snrSidekick,
                new SpatialVoiceSettings(JackalRadioEnabled: true, ImpostorRadioOnlyMode: true), true).Audible);
        Check("3.2.12 SNR radio: nearby crewmate does not hear Sidekick on radio", false,
            SpatialVoicePolicy.Calculate(snrTasks, new Player { X = 20d }, snrSidekick,
                new SpatialVoiceSettings(JackalRadioEnabled: true), true).Audible);
        Check("3.2.12 SNR radio: nearby crewmate still hears Sidekick off radio", true,
            SpatialVoicePolicy.Calculate(snrTasks, new Player { X = 20d }, snrSidekick,
                new SpatialVoiceSettings(JackalRadioEnabled: true)).Audible);
        Check("3.2.16 NoS radio: ghost outside mask cannot hear sender", false,
            SpatialVoicePolicy.Calculate(nosTasks, new Player { IsDead = true }, distantNosSender,
                nosRadioPolicy, true, false).Audible);
        Check("3.2.12 radio: nearby crewmate does not hear impostor on radio", false,
            SpatialVoicePolicy.Calculate(new AmongUsState { GameState = GameState.Tasks }, new Player(),
                new Player { IsImpostor = true }, new SpatialVoiceSettings(ImpostorRadioEnabled: true), true).Audible);
        Check("SNR vent: Jackal hears Sidekick inside vent when enabled", true,
            SpatialVoicePolicy.Calculate(snrTasks, new Player { InVent = true,
                SnrRole = snrJackal.SnrRole }, new Player { InVent = true,
                SnrRole = snrSidekick.SnrRole },
                new SpatialVoiceSettings(SidekickTalkInVents: true)).Audible);
        Check("SNR vent: Jackal cannot hear Sidekick inside vent when disabled", false,
            SpatialVoicePolicy.Calculate(snrTasks, new Player { InVent = true,
                SnrRole = snrJackal.SnrRole }, new Player { InVent = true,
                SnrRole = snrSidekick.SnrRole }, new SpatialVoiceSettings()).Audible);
        Check("SNR haunting: Jackal hears ghost when enabled", true,
            SpatialVoicePolicy.Calculate(snrTasks, snrJackal, new Player { IsDead = true },
                new SpatialVoiceSettings(JackalHaunting: true)).Audible);
        var tohTasks = new AmongUsState { Mod = AmongUsModType.TownOfHostForE,
            GameState = GameState.Tasks };
        var tohKiller = new Player { TohRole = new TohRoleData(19, "Opportunist", true,
            true, true, "Neutral") };
        Check("TOH haunting: active IKiller hears ghost when enabled", true,
            SpatialVoicePolicy.Calculate(tohTasks, tohKiller, new Player { IsDead = true },
                new SpatialVoiceSettings(TohNeutralKillerHaunting: true)).Audible);
        Check("TOH haunting: role name alone does not grant hearing", false,
            SpatialVoicePolicy.Calculate(tohTasks, new Player { TohRole = tohKiller.TohRole with
                { IsKiller = null } }, new Player { IsDead = true },
                new SpatialVoiceSettings(TohNeutralKillerHaunting: true)).Audible);
        var tohRoles = new Dictionary<string, bool> { ["Opportunist"] = false, ["Jackal"] = true };
        Check("TOH ghost roles: explicit OFF overrides legacy ON", false,
            SpatialVoicePolicy.Calculate(tohTasks, tohKiller, new Player { IsDead = true },
                new SpatialVoiceSettings(TohNeutralKillerHaunting: true, TohGhostRoles: tohRoles)).Audible);
        Check("TOH ghost roles: independent Neutral role ON", true,
            SpatialVoicePolicy.Calculate(tohTasks,
                new Player { TohRole = new TohRoleData(20, "Jackal", true, true,
                    CustomRoleType: "Neutral") }, new Player { IsDead = true },
                new SpatialVoiceSettings(TohGhostRoles: tohRoles)).Audible);
        Check("TOH ghost roles: non-killer cannot listen", false,
            SpatialVoicePolicy.Calculate(tohTasks,
                new Player { TohRole = new TohRoleData(20, "Jackal", true, false,
                    CustomRoleType: "Neutral") }, new Player { IsDead = true },
                new SpatialVoiceSettings(TohGhostRoles: tohRoles)).Audible);
        Check("TOH team: neutral with vanilla impostor flag is not an impostor", false,
            TohRoleCatalog.IsImpostor(new Player { IsImpostor = true,
                TohRole = new TohRoleData(20, "Jackal", true, true, CustomRoleType: "Neutral") }));
        Check("TOH team: matching vanilla flag and DLL faction are both required", true,
            TohRoleCatalog.IsImpostor(new Player { IsImpostor = true,
                TohRole = new TohRoleData(42, "Impostor", false, true, CustomRoleType: "Impostor") }));
        Check("TOH radio: neutral impostor-like role cannot receive", false,
            SpatialVoicePolicy.Calculate(tohTasks,
                new Player { IsImpostor = true, TohRole = new TohRoleData(20, "Jackal", true, true,
                    CustomRoleType: "Neutral") },
                new Player { IsImpostor = true, TohRole = new TohRoleData(42, "Impostor", false, true,
                    CustomRoleType: "Impostor") },
                new SpatialVoiceSettings(ImpostorRadioEnabled: true), true).Audible);
        var tohRadioState = new AmongUsState { Mod = AmongUsModType.TownOfHostForE,
            GameState = GameState.Tasks, Players =
            [
                new Player { Id = 1, ClientId = 1, IsLocal = true, IsImpostor = true,
                    TohRole = new TohRoleData(42, "Impostor", false, true, CustomRoleType: "Impostor") },
                new Player { Id = 2, ClientId = 2, IsImpostor = true,
                    TohRole = new TohRoleData(20, "Jackal", true, true, CustomRoleType: "Neutral") }
            ] };
        Check("TOH radio indicator: neutral impostor-like peer stays hidden", false,
            RadioVisibilityPolicy.IsVisible(tohRadioState,
                new LobbySettings { ImpostorRadioEnabled = true }, 2, true, (_, _) => false));
        var nosJackalChannels = new List<NosRadioData>
        {
            new(0, -1, "impostor"),
            new(1, unchecked((int)0x80000005), "jackal")
        };
        Check("NoS radio mask: kind 1 channel is present", true,
            NosRadioRules.HasJackalChannel(nosJackalChannels));
        Check("NoS radio mask: player 0 included", true,
            NosRadioRules.CanHearJackalChannel(nosJackalChannels, 0));
        Check("NoS radio mask: player 1 excluded", false,
            NosRadioRules.CanHearJackalChannel(nosJackalChannels, 1));
        Check("NoS radio mask: signed high bit includes player 31", true,
            NosRadioRules.CanHearJackalChannel(nosJackalChannels, 31));
        Check("NoS radio mask: player 32 invalid", false,
            NosRadioRules.CanHearJackalChannel(nosJackalChannels, 32));
        Check("NoS radio mask: impostor channel cannot impersonate Jackal", false,
            NosRadioRules.CanHearJackalChannel([new NosRadioData(0, -1, "impostor")], 1));
        var bothNosChannels = new List<NosRadioData>
        {
            new(0, 1 << 2, "impostor"), new(1, 1 << 3, "jackal")
        };
        var bothNosSettings = new LobbySettings
            { ImpostorRadioEnabled = true, JackalRadioEnabled = true };
        Check("NoS radio: enabled channel does not require sender's own bit", true,
            NosRadioRules.HasEnabledChannel(bothNosChannels, bothNosSettings));
        Check("NoS radio: impostor channel reaches only its mask", true,
            NosRadioRules.CanHearChannel(bothNosChannels, 2, 0));
        Check("NoS radio: impostor channel cannot leak to jackal receiver", false,
            NosRadioRules.CanHearChannel(bothNosChannels, 3, 0));
        Check("NoS radio: jackal channel cannot leak to impostor receiver", false,
            NosRadioRules.CanHearChannel(bothNosChannels, 2, 1));
        Check("NoS radio: legacy dual-channel sender fails closed", true,
            NosRadioRules.ResolveKind(bothNosChannels, null) is null);
        Check("NoS radio: legacy single-channel sender resolves", true,
            NosRadioRules.ResolveKind([new NosRadioData(1, 0, "jackal")], null) == 1);
        Check("NoS radio: radio-only mode disables jackal", false,
            NosRadioRules.IsEnabled(1, bothNosSettings with { ImpostorRadioOnlyMode = true }));
        var radioOnlySettings = new LobbySettings { ImpostorRadioOnlyMode = true };
        var radioSender = new Player { Id = 0, IsImpostor = true };
        var radioListener = new Player { Id = 1, IsDead = true };
        Check("NoS radio-only audio reaches a ghost outside the channel mask", true,
            NosRadioRules.CanHearAudio(bothNosChannels, radioSender, radioListener, 0, radioOnlySettings));
        Check("NoS radio-only mode preserves the original indicator mask", false,
            NosRadioRules.CanHearChannel(bothNosChannels, radioListener.Id, 0));
        Check("NoS ghosts need an actual published impostor channel", false,
            NosRadioRules.CanHearAudio([], radioSender, radioListener, 0, radioOnlySettings));
        Check("NoS proximity-mode radio preserves its channel mask", false,
            NosRadioRules.CanHearAudio(bothNosChannels, radioSender, radioListener, 0, bothNosSettings));
        radioListener.IsDead = false;
        Check("NoS radio-only audio mutes the same listener while alive", false,
            NosRadioRules.CanHearAudio(bothNosChannels, radioSender, radioListener, 0, radioOnlySettings));
        for (var id = 0; id < 32; id++)
        {
            var singleBit = new List<NosRadioData> { new(0, unchecked((int)(1u << id)), "impostor") };
            Check($"NoS radio: mask accepts listener {id}", true,
                NosRadioRules.CanHearChannel(singleBit, id, 0));
            Check($"NoS radio: mask rejects adjacent listener {id}", false,
                NosRadioRules.CanHearChannel(singleBit, (id + 1) % 32, 0));
        }
        var heldNosRadio = new HeldNosRadio();
        heldNosRadio.Set(0, true);
        heldNosRadio.Set(1, true);
        Check("NoS radio: last pressed channel wins", true, heldNosRadio.Kind == 1);
        heldNosRadio.Set(0, true);
        Check("NoS radio: repeated keydown does not reorder", true, heldNosRadio.Kind == 1);
        heldNosRadio.Set(1, false);
        Check("NoS radio: releasing priority key restores held channel", true, heldNosRadio.Kind == 0);
        heldNosRadio.Clear();
        Check("NoS radio: death or lobby cleanup clears held keys", true, heldNosRadio.Kind is null);
        using (var activeStatus = JsonDocument.Parse(NosRadioStatusWire.Build(true, 42, 1)))
            Check("NoS radio: active wire status selects Jackal channel", true,
                activeStatus.RootElement.GetProperty("nosRadioKind").GetInt32() == 1);
        using (var releasedStatus = JsonDocument.Parse(NosRadioStatusWire.Build(false, 43, null)))
            Check("NoS radio: release omits kind for official 3.2.16", false,
                releasedStatus.RootElement.TryGetProperty("nosRadioKind", out _));

        var nosPrivateState = new AmongUsState { Mod = AmongUsModType.NebulaOnTheShip,
            GameState = GameState.Tasks };
        var nosPrivateMe = new Player { Id = 3, IsImpostor = true, X = 0 };
        var nosPrivateOther = new Player { Id = 2, IsImpostor = true, X = 0 };
        var nosPrivateSettings = new SpatialVoiceSettings(ImpostorRadioEnabled: true);
        Check("NoS radio: missing mask mutes nearby impostor", false,
            SpatialVoicePolicy.Calculate(nosPrivateState, nosPrivateMe, nosPrivateOther,
                nosPrivateSettings, otherUsingImpostorRadio: true).Audible);
        Check("NoS radio: matching mask reaches listener", true,
            SpatialVoicePolicy.Calculate(nosPrivateState, nosPrivateMe, nosPrivateOther,
                nosPrivateSettings, otherUsingImpostorRadio: true, nosJackalRadioHearable: true).Audible);

        var sizedSpeaker = new Player
        {
            NosPlayer = new NosPlayerData { BodyRateX = 0.8d, BodyRateY = 0.5d }
        };
        var sizeEffect = NosSizeVoiceEffectPolicy.Select(nosTasks, sizedSpeaker,
            new LobbySettings(), audible: true);
        Check("NoS size: small body selects source-filter pitch and formant", true,
            sizeEffect is { Mode: NosSizeEffectMode.SourceFilter } &&
            Math.Abs(sizeEffect.Pitch - (1d + Math.Log(2d) / Math.Log(10d))) < 0.0001d &&
            Math.Abs(sizeEffect.Formant - 1.25d) < 0.0001d);
        sizedSpeaker.NosPlayer!.BodyRateX = 1d;
        Check("NoS size: narrow body selects source-filter squash", true,
            NosSizeVoiceEffectPolicy.Select(nosTasks, sizedSpeaker, new LobbySettings(), true) is
                { Mode: NosSizeEffectMode.SourceFilter, Squash: > 0d });
        sizedSpeaker.NosPlayer.BodyRateY = 2d;
        Check("NoS size: large body selects source-filter pitch down", true,
            NosSizeVoiceEffectPolicy.Select(nosTasks, sizedSpeaker, new LobbySettings(), true) is
                { Mode: NosSizeEffectMode.SourceFilter, Pitch: < 1d });
        sizedSpeaker.NosPlayer.BodyRateX = 0.7d;
        sizedSpeaker.NosPlayer.BodyRateY = 1d;
        Check("NoS size: neutral height warps formant", true,
            NosSizeVoiceEffectPolicy.Select(nosTasks, sizedSpeaker, new LobbySettings(), true) is
                { Mode: NosSizeEffectMode.SourceFilter, Formant: > 1d });
        Check("NoS size: lobby switch disables effect", true,
            NosSizeVoiceEffectPolicy.Select(nosTasks, sizedSpeaker,
                new LobbySettings { NosSizeVoiceEffect = false }, true) is null);
        Check("NoS size: meeting disables effect", true,
            NosSizeVoiceEffectPolicy.Select(new AmongUsState
                { Mod = AmongUsModType.NebulaOnTheShip, GameState = GameState.Discussion },
                sizedSpeaker, new LobbySettings(), true) is null);
        Check("NoS size: dead sender disables effect", true,
            NosSizeVoiceEffectPolicy.Select(nosTasks,
                new Player { IsDead = true, NosPlayer = sizedSpeaker.NosPlayer }, new LobbySettings(), true) is null);
        Check("NoS size: muted sender disables effect", true,
            NosSizeVoiceEffectPolicy.Select(nosTasks, sizedSpeaker, new LobbySettings(), false) is null);
        var sizeBuffer = new NosSizeVoiceSampleProvider(new TestSineSource(440d));
        var sizeFrames = new float[960];
        Check("NoS DSP: idle peer keeps no pitch-delay buffer", true,
            sizeBuffer.DelayCapacitySamples == 0);
        sizeBuffer.Read(sizeFrames, 0, sizeFrames.Length);
        var dryReference = new float[sizeFrames.Length];
        new TestSineSource(440d).Read(dryReference, 0, dryReference.Length);
        Check("NoS DSP: dry playback keeps no pitch-delay buffer", true,
            sizeBuffer.DelayCapacitySamples == 0 && sizeFrames.SequenceEqual(dryReference));
        sizeBuffer.SetEffect(new NosSizeVoiceEffect(NosSizeEffectMode.SourceFilter, 0d, 1d, Pitch: 1.5d));
        sizeBuffer.Read(sizeFrames, 0, sizeFrames.Length);
        Check("NoS DSP: source-filter uses no pitch-delay buffer", true,
            sizeBuffer.DelayCapacitySamples == 0);
        sizeBuffer.SetEffect(new NosSizeVoiceEffect(NosSizeEffectMode.PitchUp, 0.3d, 1d));
        sizeBuffer.Read(sizeFrames, 0, sizeFrames.Length);
        Check("NoS DSP: pitch effect prepares delay buffer", true,
            sizeBuffer.DelayCapacitySamples == 8192);
        sizeBuffer.SetEffect(null);
        sizeBuffer.Read(sizeFrames, 0, sizeFrames.Length);
        Check("NoS DSP: disabled pitch effect releases delay buffer", true,
            sizeBuffer.DelayCapacitySamples == 0);
        sizeBuffer.SetEffect(new NosSizeVoiceEffect(NosSizeEffectMode.Jumbo, 0.4d, 1d));
        sizeBuffer.Read(sizeFrames, 0, sizeFrames.Length);
        Check("NoS DSP: pitch delay can be recreated", true,
            sizeBuffer.DelayCapacitySamples == 8192 && sizeFrames.All(float.IsFinite));
        var pitchUpAudio = CreateSizeEffectAudio(new NosSizeVoiceEffect(NosSizeEffectMode.PitchUp, 0.3d, 1d));
        var pitchDownAudio = CreateSizeEffectAudio(new NosSizeVoiceEffect(NosSizeEffectMode.Jumbo, 0.4d, 1d));
        Check("NoS DSP: direct pitch raises 440 Hz tone", true,
            ToneAmplitude(pitchUpAudio, 572d) > ToneAmplitude(pitchUpAudio, 440d) * 1.5d);
        Check("NoS DSP: jumbo lowers 440 Hz tone", true,
            ToneAmplitude(pitchDownAudio, 334.4d) > ToneAmplitude(pitchDownAudio, 440d) * 1.5d);
        var squashAudio = CreateSizeEffectAudio(new NosSizeVoiceEffect(NosSizeEffectMode.Squash,
            0.5d, 1d, 0.5d));
        Check("NoS DSP: squash attenuates voice", true,
            Rms(squashAudio) < 0.15d);
        var sourceFilterAudio = CreateSizeEffectAudio(new NosSizeVoiceEffect(
            NosSizeEffectMode.SourceFilter, 0d, 1d, Pitch: 1.5d));
        Check("NoS DSP: source-filter raises 440 Hz fundamental", true,
            ToneAmplitude(sourceFilterAudio, 660d) > ToneAmplitude(sourceFilterAudio, 440d) * 1.5d);
        Check("NoS DSP: source-filter output remains finite", true,
            sourceFilterAudio.All(float.IsFinite) && Rms(sourceFilterAudio) > 0.001d);
        var berserkerAudio = CreateSizeEffectAudio(new NosSizeVoiceEffect(
            NosSizeEffectMode.Berserker, 1d, 1d));
        Check("NoS DSP: Berserker saturation changes voice", true,
            berserkerAudio.All(float.IsFinite) && ToneAmplitude(berserkerAudio, 1320d) > 0.001d);
        var specialSpeaker = new Player { NosRole = new NosRoleData(1, "berserker", "Berserker",
            "Berserker+Instance", false, 2, true) };
        Check("NoS Berserker: active body selects distortion", true,
            VoiceDisguiseEffectPolicy.Select(nosTasks, new Player(), specialSpeaker,
                new LobbySettings(), 0, true, false)?.Mode == NosSizeEffectMode.Berserker);
        specialSpeaker.NosRole = specialSpeaker.NosRole with { IsBerserking = false, BodyType = 0 };
        Check("NoS Berserker: inactive body has no distortion", true,
            VoiceDisguiseEffectPolicy.Select(nosTasks, new Player(), specialSpeaker,
                new LobbySettings(), 0, true, false) is null);
        specialSpeaker.NosPlayer = new NosPlayerData { BodyType = 3, NeckLength = 40d, BodyRateX = 1d };
        Check("NoS Rokurokubi: 40 neck units add one octave", true,
            VoiceDisguiseEffectPolicy.Select(nosTasks, new Player(), specialSpeaker,
                new LobbySettings(), 0, true, false) is { Mode: NosSizeEffectMode.SourceFilter, Pitch: 2d });
        Check("NoS Rokurokubi: half strength halves pitch change", true,
            VoiceDisguiseEffectPolicy.Select(nosTasks, new Player(), specialSpeaker,
                new LobbySettings { NosRokurokubiVoiceEffectStrength = 50 }, 0, true, false)
                is { Mode: NosSizeEffectMode.SourceFilter, Pitch: 1.5d });
        Check("NoS Rokurokubi: switch disables effect", true,
            VoiceDisguiseEffectPolicy.Select(nosTasks, new Player(), specialSpeaker,
                new LobbySettings { NosRokurokubiVoiceEffect = false, NosSizeVoiceEffect = false },
                0, true, false) is null);
        specialSpeaker.NosRole = specialSpeaker.NosRole with { IsRainbowStar = true };
        Check("NoS Rainbow Star: reverb active during tasks", true,
            VoiceDisguiseEffectPolicy.ShouldApplyRainbowStarEcho(nosTasks, specialSpeaker, new LobbySettings()));
        Check("NoS Rainbow Star: reverb active during meetings", true,
            VoiceDisguiseEffectPolicy.ShouldApplyRainbowStarEcho(new AmongUsState
                { Mod = AmongUsModType.NebulaOnTheShip, GameState = GameState.Discussion },
                specialSpeaker, new LobbySettings()));
        Check("NoS Rainbow Star: switch disables reverb", false,
            VoiceDisguiseEffectPolicy.ShouldApplyRainbowStarEcho(nosTasks, specialSpeaker,
                new LobbySettings { NosRainbowStarEcho = false }));
        Check("NoS Rainbow Star: zero strength disables reverb", false,
            VoiceDisguiseEffectPolicy.ShouldApplyRainbowStarEcho(nosTasks, specialSpeaker,
                new LobbySettings { NosRainbowStarEchoStrength = 0 }));
        specialSpeaker.NosPlayer = new NosPlayerData
            { Hat = new NosCostumeData("noshat_catudon_Citrus_Orange") };
        Check("NoS Citrus: disguise persists during meetings", true,
            VoiceDisguiseEffectPolicy.Select(new AmongUsState
                { Mod = AmongUsModType.NebulaOnTheShip, GameState = GameState.Discussion },
                new Player(), specialSpeaker, new LobbySettings(), 0, true, false)?.Mode ==
                NosSizeEffectMode.Disguise);
        Check("NoS Citrus: switch disables disguise", true,
            VoiceDisguiseEffectPolicy.Select(nosTasks, new Player(), specialSpeaker,
                new LobbySettings { NosCitrusVoiceEffect = false }, 0, true, false) is null);
        Check("NoS Citrus: configured strength", true,
            VoiceDisguiseEffectPolicy.Select(nosTasks, new Player(), specialSpeaker,
                new LobbySettings { NosCitrusVoiceEffectStrength = 35 }, 0, true, false)?.Strength == 0.35d);
        var listenerEffects = new VoiceEffectStrengths { NosCitrusVoiceEffectStrength = 35 }
            .ApplyTo(new LobbySettings { NosCitrusVoiceEffectStrength = 0 });
        Check("NoS Citrus: listener strength overrides host strength", true,
            VoiceDisguiseEffectPolicy.Select(nosTasks, new Player(), specialSpeaker,
                listenerEffects, 0, true, false)?.Strength == 0.35d);
        Check("NoS Citrus: zero strength disables disguise", true,
            VoiceDisguiseEffectPolicy.Select(nosTasks, new Player(), specialSpeaker,
                new LobbySettings { NosCitrusVoiceEffectStrength = 0 }, 0, true, false) is null);
        var disguisedSpeaker = new Player
        {
            Name = "base", AppearanceName = "disguised", IsImpostor = true
        };
        var disguiseListener = new Player { IsImpostor = true };
        var disguiseTasks = new AmongUsState
        {
            GameState = GameState.Tasks, Players = [disguiseListener, disguisedSpeaker]
        };
        Check("disguise: changed appearance name enables effect", true,
            VoiceDisguiseEffectPolicy.Select(disguiseTasks, disguiseListener, disguisedSpeaker,
                new LobbySettings(), 100, true, false)?.Mode == NosSizeEffectMode.Disguise);
        Check("disguise: zero local strength disables effect", true,
            VoiceDisguiseEffectPolicy.Select(disguiseTasks, disguiseListener, disguisedSpeaker,
                new LobbySettings(), 0, true, false) is null);
        Check("disguise: lobby switch disables effect", true,
            VoiceDisguiseEffectPolicy.Select(disguiseTasks, disguiseListener, disguisedSpeaker,
                new LobbySettings { VoiceEffectEnabled = false }, 100, true, false) is null);
        Check("disguise: impostor radio bypasses effect", true,
            VoiceDisguiseEffectPolicy.Select(disguiseTasks, disguiseListener, disguisedSpeaker,
                new LobbySettings { ImpostorRadioEnabled = true }, 100, true, true) is null);
        disguiseListener.IsDead = true;
        Check("disguise: ghosts hear unmodified voice", true,
            VoiceDisguiseEffectPolicy.Select(disguiseTasks, disguiseListener, disguisedSpeaker,
                new LobbySettings(), 100, true, false) is null);
        disguiseListener.IsDead = false;
        disguisedSpeaker.NosPlayer = new NosPlayerData { BodyRateX = 1d, BodyRateY = 0.5d };
        disguiseTasks.Mod = AmongUsModType.NebulaOnTheShip;
        Check("disguise: NoS size takes priority", true,
            VoiceDisguiseEffectPolicy.Select(disguiseTasks, disguiseListener, disguisedSpeaker,
                new LobbySettings(), 100, true, false)?.Mode == NosSizeEffectMode.SourceFilter);
        disguisedSpeaker.NosPlayer.BodyRateY = 0d;
        disguisedSpeaker.NosPlayer.BodyRateX = 0.8d;
        Check("disguise: zero NoS body height uses 3.2.21 source-filter", true,
            VoiceDisguiseEffectPolicy.Select(disguiseTasks, disguiseListener, disguisedSpeaker,
                new LobbySettings(), 100, true, false)?.Mode == NosSizeEffectMode.SourceFilter);
        disguiseTasks.Map = MapType.Airship;
        disguiseTasks.AirshipMeetingByOutfit = true;
        disguisedSpeaker.NosPlayer.BodyRateY = 0.5d;
        Check("disguise: Airship meeting fallback suppresses all effects", true,
            VoiceDisguiseEffectPolicy.Select(disguiseTasks, disguiseListener, disguisedSpeaker,
                new LobbySettings(), 100, true, false) is null);
        disguiseTasks.AirshipMeetingByOutfit = false;
        disguiseTasks.Mod = AmongUsModType.SuperNewRoles;
        disguisedSpeaker.SnrRole = new SnrRoleData(7, "Jackal", 4, "JumboModifier",
            null, null, JumboCurrentSize: 2.5d, JumboMaxSize: 5d);
        var snrJumbo = VoiceDisguiseEffectPolicy.Select(disguiseTasks, disguiseListener,
            disguisedSpeaker, new LobbySettings { SnrJumboVoice = true,
                VoiceEffectEnabled = false }, 0, true, false);
        Check("SNR Jumbo: live size takes priority over disguise toggle", true,
            snrJumbo is { Mode: NosSizeEffectMode.SourceFilter, Pitch: 0.7d, Formant: 0.775d });
        disguisedSpeaker.SnrRole = disguisedSpeaker.SnrRole with { JumboMaxSize = null };
        Check("SNR Jumbo: missing size blocks disguise fallback", true,
            VoiceDisguiseEffectPolicy.Select(disguiseTasks, disguiseListener, disguisedSpeaker,
                new LobbySettings { SnrJumboVoice = true }, 100, true, false) is null);
        disguisedSpeaker.SnrRole = disguisedSpeaker.SnrRole with { JumboMaxSize = 5d };
        Check("SNR Jumbo: inaudible speaker gets no effect", true,
            VoiceDisguiseEffectPolicy.Select(disguiseTasks, disguiseListener, disguisedSpeaker,
                new LobbySettings { SnrJumboVoice = true }, 100, false, false) is null);
        var disguiseAudio = CreateSizeEffectAudio(new NosSizeVoiceEffect(NosSizeEffectMode.Disguise, 1d, 1d), 850d);
        Check("disguise DSP: pitch-up path shifts center-band voice", true,
            ToneAmplitude(disguiseAudio, 1700d) > ToneAmplitude(disguiseAudio, 850d));
        Check("dummy speaker: never audible", false,
            SpatialVoicePolicy.Calculate(discussion, new Player(), new Player { IsDummy = true },
                new SpatialVoiceSettings()).Audible);

        var radioOnlyPolicy = new SpatialVoiceSettings(ImpostorRadioEnabled: true,
            ImpostorRadioOnlyMode: true, MeetingGhostOnly: true);
        var tasks = new AmongUsState { GameState = GameState.Tasks };
        var visionTasks = new AmongUsState { GameState = GameState.Tasks, LightRadius = 2d };
        var visionPolicy = new SpatialVoiceSettings(MaxDistance: 5.32d, VisionHearing: true);
        Check("vision hearing: crew range follows light radius + 0.5", false,
            SpatialVoicePolicy.Calculate(visionTasks, new Player(), new Player { X = 3d },
                visionPolicy).Audible);
        Check("vision hearing: impostor keeps configured range", true,
            SpatialVoicePolicy.Calculate(visionTasks, new Player { IsImpostor = true },
                new Player { X = 3d }, visionPolicy).Audible);
        Check("vision hearing: disabling restores configured range", true,
            SpatialVoicePolicy.Calculate(visionTasks, new Player(), new Player { X = 3d },
                visionPolicy with { VisionHearing = false }).Audible);
        var wideSightAirship = new AmongUsState
        {
            Mod = AmongUsModType.NebulaOnTheShip, GameState = GameState.Tasks,
            Map = MapType.Airship, LightRadius = 35d
        };
        var distantAirshipSpeaker = new Player { X = 30d };
        Check("NoS neutral: Archive-Cockpit-scale separation stays silent with wide sight", false,
            SpatialVoicePolicy.Calculate(wideSightAirship,
                new Player { NosPlayer = new NosPlayerData { IsNeutral = true } },
                distantAirshipSpeaker, visionPolicy).Audible);
        Check("NoS neutral: third-party fallback also stays silent at long range", false,
            SpatialVoicePolicy.Calculate(wideSightAirship, new Player { IsThirdParty = true },
                distantAirshipSpeaker, visionPolicy).Audible);
        Check("NoS neutral: lobby range still permits nearby speech", true,
            SpatialVoicePolicy.Calculate(wideSightAirship,
                new Player { NosPlayer = new NosPlayerData { IsNeutral = true } },
                new Player { X = 3d }, visionPolicy).Audible);
        Check("NoS crew: wide sight still permits distant speech", true,
            SpatialVoicePolicy.Calculate(wideSightAirship, new Player(),
                distantAirshipSpeaker, visionPolicy).Audible);
        Check("NoS impostor: distant speech remains outside lobby range", false,
            SpatialVoicePolicy.Calculate(wideSightAirship, new Player { IsImpostor = true },
                distantAirshipSpeaker, visionPolicy).Audible);
        Check("other MOD: third party keeps existing vision-hearing range", true,
            SpatialVoicePolicy.Calculate(new AmongUsState
                { Mod = AmongUsModType.SuperNewRoles, GameState = GameState.Tasks, LightRadius = 35d },
                new Player { IsThirdParty = true }, distantAirshipSpeaker, visionPolicy).Audible);
        Check("NoS neutral: disabled vision hearing still uses lobby range", false,
            SpatialVoicePolicy.Calculate(wideSightAirship, new Player { IsThirdParty = true },
                distantAirshipSpeaker, visionPolicy with { VisionHearing = false }).Audible);
        var meetingOutfit = new Player { CurrentOutfit = 1, ColorId = 0, AppearanceColorId = 0 };
        var otherMeetingOutfit = new Player { CurrentOutfit = 1, ColorId = 1, AppearanceColorId = 1,
            X = 30d };
        Check("Airship outfit fallback: two matching active outfits", true,
            AirshipMeetingRules.IsMeetingByOutfit(GameState.Tasks, MapType.Airship,
                [meetingOutfit, otherMeetingOutfit]));
        otherMeetingOutfit.AppearanceColorId = 2;
        Check("Airship outfit fallback: a real disguise excludes fallback", false,
            AirshipMeetingRules.IsMeetingByOutfit(GameState.Tasks, MapType.Airship,
                [meetingOutfit, otherMeetingOutfit]));
        otherMeetingOutfit.AppearanceColorId = 1;
        Check("Airship outfit fallback: invalid third player is ignored", true,
            AirshipMeetingRules.IsMeetingByOutfit(GameState.Tasks, MapType.Airship,
                [meetingOutfit, otherMeetingOutfit, new Player { Bugged = true, CurrentOutfit = 2 }]));
        Check("Airship outfit fallback: invalid player cannot satisfy minimum", false,
            AirshipMeetingRules.IsMeetingByOutfit(GameState.Tasks, MapType.Airship,
                [meetingOutfit, new Player { Bugged = true, CurrentOutfit = 1, AppearanceColorId = 0 }]));
        var airshipOutfitMeeting = new AmongUsState
        {
            GameState = GameState.Tasks, Map = MapType.Airship, AirshipMeetingByOutfit = true
        };
        var airshipFallbackMix = SpatialVoicePolicy.Calculate(airshipOutfitMeeting,
            meetingOutfit, otherMeetingOutfit,
            new SpatialVoiceSettings(MaxDistance: 5d, WallsBlockAudio: true, HearThroughCameras: true));
        Check("Airship outfit fallback: distance and walls bypassed", true,
            airshipFallbackMix.Audible && airshipFallbackMix.Gain == 1d && airshipFallbackMix.Pan == 0d);
        Check("Airship meeting fallback: living player cannot hear a haunting ghost", false,
            SpatialVoicePolicy.Calculate(airshipOutfitMeeting,
                new Player { IsImpostor = true }, new Player { IsDead = true },
                new SpatialVoiceSettings(Haunting: true)).Audible);
        var spawnWindow = new AirshipSpawnFallback();
        var spawnClock = new DateTimeOffset(2026, 10, 3, 0, 0, 0, TimeSpan.Zero);
        spawnWindow.Update(new AmongUsState
            { GameState = GameState.Discussion, Map = MapType.Airship }, spawnClock);
        var airshipAfterMeeting = new AmongUsState
            { GameState = GameState.Tasks, OldGameState = GameState.Discussion, Map = MapType.Airship };
        spawnWindow.Update(airshipAfterMeeting, spawnClock);
        Check("Airship spawn: 15-second window begins after discussion", true,
            spawnWindow.IsActive(airshipAfterMeeting, spawnClock.AddMilliseconds(14_999)) &&
            !spawnWindow.IsActive(airshipAfterMeeting, spawnClock.AddSeconds(15)));
        spawnWindow.Update(new AmongUsState
            { GameState = GameState.Tasks, OldGameState = GameState.Tasks, Map = MapType.Airship },
            spawnClock.AddSeconds(10));
        Check("Airship spawn: later task snapshots do not extend the window", false,
            spawnWindow.IsActive(airshipAfterMeeting, spawnClock.AddSeconds(15)));
        var spawnMix = SpatialVoicePolicy.Calculate(airshipAfterMeeting,
            new Player(), new Player { X = 20d }, new SpatialVoiceSettings(MaxDistance: 5d),
            airshipSpawnFallback: true);
        Check("Airship spawn: living player hears distant voice centered", true,
            spawnMix is { Audible: true, Pan: 0d, Gain: 1d });
        var zeroCoordinateMix = SpatialVoicePolicy.Calculate(
            new AmongUsState { GameState = GameState.Tasks, Map = MapType.Airship },
            new Player { X = 0d, Y = 0d }, new Player { X = 0d, Y = 0.5d },
            new SpatialVoiceSettings(MaxDistance: 5d));
        Check("Airship main hall: zero position remains audible", true,
            zeroCoordinateMix.Audible && zeroCoordinateMix.Distance == 0.5d);
        var fallingState = new AmongUsState
        {
            Mod = AmongUsModType.SuperNewRoles, GameState = GameState.Tasks
        };
        var fallingSpeaker = new Player
        {
            IsDead = true, SnrPushedFalling = true, SnrPushOrigin = new VoicePosition(1d, 0d), X = 100d
        };
        var fallingMix = SpatialVoicePolicy.Calculate(fallingState, new Player(), fallingSpeaker,
            new SpatialVoiceSettings(MaxDistance: 5d));
        Check("SNR push: falling voice uses origin and adds reverb", true,
            fallingMix.Audible && fallingMix.Reverb && fallingMix.Distance == 1d);
        var dryFalling = SpatialVoicePolicy.Calculate(fallingState, new Player(), fallingSpeaker,
            new SpatialVoiceSettings(MaxDistance: 5d, SnrPushReverb: false));
        Check("SNR push: disabling reverb preserves speech", true, dryFalling.Audible && !dryFalling.Reverb);
        var softFalling = SpatialVoicePolicy.Calculate(fallingState, new Player(), fallingSpeaker,
            new SpatialVoiceSettings(MaxDistance: 5d, SnrPushReverbStrength: 25));
        Check("SNR push: personal strength reaches audio mix", true, softFalling.ReverbStrength == 25 && softFalling.Audible);
        fallingSpeaker.SnrPushedFalling = false;
        Check("SNR push: final death restores ghost hearing rule", false,
            SpatialVoicePolicy.Calculate(fallingState, new Player(), fallingSpeaker,
                new SpatialVoiceSettings(MaxDistance: 5d)).Audible);
        VoiceRoleReleaseSelfTest.Verify(Check);
        var spawnCameraState = new AmongUsState
        {
            GameState = GameState.Tasks, Map = MapType.Airship, CurrentCamera = CameraLocation.East
        };
        var spawnCameraMix = SpatialVoicePolicy.Calculate(spawnCameraState,
            new Player(), new Player { X = -8.2872d, Y = 0.0527d },
            new SpatialVoiceSettings(HearThroughCameras: true), airshipSpawnFallback: true);
        Check("Airship spawn: camera reception does not replace the centered fallback", true,
            spawnCameraMix is { Audible: true, Pan: 0d, Gain: 1d, CameraMuffled: false });
        Check("Airship spawn: ghost listener still obeys distance", false,
            SpatialVoicePolicy.Calculate(airshipAfterMeeting,
                new Player { IsDead = true }, new Player { X = 20d },
                new SpatialVoiceSettings(MaxDistance: 5d), airshipSpawnFallback: true).Audible);
        var spawnDoorState = new AmongUsState
        {
            GameState = GameState.Tasks, Map = MapType.Airship, ClosedDoors = [20]
        };
        Check("Airship spawn: closed doors still block the fallback", false,
            SpatialVoicePolicy.Calculate(spawnDoorState,
                new Player { X = 32.5d, Y = -4.1d }, new Player { X = 32.5d, Y = -4.5d },
                new SpatialVoiceSettings(WallsBlockAudio: true), airshipSpawnFallback: true).Audible);
        spawnWindow.Update(new AmongUsState
            { GameState = GameState.Lobby, Map = MapType.Airship }, spawnClock.AddSeconds(1));
        Check("Airship spawn: leaving tasks clears the window", false,
            spawnWindow.IsActive(airshipAfterMeeting, spawnClock.AddSeconds(1)));
        Check("vision hearing: pan uses effective range", true,
            Math.Abs(SpatialVoicePolicy.Calculate(visionTasks, new Player(),
                new Player { X = 1d }, visionPolicy).Pan - 0.4d) < 0.001d);
        Check("vision hearing: invalid short range follows 3.2.7 floor", false,
            SpatialVoicePolicy.Calculate(new AmongUsState { GameState = GameState.Tasks, LightRadius = 0d },
                new Player(), new Player { X = 1.2d }, visionPolicy).Audible);
        Check("vision hearing: lobby also uses the effective range", false,
            SpatialVoicePolicy.Calculate(new AmongUsState { GameState = GameState.Lobby, LightRadius = 0d },
                new Player(), new Player { X = 3d }, visionPolicy).Audible);
        Check("radio-only: proximity silenced", false,
            SpatialVoicePolicy.Calculate(tasks, new Player { IsImpostor = true },
                new Player { IsImpostor = true }, radioOnlyPolicy).Audible);
        Check("radio-only: impostor radio audible", true,
            SpatialVoicePolicy.Calculate(tasks, new Player { IsImpostor = true },
                new Player { IsImpostor = true }, radioOnlyPolicy, true).Audible);
        Check("radio-only: crew cannot hear radio", false,
            SpatialVoicePolicy.Calculate(tasks, new Player(),
                new Player { IsImpostor = true }, radioOnlyPolicy, true).Audible);

        var commsTasks = new AmongUsState { GameState = GameState.Tasks, CommsSabotaged = true };
        var commsPolicy = new SpatialVoiceSettings(CommsSabotage: true, ImpostorRadioEnabled: true);
        Check("comms: living crew cannot hear proximity", false,
            SpatialVoicePolicy.Calculate(commsTasks, new Player(), new Player(), commsPolicy).Audible);
        Check("comms: impostor still hears proximity", true,
            SpatialVoicePolicy.Calculate(commsTasks, new Player { IsImpostor = true },
                new Player(), commsPolicy).Audible);
        Check("comms: ghost still hears proximity", true,
            SpatialVoicePolicy.Calculate(commsTasks, new Player { IsDead = true },
                new Player(), commsPolicy).Audible);
        Check("comms: radio overrides block for eligible receiver", true,
            SpatialVoicePolicy.Calculate(commsTasks, new Player { IsImpostor = true },
                new Player { IsImpostor = true }, commsPolicy, true).Audible);
        Check("comms: disabled option leaves crew audible", true,
            SpatialVoicePolicy.Calculate(commsTasks, new Player(), new Player(),
                commsPolicy with { CommsSabotage = false }).Audible);

        var ghostListener = new Player { IsDead = true };
        var livingSpeaker = new Player();
        var ghostVolumePolicy = new SpatialVoiceSettings(CrewVolumeAsGhost: 0.35d,
            GhostVolumeAsImpostor: 0.1d, Haunting: true, ImpostorRadioEnabled: true);
        CheckGain("ghost volume: tasks proximity", 0.35d,
            SpatialVoicePolicy.Calculate(tasks, ghostListener, livingSpeaker, ghostVolumePolicy).Gain);
        CheckGain("ghost volume: meeting", 0.35d,
            SpatialVoicePolicy.Calculate(discussion, ghostListener, livingSpeaker, ghostVolumePolicy).Gain);
        CheckGain("ghost volume: radio", 0.35d,
            SpatialVoicePolicy.Calculate(tasks, ghostListener,
                new Player { IsImpostor = true, X = 20 }, ghostVolumePolicy, true).Gain);
        CheckGain("impostor hearing ghost: tasks", 0.1d,
            SpatialVoicePolicy.Calculate(tasks, new Player { IsImpostor = true },
                new Player { IsDead = true }, ghostVolumePolicy).Gain);
        Check("ghost reverb: haunting during tasks", true,
            SpatialVoicePolicy.Calculate(tasks, new Player { IsImpostor = true },
                new Player { IsDead = true }, ghostVolumePolicy).Reverb);
        Check("ghost reverb: disabled in meeting", false,
            SpatialVoicePolicy.Calculate(discussion, new Player { IsImpostor = true },
                new Player { IsDead = true }, ghostVolumePolicy).Reverb);
        Check("ghost reverb: ghost listener does not receive it", false,
            SpatialVoicePolicy.Calculate(tasks, ghostListener,
                new Player { IsDead = true }, ghostVolumePolicy).Reverb);

        var configuredPlayer = new Player { PlayerConfigId = 123, NameHash = 456 };
        var playerConfigs = new Dictionary<int, PlayerAudioConfig>
        {
            [123] = new(0.4d),
            [456] = new(0.7d)
        };
        var normalMix = new PeerVoiceMix(0.8d, 0d, 0d, "proximity");
        CheckGain("player config: uid takes precedence over name", 0.32d,
            PlayerAudioConfig.For(configuredPlayer, playerConfigs).Apply(normalMix).Gain);
        playerConfigs.Remove(123);
        CheckGain("player config: name-hash fallback", 0.56d,
            PlayerAudioConfig.For(configuredPlayer, playerConfigs).Apply(normalMix).Gain);
        CheckGain("player config: default volume", 0.8d,
            PlayerAudioConfig.For(configuredPlayer, new Dictionary<int, PlayerAudioConfig>()).Apply(normalMix).Gain);
        CheckGain("player config: muted", 0d,
            new PlayerAudioConfig(2d, true).Apply(normalMix).Gain);
        CheckGain("player config: zero volume", 0d,
            new PlayerAudioConfig(0d).Apply(normalMix).Gain);
        CheckGain("player config: 200 percent", 1.6d,
            new PlayerAudioConfig(2d).Apply(normalMix).Gain);
        CheckGain("player config: preserve stored fractional volume", 0.117d,
            new PlayerAudioConfig(0.117d).Normalize().Volume);
        CheckGain("player config: clamp invalid volume", 2d,
            new PlayerAudioConfig(5d).Normalize().Volume);

        Check("quality: unmeasured", true, new ConnectionQuality().Bars == 0);
        Check("quality: good server ping", true, new ConnectionQuality(ServerPingMs: 25d).Bars == 3);
        Check("quality: moderate server ping", true, new ConnectionQuality(ServerPingMs: 180d).Bars == 2);
        Check("quality: unstable server ping", true, new ConnectionQuality(ServerPingMs: 320d).Bars == 1);
        Check("quality: jitter can lower bars", true,
            new ConnectionQuality(JitterMs: 35d, ServerPingMs: 25d).Bars == 2);
        Check("quality: server ping takes precedence over peer RTT", true,
            new ConnectionQuality(RttMs: 400d, ServerPingMs: 25d).Bars == 3);
        RtpAudioJitterEstimator.Verify();
        var inboundReport = WebRtcPeerManager.FromReceptionReport(
            new ReceptionReportSample(1, 64, 8, 1200, 8_925_869, 0, 0), observedJitterMs: 1.5d);
        CheckGain("quality: observed RTP jitter", 1.5d, inboundReport.JitterMs ?? -1d);
        CheckGain("quality: RTCP interval loss percent", 25d, inboundReport.LossPercent ?? -1d);
        Check("quality: RTCP does not fabricate RTT", true, inboundReport.RttMs is null);
        var hostCandidate = new RTCIceCandidate(RTCIceProtocol.udp,
            System.Net.IPAddress.Loopback, 5000, RTCIceCandidateType.host);
        var relayCandidate = new RTCIceCandidate(RTCIceProtocol.udp,
            System.Net.IPAddress.Loopback, 5001, RTCIceCandidateType.relay);
        Check("quality: no nominated ICE pair is not direct", true,
            !WebRtcPeerManager.IsDirectHostPair(null));
        Check("quality: nominated host pair is direct", true,
            WebRtcPeerManager.IsDirectHostPair(new ChecklistEntry(hostCandidate, hostCandidate, true)));
        Check("quality: nominated relay pair is not direct", true,
            !WebRtcPeerManager.IsDirectHostPair(new ChecklistEntry(hostCandidate, relayCandidate, true)));
        Check("quality: direct path is included in report", true,
            WebRtcPeerManager.FromReceptionReport(
                new ReceptionReportSample(1, 0, 0, 0, 0, 0, 0), 1.5d, direct: true).Direct);
        var roundTrip = new RtcpRoundTripEstimator();
        var sentAt = System.Diagnostics.Stopwatch.GetTimestamp();
        const uint lastSenderReport = 123_456;
        roundTrip.ObserveSent(new RTCPSenderReport(7, (ulong)lastSenderReport << 16, 0, 0, 0, []), sentAt);
        roundTrip.ObserveReceived(new ReceptionReportSample(8, 0, 0, 0, 0,
            lastSenderReport, 1_311), sentAt + System.Diagnostics.Stopwatch.Frequency / 10);
        Check("quality: mismatched sender SSRC does not fabricate RTT", true, roundTrip.RttMs is null);
        roundTrip.ObserveReceived(new ReceptionReportSample(7, 0, 0, 0, 0,
            lastSenderReport, 1_311), sentAt + System.Diagnostics.Stopwatch.Frequency / 10);
        Check("quality: RTCP RTT excludes remote report delay", true,
            roundTrip.RttMs is >= 79d and <= 81d);
        CheckGain("quality: RTT survives report merge", roundTrip.RttMs ?? -1d,
            WebRtcPeerManager.FromReceptionReport(
                new ReceptionReportSample(1, 0, 0, 0, 0, 0, 0), 1.5d, rttMs: roundTrip.RttMs).RttMs ?? -1d);
        const string iceTransactionId = "ice-rtt-0001";
        var icePair = new ChecklistEntry(hostCandidate, hostCandidate, true)
        {
            RequestTransactionID = iceTransactionId
        };
        var otherIcePair = new ChecklistEntry(hostCandidate, hostCandidate, true)
        {
            RequestTransactionID = iceTransactionId
        };
        var iceRequest = new STUNMessage(STUNMessageTypesEnum.BindingRequest);
        iceRequest.Header.TransactionId = System.Text.Encoding.ASCII.GetBytes(iceTransactionId);
        var iceResponse = new STUNMessage(STUNMessageTypesEnum.BindingSuccessResponse);
        iceResponse.Header.TransactionId = System.Text.Encoding.ASCII.GetBytes(iceTransactionId);
        var iceRoundTrip = new IceRoundTripEstimator();
        iceRoundTrip.ObserveSent(iceRequest, icePair, sentAt);
        Check("quality: ICE response must match nominated transaction", true,
            iceRoundTrip.GetRttMs(icePair) is null &&
            iceRoundTrip.GetRttMs(otherIcePair) is null);
        icePair.RequestTransactionID = "next-check-id";
        iceRoundTrip.ObserveReceived(iceResponse, icePair, sentAt + System.Diagnostics.Stopwatch.Frequency / 100);
        Check("quality: nominated ICE binding round trip", true,
            iceRoundTrip.GetRttMs(icePair) is >= 9d and <= 11d &&
            iceRoundTrip.GetRttMs(otherIcePair) is null);
        icePair.RequestTransactionID = iceTransactionId;
        var relayedIceRequest = new STUNMessage(STUNMessageTypesEnum.SendIndication);
        relayedIceRequest.Attributes.Add(new STUNAttribute(STUNAttributeTypesEnum.Data,
            iceRequest.ToByteBuffer(null, false)));
        iceRoundTrip.ObserveSent(relayedIceRequest, icePair, sentAt);
        iceRoundTrip.ObserveReceived(iceResponse, icePair, sentAt + System.Diagnostics.Stopwatch.Frequency / 50);
        Check("quality: TURN SendIndication carries the same ICE binding request", true,
            iceRoundTrip.GetRttMs(icePair) is >= 19d and <= 21d);

        Check("mod: Nebula plugin", true,
            AmongUsModDetector.Detect(@"C:\Games\Among Us\Among Us.exe", [], ["NebulaLoader.dll"])
                .Id == AmongUsModType.NebulaOnTheShip);
        Check("mod: loaded SNR overrides plugin", true,
            AmongUsModDetector.Detect(@"C:\Games\Among Us\Among Us.exe", ["SuperNewRoles.dll"],
                ["NebulaLoader.dll"]).Id == AmongUsModType.SuperNewRoles);
        Check("mod: TOH4E path", true,
            AmongUsModDetector.Detect(@"C:\Games\TOH4E_EM\Among Us.exe", [], ["NebulaLoader.dll"])
                .Id == AmongUsModType.TownOfHostForE);
        Check("mod: loaded Nebula overrides TOH4E folder", true,
            AmongUsModDetector.Detect(@"C:\Games\TOH4E_EM\Among Us.exe", ["Nebula.dll"], [])
                .Id == AmongUsModType.NebulaOnTheShip);
        foreach (var dll in new[]
                 {
                     "TownOfHost_ForE.dll", "TownOfHost_ForE_EM.dll",
                     "TownOfHostForE.dll", "TownOfHostForE_EM.dll"
                 })
        {
            Check($"mod: loaded {dll} without folder hint", true,
                AmongUsModDetector.Detect(@"C:\Games\Among Us\Among Us.exe", [dll], [])
                    .Id == AmongUsModType.TownOfHostForE);
            Check($"mod: plugin {dll} without folder hint", true,
                AmongUsModDetector.Detect(@"C:\Games\Among Us\Among Us.exe", [], [dll])
                    .Id == AmongUsModType.TownOfHostForE);
        }
        foreach (var dll in new[]
                 {
                     "TOWNOFHOSTFORE_EM.DLL", "TownOfHost-ForE-EM.dll",
                     @"C:\Games\Among Us\BepInEx\plugins\TownOfHostForE_EM.dll"
                 })
        {
            Check($"mod: normalized TOH4E plugin {dll}", true,
                AmongUsModDetector.IsToh4eDll(dll) &&
                AmongUsModDetector.Detect(@"C:\Games\Among Us\Among Us.exe", [], [dll])
                    .Id == AmongUsModType.TownOfHostForE);
        }
        foreach (var dll in new[]
                 {
                     "TownOfHost.dll", "TownOfHostEnhanced.dll", "TownOfHostForElse.dll",
                     "TownOfHost_ForE_EM.dll.bak"
                 })
        {
            Check($"mod: reject unrelated DLL {dll}", true,
                !AmongUsModDetector.IsToh4eDll(dll) &&
                AmongUsModDetector.Detect(@"C:\Games\Among Us\Among Us.exe", [], [dll])
                    .Id == AmongUsModType.None);
        }
        Check("mod: vanilla", true,
            AmongUsModDetector.Detect(@"C:\Games\Among Us\Among Us.exe", [], [])
                .Id == AmongUsModType.None);

        Check("appearance: shifted color is visible change", true,
            new Player { ColorId = 1, CurrentOutfit = 1, AppearanceColorId = 2 }.HasVisibleAppearanceChanged());
        Check("appearance: empty cosmetic aliases do not change look", true,
            !new Player { ColorId = 1, CurrentOutfit = 1, AppearanceColorId = 1,
                HatId = "hat_NoHat", SkinId = "skin_None", VisorId = "visor_EmptyVisor" }
                .HasVisibleAppearanceChanged());
        Check("appearance: inactive outfit is not hidden", true,
            !new Player { ColorId = 1, CurrentOutfit = 0, AppearanceColorId = 2 }.HasVisibleAppearanceChanged());

        var ventPolicy = new SpatialVoiceSettings(HearImpostorsInVents: true,
            ImpostorsHearImpostorsInVents: true, ImpostorRadioEnabled: true);
        var ventSpeaker = new Player { IsImpostor = true, InVent = true };
        var impostorListener = new Player { IsImpostor = true };
        var ventMix = SpatialVoicePolicy.Calculate(tasks, impostorListener, ventSpeaker, ventPolicy);
        Check("vent: proximity voice is muffled", true, ventMix.Muffled);
        CheckGain("vent: unmodified gain is halved", 0.5d, ventMix.Gain);
        Check("vent: meeting voice is not muffled", false,
            SpatialVoicePolicy.Calculate(discussion, impostorListener, ventSpeaker, ventPolicy).Muffled);
        var ventRadioMix = SpatialVoicePolicy.Calculate(tasks, impostorListener, ventSpeaker, ventPolicy, true);
        Check("vent: radio high-pass replaced by low-pass", true,
            ventRadioMix.Muffled && !ventRadioMix.RadioHighPass && ventRadioMix.RadioEcho);
        CheckGain("vent: radio gain is halved", 0.5d, ventRadioMix.Gain);
        var lowTone = MeasureFilteredRms(500d);
        var highTone = MeasureFilteredRms(8_000d);
        Check("vent DSP: low frequency remains audible", true, lowTone > 0.1d);
        Check("vent DSP: high frequency attenuated", true, highTone < lowTone * 0.25d);
        var radioLowTone = MeasureRadioFilteredRms(200d);
        var radioHighTone = MeasureRadioFilteredRms(4_000d);
        Check("radio DSP: low frequency attenuated", true, radioLowTone < radioHighTone * 0.25d);
        Check("radio DSP: high frequency remains audible", true, radioHighTone > 0.1d);
        CheckGain("Web Audio Q: vent 20 dB", 10d, WebAudioBiquadQ.ToLinear(20f));
        CheckGain("Web Audio Q: radio 10 dB", Math.Sqrt(10d), WebAudioBiquadQ.ToLinear(10f));
        CheckGain("Web Audio Q: camera -15 dB", Math.Pow(10d, -0.75d), WebAudioBiquadQ.ToLinear(-15f));
        var echo = new RadioEchoSampleProvider(new TestImpulseStereoSource()) { Enabled = true };
        Check("radio echo DSP: idle peer does not retain a delay buffer", true,
            echo.DelayCapacitySamples == 0);
        var echoSamples = new float[17_282];
        echo.Read(echoSamples, 0, echoSamples.Length);
        Check("radio echo DSP: active peer allocates the 90 ms buffer", true,
            echo.DelayCapacitySamples == 8_640);
        CheckGain("radio echo DSP: dry signal", 0.92d, echoSamples[0]);
        CheckGain("radio echo DSP: first 90 ms reflection", 0.2d, echoSamples[8_640]);
        CheckGain("radio echo DSP: second reflection", 0.024d, echoSamples[17_280]);
        CheckGain("radio echo DSP: channels remain separate", 0d, echoSamples[8_641]);
        echo.Enabled = false;
        echo.Read(echoSamples, 0, 2);
        Check("radio echo DSP: disabling releases delay history", true,
            echo.DelayCapacitySamples == 0);
        echo.Enabled = true;
        echo.Read(echoSamples, 0, 2);
        Check("radio echo DSP: re-enabling begins with a silent delay", true,
            echo.DelayCapacitySamples == 8_640 && echoSamples[0] == 0f);
        var cameraPolicy = new SpatialVoiceSettings(HearThroughCameras: true);
        var airshipCamera = new AmongUsState
        {
            GameState = GameState.Tasks, Map = MapType.Airship, CurrentCamera = CameraLocation.East
        };
        var cameraSpeaker = new Player { X = -8.2872d, Y = 0.0527d };
        var cameraMix = SpatialVoicePolicy.Calculate(airshipCamera, new Player(), cameraSpeaker, cameraPolicy);
        Check("camera: distant speaker at selected camera is audible", true, cameraMix.Audible);
        Check("camera: 2.3 kHz muffle selected", true, cameraMix.CameraMuffled && !cameraMix.Muffled);
        CheckGain("camera: unmodified gain becomes 0.8", 0.8d, cameraMix.Gain);
        Check("camera: disabled lobby option keeps speaker out of range", false,
            SpatialVoicePolicy.Calculate(airshipCamera, new Player(), cameraSpeaker,
                cameraPolicy with { HearThroughCameras = false }).Audible);
        Check("camera: nearby speaker uses proximity audio", false,
            SpatialVoicePolicy.Calculate(airshipCamera, new Player(), new Player { X = 1d },
                cameraPolicy).CameraMuffled);
        Check("camera: invalid map does not create a phantom camera", false,
            SpatialVoicePolicy.Calculate(new AmongUsState
                { GameState = GameState.Tasks, Map = MapType.Fungle, CurrentCamera = CameraLocation.East }, new Player(),
                cameraSpeaker, cameraPolicy).Audible);
        var skeldCamera = new AmongUsState
        {
            GameState = GameState.Tasks, Map = MapType.TheSkeld, CurrentCamera = CameraLocation.Skeld
        };
        Check("camera: Skeld surveillance uses closest camera", true,
            SpatialVoicePolicy.Calculate(skeldCamera, new Player(),
                new Player { X = 13.2417d, Y = -4.348d }, cameraPolicy).CameraMuffled);
        var cameraLowTone = MeasureCameraFilteredRms(500d);
        var cameraHighTone = MeasureCameraFilteredRms(8_000d);
        Check("camera DSP: high frequency attenuated", true, cameraHighTone < cameraLowTone * 0.25d);

        var fungleListener = new Player { X = 12d, Y = -15d };
        var fungleSpeaker = new Player { X = 15d, Y = -15d };
        var fungleTasks = new AmongUsState { GameState = GameState.Tasks, Map = MapType.Fungle };
        Check("wall map: Fungle path blocks line of sight", true,
            WallCollision.Intersects(fungleListener, fungleSpeaker, MapType.Fungle, []));
        Check("wall policy: living listener blocked", false,
            SpatialVoicePolicy.Calculate(fungleTasks, fungleListener, fungleSpeaker,
                new SpatialVoiceSettings(WallsBlockAudio: true)).Audible);
        Check("spatial off: wall still blocks audio", false,
            SpatialVoicePolicy.Calculate(fungleTasks, fungleListener, fungleSpeaker,
                new SpatialVoiceSettings(WallsBlockAudio: true, SpatialAudio: false)).Audible);
        Check("wall policy: disabled option preserves proximity", true,
            SpatialVoicePolicy.Calculate(fungleTasks, fungleListener, fungleSpeaker,
                new SpatialVoiceSettings()).Audible);
        Check("wall policy: dead listener ignores walls", true,
            SpatialVoicePolicy.Calculate(fungleTasks, new Player { X = 12d, Y = -15d, IsDead = true },
                fungleSpeaker, new SpatialVoiceSettings(WallsBlockAudio: true)).Audible);
        Check("wall policy: meetings ignore walls", true,
            SpatialVoicePolicy.Calculate(new AmongUsState { GameState = GameState.Discussion, Map = MapType.Fungle },
                fungleListener, fungleSpeaker, new SpatialVoiceSettings(WallsBlockAudio: true)).Audible);
        Check("wall policy: radio overrides walls", true,
            SpatialVoicePolicy.Calculate(fungleTasks,
                new Player { X = 12d, Y = -15d, IsImpostor = true },
                new Player { X = 15d, Y = -15d, IsImpostor = true },
                new SpatialVoiceSettings(WallsBlockAudio: true, ImpostorRadioEnabled: true), true).Audible);
        var skeldDoorLeft = new Player { X = 4.5d, Y = 1.5d };
        var skeldDoorRight = new Player { X = 5.5d, Y = 1.5d };
        Check("closed door: open Skeld gap", false,
            WallCollision.Intersects(skeldDoorLeft, skeldDoorRight, MapType.TheSkeld, []));
        Check("closed door: Skeld door ID 0", true,
            WallCollision.Intersects(skeldDoorLeft, skeldDoorRight, MapType.TheSkeld, [0]));
        Check("closed door: mirrored April Skeld", true,
            WallCollision.Intersects(new Player { X = -4.5d, Y = 1.5d },
                new Player { X = -5.5d, Y = 1.5d }, MapType.TheSkeldApril, [0]));
        var airshipDoorTop = new Player { X = 32.5d, Y = -4.1d };
        var airshipDoorBottom = new Player { X = 32.5d, Y = -4.5d };
        Check("closed door: open Airship gap", false,
            WallCollision.Intersects(airshipDoorTop, airshipDoorBottom, MapType.Airship, []));
        Check("closed door: Airship door ID 20", true,
            WallCollision.Intersects(airshipDoorTop, airshipDoorBottom, MapType.Airship, [20]));

        var lobbySettings = new LobbySettings
        {
            MaxDistance = 7.4d,
            JackalRadioEnabled = true,
            NosSizeVoiceEffect = false,
            NosFixerJammingVoiceBlock = false,
            ImpostorRadioEnabled = true,
            PublicLobbyOn = true,
            PublicLobbyTitle = "互換テスト"
        };
        var wire = lobbySettings.ToWireJson();
        Check("TOH ghost roles: legacy host omits optional map", true,
            !JsonDocument.Parse(wire).RootElement.TryGetProperty("tohGhostRoles", out _));
        var perRoleWire = (lobbySettings with { TohGhostRoles = new Dictionary<string, bool>
        {
            ["Jackal"] = true, ["Oniichan"] = false
        } }).ToWireJson();
        var perRoleImported = JsonSerializer.Deserialize<LobbySettings>(perRoleWire,
            LobbySettings.WireJsonOptions);
        Check("TOH ghost roles: host settings round-trip without losing other roles", true,
            perRoleImported?.TohGhostRoles is { Count: 2 } map &&
            map.GetValueOrDefault("Jackal") && !map.GetValueOrDefault("Oniichan"));
        using (var document = JsonDocument.Parse(wire))
        {
            // TanukiBCL 3.2.8 ILobbySettings, plus its public-lobby MOD wire extension.
            var releasedWireFields = new HashSet<string>(StringComparer.Ordinal)
            {
                "maxDistance", "visionHearing", "haunting", "snrJumboVoice", "snrPushReverb",
                "snrBuskerReviveHideVoice", "nosBuskerReviveHideVoice",
                "jackalHaunting", "jackalHearOutsideVents", "jackalTalkInVents",
                "jackalRadioEnabled", "sidekickHaunting", "sidekickHearOutsideVents",
                "sidekickTalkInVents", "nosNeutralKillerHaunting", "nosVoicePositions",
                "nosSizeVoiceEffect", "nosFixerJammingVoiceBlock", "nosGluttonySwallowVoice", "tohNeutralKillerHaunting",
                "hearImpostorsInVents", "impostersHearImpostersInvent",
                "impostorRadioEnabled", "impostorRadioOnlyMode", "commsSabotage",
                "voiceEffectEnabled", "deadOnly", "meetingGhostOnly", "hearThroughCameras",
                "wallsBlockAudio", "publicLobby_on", "publicLobby_title",
                "publicLobby_language", "publicLobby_mods"
            };
            releasedWireFields.UnionWith([
                "nosRokurokubiVoiceEffect", "nosBerserkerVoiceEffect",
                "nosCitrusVoiceEffect", "nosCitrusVoiceEffectStrength", "nosRainbowStarEcho", "nosFixerJammingLowpass",
                "snrJumboVoiceEffectStrength", "nosSizeVoiceEffectStrength",
                "nosRokurokubiVoiceEffectStrength", "nosBerserkerVoiceEffectStrength",
                "nosRainbowStarEchoStrength", "nosVoiceJammingEffectStrength",
                "nosMegaphoneEffectStrength", "nosBibiriEchoStrength"
            ]);
            Check("lobby wire: complete field set", true,
                releasedWireFields.SetEquals(document.RootElement.EnumerateObject()
                    .Select(property => property.Name)));
            Check("lobby wire: publicLobby_on", true,
                document.RootElement.TryGetProperty("publicLobby_on", out _));
            Check("lobby wire: jackalRadioEnabled", true,
                document.RootElement.TryGetProperty("jackalRadioEnabled", out _));
            Check("lobby wire: nosFixerJammingVoiceBlock", true,
                document.RootElement.TryGetProperty("nosFixerJammingVoiceBlock", out _));
            Check("lobby wire: released publicLobby_mods default", true,
                document.RootElement.GetProperty("publicLobby_mods").GetString() == "NONE");
        }
        Check("lobby wire: round trip", true,
            JsonSerializer.Deserialize<LobbySettings>(wire, LobbySettings.WireJsonOptions) == lobbySettings);
        Check("Uchu Gluttony lobby: legacy default and invalid mode are muted", true,
            JsonSerializer.Deserialize<LobbySettings>("{}", LobbySettings.WireJsonOptions)?.NosGluttonySwallowVoice == "mute" &&
            new LobbySettings { NosGluttonySwallowVoice = "invalid" }.Normalize().NosGluttonySwallowVoice == "mute");
        Check("Uchu Gluttony lobby: quiet mode round-trips", true,
            JsonSerializer.Deserialize<LobbySettings>(
                new LobbySettings { NosGluttonySwallowVoice = "quiet" }.ToWireJson(),
                LobbySettings.WireJsonOptions)?.NosGluttonySwallowVoice == "quiet");
        var importedMods = JsonSerializer.Deserialize<LobbySettings>(
            "{\"publicLobby_mods\":\"TOH4E\"}", LobbySettings.WireJsonOptions);
        Check("lobby wire: preserves imported publicLobby_mods", true,
            importedMods?.PublicLobbyMods == "TOH4E");

        var beforeRadioOnly = lobbySettings with
        {
            ImpostorRadioEnabled = false,
            HearImpostorsInVents = true,
            DeadOnly = true,
            MeetingGhostOnly = false,
            JackalRadioEnabled = true
        };
        var radioOnly = beforeRadioOnly.EnableImpostorRadioOnlyMode();
        Check("radio-only preset: enabled", true,
            radioOnly.ImpostorRadioOnlyMode && radioOnly.ImpostorRadioEnabled &&
            radioOnly.MeetingGhostOnly && !radioOnly.DeadOnly &&
            !radioOnly.HearImpostorsInVents && !radioOnly.JackalRadioEnabled);
        var editedRadioOnly = radioOnly with { Haunting = true };
        Check("radio-only preset: restore forced fields, retain free fields", true,
            editedRadioOnly.DisableImpostorRadioOnlyMode(beforeRadioOnly) ==
            (beforeRadioOnly with { Haunting = true }));

        Console.WriteLine(failures == 0
            ? "[PASS] 3.2.7 radio, voice effects, Airship fallback, listener-volume, vent, camera and wall policy"
            : $"[FAIL] 3.2.7 radio, NoS size, listener-volume, vent, camera and wall audio policy: {failures} cases failed");
        return failures == 0 ? 0 : 1;

        void Check(string name, bool expected, bool actual)
        {
            if (expected == actual) return;
            failures++;
            Console.Error.WriteLine($"[FAIL] {name}: expected={expected} actual={actual}");
        }

        void CheckGain(string name, double expected, double actual)
        {
            if (Math.Abs(expected - actual) < 0.0001d) return;
            failures++;
            Console.Error.WriteLine($"[FAIL] {name}: expected={expected:0.###} actual={actual:0.###}");
        }
    }

    private static bool ObsWriterMatchesReference(AmongUsState state,
        IReadOnlyDictionary<int, ObsPeerState> peers, bool localTalking, bool localUsingRadio)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            ObsOverlayWire.Write(writer, state, peers, localTalking, localUsingRadio);
        using var result = JsonDocument.Parse(buffer.WrittenMemory);
        return result.RootElement.GetRawText() ==
            ObsOverlayWire.Build(state, peers, localTalking, localUsingRadio).GetRawText();
    }

    private static Player WithDead(this Player source) => new()
    {
        IsImpostor = source.IsImpostor,
        IsDead = true,
        X = source.X,
        Y = source.Y
    };

    private static double MeasureFilteredRms(double frequency)
    {
        var filter = new VentMuffleSampleProvider(new TestSineSource(frequency)) { Enabled = true };
        var samples = new float[4_800];
        filter.Read(samples, 0, samples.Length);
        var steadySamples = samples.AsSpan(2_400);
        var energy = 0d;
        foreach (var sample in steadySamples) energy += sample * sample;
        return Math.Sqrt(energy / steadySamples.Length);
    }

    private static float[] CreateSizeEffectAudio(NosSizeVoiceEffect effect, double frequency = 440d)
    {
        var provider = new NosSizeVoiceSampleProvider(new TestSineSource(frequency));
        provider.SetEffect(effect);
        var samples = new float[24_000];
        provider.Read(samples, 0, samples.Length);
        return samples[9_600..];
    }

    private static double ToneAmplitude(float[] samples, double frequency)
    {
        var cosine = 0d;
        var sine = 0d;
        for (var i = 0; i < samples.Length; i++)
        {
            var phase = 2d * Math.PI * frequency * i / 48_000d;
            cosine += samples[i] * Math.Cos(phase);
            sine += samples[i] * Math.Sin(phase);
        }
        return Math.Sqrt(cosine * cosine + sine * sine) * 2d / samples.Length;
    }

    private static double Rms(float[] samples) =>
        Math.Sqrt(samples.Sum(value => (double)value * value) / samples.Length);

    private static double MeasureRadioFilteredRms(double frequency)
    {
        var filter = new RadioHighPassSampleProvider(new TestSineSource(frequency)) { Enabled = true };
        var samples = new float[4_800];
        filter.Read(samples, 0, samples.Length);
        var steadySamples = samples.AsSpan(2_400);
        var energy = 0d;
        foreach (var sample in steadySamples) energy += sample * sample;
        return Math.Sqrt(energy / steadySamples.Length);
    }

    private static double MeasureFixerFilteredRms(double frequency)
    {
        var filter = new FixerLowpassSampleProvider(new TestSineSource(frequency)) { Enabled = true };
        var samples = new float[4_800];
        filter.Read(samples, 0, samples.Length);
        return Rms(samples[2_400..]);
    }

    private static double MeasureGluttonyFilteredRms(double frequency)
    {
        var filter = new FixerLowpassSampleProvider(new TestSineSource(frequency), 450) { Enabled = true };
        var samples = new float[4_800];
        filter.Read(samples, 0, samples.Length);
        return Rms(samples[2_400..]);
    }

    private static double MeasureCameraFilteredRms(double frequency)
    {
        var filter = new CameraMuffleSampleProvider(new TestSineSource(frequency)) { Enabled = true };
        var samples = new float[4_800];
        filter.Read(samples, 0, samples.Length);
        var steadySamples = samples.AsSpan(2_400);
        var energy = 0d;
        foreach (var sample in steadySamples) energy += sample * sample;
        return Math.Sqrt(energy / steadySamples.Length);
    }

    private sealed class TestImpulseStereoSource : ISampleProvider
    {
        private bool sent;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            Array.Clear(buffer, offset, count);
            if (!sent && count > 0)
            {
                buffer[offset] = 1f;
                sent = true;
            }
            return count;
        }
    }

    private sealed class TestSineSource(double frequency) : ISampleProvider
    {
        private long position;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 1);

        public int Read(float[] buffer, int offset, int count)
        {
            for (var index = 0; index < count; index++)
            {
                buffer[offset + index] = 0.25f * (float)Math.Sin(2d * Math.PI * frequency * position++ / 48_000d);
            }
            return count;
        }
    }
}
