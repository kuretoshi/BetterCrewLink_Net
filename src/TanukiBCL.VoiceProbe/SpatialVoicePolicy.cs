using TanukiBCL.VoiceProbe.GameMemory;

namespace TanukiBCL.VoiceProbe;

internal sealed record SpatialVoiceSettings(
    double MaxDistance = 5.32d,
    bool SpatialAudio = true,
    bool SnrPushReverb = true,
    bool SnrBuskerReviveHideVoice = false,
    int SnrPushReverbStrength = 100,
    bool HearImpostorsInVents = false,
    bool ImpostorsHearImpostorsInVents = false,
    bool ImpostorRadioEnabled = false,
    bool ImpostorRadioOnlyMode = false,
    bool CommsSabotage = false,
    bool HearThroughCameras = false,
    bool WallsBlockAudio = false,
    bool Haunting = false,
    double GhostVolumeAsImpostor = 0.1d,
    double CrewVolumeAsGhost = 1d,
    bool DeadOnly = false,
    bool MeetingGhostOnly = false,
    bool NosVoicePositions = true,
    string NosGluttonySwallowVoice = "mute",
    bool NosFixerJammingVoiceBlock = true,
    bool NosFixerJammingLowpass = false,
    bool JackalRadioEnabled = false,
    bool JackalHaunting = false,
    bool JackalHearOutsideVents = false,
    bool JackalTalkInVents = false,
    bool SidekickHaunting = false,
    bool SidekickHearOutsideVents = false,
    bool SidekickTalkInVents = false,
    bool TohNeutralKillerHaunting = false,
    bool NosNeutralKillerHaunting = false,
    bool NosBuskerReviveHideVoice = false,
    bool VisionHearing = false,
    IReadOnlyDictionary<string, bool>? TohGhostRoles = null);

internal sealed record PeerVoiceMix(
    double Gain,
    double Pan,
    double Distance,
    string Reason,
    bool Muffled = false,
    bool RadioHighPass = false,
    bool RadioEcho = false,
    bool CameraMuffled = false,
    bool Reverb = false,
    int ReverbStrength = 100,
    bool FixerLowpass = false,
    bool GluttonyLowpass = false,
    RokuroBodyMix? RokuroBody = null)
{
    public double EffectiveGain => Math.Max(Gain, RokuroBody?.Gain ?? 0);
    public bool Audible => EffectiveGain > 0.0001d;
}

internal static class SpatialVoicePolicy
{
    private const double ReferenceDistance = 0.1d;

    public static PeerVoiceMix Calculate(
        AmongUsState state,
        Player me,
        Player other,
        SpatialVoiceSettings settings,
        bool otherUsingImpostorRadio = false,
        bool nosJackalRadioHearable = false,
        bool airshipSpawnFallback = false,
        bool rokuroBodyOrigin = false)
    {
        var voiceMe = SNRVoicePlayer(state, me);
        var voiceOther = SNRVoicePlayer(state, other);
        var swallowed = IsGluttonySwallowed(state, other);
        var mix = CalculateCore(state, voiceMe, voiceOther, settings, otherUsingImpostorRadio,
            nosJackalRadioHearable, airshipSpawnFallback, rokuroBodyOrigin);
        if (state.Mod == AmongUsModType.NebulaOnTheShip && state.GameState is GameState.Tasks or GameState.Discussion && state.NosLimitSpeechMuted.Contains(other.Id))
            return mix with { Gain = 0d, Reason = "limit-speech" };
        var jamming = VoiceJammingPolicy.For(state, other.Id);
        if (jamming?.Muted == true) return mix with { Gain = 0d, Reason = "voice-jamminger" };
        if (mix.Audible && state.Mod == AmongUsModType.NebulaOnTheShip && state.GameState == GameState.Tasks &&
            !other.IsDead && !other.Disconnected && !other.IsDummy && state.NosKites.Contains(other.Id) &&
            state.NosAddonIds.Contains("tanuki.bcl.roles", StringComparer.Ordinal))
            mix = mix with { Gain = mix.Gain * 0.45d, RadioEcho = true, Reverb = true, ReverbStrength = 35 };
        var heroLowpass = state.Mod == AmongUsModType.NebulaOnTheShip && state.GameState == GameState.Tasks &&
            !other.IsDead && !other.Disconnected && !other.IsDummy &&
            state.NosHeroTransforms.Any(hero => hero.PlayerId == other.Id && hero.IsValid && hero.Lowpass) &&
            state.NosAddonIds.Contains("tanuki.bcl.roles", StringComparer.Ordinal);
        if (jamming?.Lowpass == true || heroLowpass)
            mix = mix with { FixerLowpass = true, Muffled = false, CameraMuffled = false };
        if (mix.Audible && voiceOther != other && !state.AirshipMeetingByOutfit)
            mix = mix with { Reverb = settings.SnrPushReverb, ReverbStrength = settings.SnrPushReverbStrength };
        mix = mix.Audible && state.Mod == AmongUsModType.NebulaOnTheShip &&
            settings.NosFixerJammingLowpass && !settings.NosFixerJammingVoiceBlock &&
            (me.NosPlayer?.IsJammed == true || other.NosPlayer?.IsJammed == true)
            ? mix with { FixerLowpass = true, Muffled = false, CameraMuffled = false }
            : mix;
        return swallowed && settings.NosGluttonySwallowVoice == "quiet"
            ? mix with { Gain = mix.Gain * 0.1d, GluttonyLowpass = true }
            : mix;
    }

    internal static bool IsGluttonySwallowed(AmongUsState state, Player other) =>
        state.Mod == AmongUsModType.NebulaOnTheShip &&
        state.GameState == GameState.Tasks &&
        state.NosAddonIds.Contains("UchuAddon", StringComparer.Ordinal) &&
        !other.IsDead && !other.Disconnected && !other.IsDummy &&
        other.NosPlayer is { AddonData: 100 };

    private static Player SNRVoicePlayer(AmongUsState state, Player player)
    {
        if (state.Mod != AmongUsModType.SuperNewRoles || state.GameState != GameState.Tasks ||
            !player.SnrPushedFalling || !player.IsDead || player.Disconnected || player.IsDummy)
            return player;
        var voice = player.CopyForVoice();
        voice.IsDead = false;
        if (player.SnrPushOrigin is { } origin)
        {
            voice.X = origin.X;
            voice.Y = origin.Y;
        }
        return voice;
    }

    private static PeerVoiceMix CalculateCore(
        AmongUsState state,
        Player me,
        Player other,
        SpatialVoiceSettings settings,
        bool otherUsingImpostorRadio,
        bool nosJackalRadioHearable,
        bool airshipSpawnFallback, bool rokuroBodyOrigin)
    {
        var isNos = state.Mod == AmongUsModType.NebulaOnTheShip;
        var isSnr = state.Mod == AmongUsModType.SuperNewRoles;
        var isToh = state.Mod == AmongUsModType.TownOfHostForE;
        var meImpostor = IsImpostor(state, me);
        if (state.GameState == GameState.Tasks && meImpostor &&
            (isSnr && settings.SnrBuskerReviveHideVoice && other.SnrRole is
                { RoleName: "Busker" } &&
                other.SnrRole.BuskerPseudocideActive == true ||
             isNos && settings.NosBuskerReviveHideVoice && other.NosRole is
                { RoleName: "busker" } &&
                other.NosIsPseudocide == true))
            return Muted(0d, 0d, "busker-revive-hidden-from-impostor");
        var meJackal = isSnr && me.SnrRole?.IsJackal == true;
        var meSidekick = isSnr && me.SnrRole?.IsSidekick == true;
        var meJackalTeam = meJackal || meSidekick;
        var otherJackalTeam = isSnr && other.SnrRole?.IsJackalTeam == true;
        var snrKillerHearingGhosts = isSnr && settings.JackalHaunting &&
            me.SnrRole?.IsNeutralKiller == true;
        var tohHearingGhosts = isToh && me.TohRole is { } role &&
            (role.CustomRoleType == "Impostor"
                ? meImpostor && settings.Haunting
                : role.CustomRoleType is "Neutral" or "Animals" && role.IsKiller == true &&
                  (settings.TohGhostRoles?.GetValueOrDefault(role.RoleName ?? "") ??
                   settings.TohNeutralKillerHaunting));
        var nosHearingGhosts = isNos && settings.NosNeutralKillerHaunting &&
            me.NosPlayer is { IsNeutral: true, IsKiller: true, IsImpostor: false };
        var canHearGhosts = isToh ? tohHearingGhosts : meJackal ? snrKillerHearingGhosts
            : meSidekick ? settings.SidekickHaunting
            : tohHearingGhosts || nosHearingGhosts || snrKillerHearingGhosts ||
              meImpostor && settings.Haunting;
        var airshipMeetingFallback = state.Map == MapType.Airship && state.AirshipMeetingByOutfit;
        var postMeetingSpawnFallback = state.Map == MapType.Airship &&
            state.GameState == GameState.Tasks && airshipSpawnFallback;
        var (meX, meY) = ResolveNosPosition(state, me, local: true);
        var (otherX, otherY) = rokuroBodyOrigin ? (other.X, other.Y) : ResolveNosPosition(state, other,
            local: false);
        var ear = NosWallEarState.For(state, me);
        if (ear != null) { meX = ear.X; meY = ear.Y; }
        var maxDistance = ear?.Range ?? (ResolveMaxDistance(state, me, settings) +
            (me.IsDead ? 0d : NosMegaphoneVoice.PortableExtraRange(state, other)));
        var deltaX = otherX - meX;
        var deltaY = otherY - meY;
        var distance = Math.Sqrt(deltaX * deltaX + deltaY * deltaY);
        var pan = CalculatePan(deltaX, settings.SpatialAudio, maxDistance);

        // NoS keeps the victim audible to its swallower and hides it from other listeners.
        // Preserve that range even for radio/megaphone; never blanket-mute the swallower.
        if (settings.NosGluttonySwallowVoice == "mute" && IsGluttonySwallowed(state, other) && distance > maxDistance)
            return Muted(pan, distance, "nos-gluttony-swallowed");

        if (other.Disconnected || other.IsDummy)
        {
            return Muted(pan, distance, other.IsDummy ? "dummy" : "disconnected");
        }

        if (isNos && settings.NosFixerJammingVoiceBlock &&
            (me.NosPlayer?.IsJammed == true || other.NosPlayer?.IsJammed == true))
        {
            return Muted(pan, distance, "nos-fixer-jamming");
        }

        if (settings.DeadOnly && (!me.IsDead || !other.IsDead))
        {
            return Muted(0, distance, "dead-only");
        }
        if (ear == null && NosMegaphoneVoice.Charging(state, other) is { } megaphone && !me.IsDead && !settings.DeadOnly)
        {
            if (settings.CommsSabotage && state.CommsSabotaged && !meImpostor)
                return Muted(pan, distance, "comms-sabotage");
            return new PeerVoiceMix(NosMegaphoneVoice.Gain(megaphone.Range, deltaX, deltaY),
                CalculatePan(deltaX, settings.SpatialAudio, megaphone.Range), distance, "nos-megaphone");
        }
        // Released spatialAudio.ts centers the panner before its range check
        // in dead-only mode, making eligible ghost-to-ghost speech room-wide.
        var deadOnlyGhostConversation = settings.DeadOnly && me.IsDead && other.IsDead;

        switch (state.GameState)
        {
            case GameState.Menu:
            case GameState.Unknown:
                return Muted(pan, distance, "not-in-game");

            case GameState.Lobby:
                // The released renderer keeps the ordinary PannerNode distance
                // limit and position in the lobby; only walls/cameras/vent
                // effects are task-specific.
                if (deadOnlyGhostConversation)
                    return new PeerVoiceMix(1d, 0d, distance, "dead-only-ghost");
                if (distance > maxDistance)
                    return Muted(pan, distance, "out-of-range");
                return ApplyListenerVolume(new PeerVoiceMix(
                    settings.SpatialAudio ? LinearDistanceGain(distance, maxDistance) : 1d,
                    pan, distance, "lobby"), me, other, settings);

            case GameState.Discussion:
        if (otherUsingImpostorRadio)
        {
            return CanHearRadio(state, me, other, settings, nosJackalRadioHearable, isSnr)
                ? ApplyListenerVolume(new PeerVoiceMix(1d, 0d, distance, "impostor-radio",
                    RadioHighPass: true, RadioEcho: true), me, other, settings)
                        : Muted(0, distance, "radio-private");
                }
                return !me.IsDead && other.IsDead
                    ? Muted(0, distance, "living-cannot-hear-ghost")
                    : ApplyListenerVolume(new PeerVoiceMix(1d, 0d, distance, "meeting"), me, other, settings);

            case GameState.Tasks:
                break;
        }

        // The released Airship fallback always hides ghosts from living players
        // during a meeting, even when haunting would otherwise enable them.
        if (airshipMeetingFallback && !me.IsDead && other.IsDead)
            return Muted(0d, distance, "airship-meeting-ghost");

        // During the post-meeting spawn window upstream still applies wall
        // occlusion before its usual distance bypass (including for radio).
        if (ear == null && postMeetingSpawnFallback && settings.WallsBlockAudio && !me.IsDead &&
            WallCollision.Intersects(new Player { X = meX, Y = meY },
                new Player { X = otherX, Y = otherY }, state.Map, state.ClosedDoors))
            return Muted(pan, distance, "airship-spawn-wall");

        if (otherUsingImpostorRadio && !deadOnlyGhostConversation)
        {
            return CanHearRadio(state, me, other, settings, nosJackalRadioHearable, isSnr)
                ? ApplyListenerVolume(CreateTaskRadioMix(me, other, distance), me, other, settings)
                : Muted(0, distance, "radio-private");
        }

        var radioOnlyGhostHearing = settings.ImpostorRadioOnlyMode &&
            !me.IsDead && other.IsDead && canHearGhosts;
        if (settings.MeetingGhostOnly && !radioOnlyGhostHearing)
        {
            return Muted(pan, distance, "meeting-ghost-only");
        }

        if (settings.ImpostorRadioOnlyMode && !me.IsDead && !radioOnlyGhostHearing)
        {
            return Muted(pan, distance, "radio-only");
        }

        if (settings.CommsSabotage && state.CommsSabotaged && !me.IsDead && !meImpostor)
        {
            return Muted(pan, distance, "comms-sabotage");
        }

        var canHearVented = (meJackalTeam || otherJackalTeam) && me.InVent
            ? meJackalTeam && otherJackalTeam &&
              (meSidekick || other.SnrRole?.IsSidekick == true
                  ? settings.SidekickTalkInVents : settings.JackalTalkInVents)
            : settings.HearImpostorsInVents ||
              settings.ImpostorsHearImpostorsInVents && me.InVent;
        if (other.InVent && !canHearVented)
        {
            return Muted(pan, distance, "peer-in-vent");
        }

        var baseGain = 1d;
        var ghostReverb = false;
        if (!me.IsDead && other.IsDead)
        {
            if (!canHearGhosts)
            {
                return Muted(pan, distance, "living-cannot-hear-ghost");
            }

            baseGain *= settings.GhostVolumeAsImpostor;
            ghostReverb = true;
        }

        if (meJackalTeam && me.InVent && !other.InVent &&
            !(meJackal ? settings.JackalHearOutsideVents : settings.SidekickHearOutsideVents))
            return Muted(pan, distance, "snr-vent-private");

        if (deadOnlyGhostConversation)
            return new PeerVoiceMix(1d, 0d, distance, "dead-only-ghost");

        // When the speaker is outside proximity, v3.2.7 can hear them from the
        // selected camera instead. Camera reception uses that camera's position
        // for both attenuation and panning.
        var cameraMuffle = false;
        if (ear == null && !airshipMeetingFallback && !(postMeetingSpawnFallback && !me.IsDead) &&
            distance > maxDistance && settings.HearThroughCameras &&
            state.CurrentCamera != CameraLocation.None &&
            CameraGeometry.TryRelativePosition(state.Map, state.CurrentCamera,
                new Player { X = otherX, Y = otherY },
                out var cameraDeltaX, out var cameraDeltaY))
        {
            var cameraDistance = Math.Sqrt(cameraDeltaX * cameraDeltaX + cameraDeltaY * cameraDeltaY);
            if (cameraDistance <= maxDistance)
            {
                deltaX = cameraDeltaX;
                distance = cameraDistance;
                pan = CalculatePan(deltaX, settings.SpatialAudio, maxDistance);
                cameraMuffle = true;
            }
        }

        // v3.2.7 applies a 2 kHz low-pass to living vent audio, or a 2.3 kHz
        // low-pass to camera audio. Only an otherwise-unmodified gain is reduced.
        var ventMuffle = (me.InVent && !me.IsDead) || (other.InVent && !other.IsDead);
        if ((ventMuffle || cameraMuffle) && Math.Abs(baseGain - 1d) < 0.0001d)
        {
            baseGain = cameraMuffle ? 0.8d : 0.5d;
        }

        if (airshipMeetingFallback || postMeetingSpawnFallback && !me.IsDead)
        {
            // The meeting fallback skips distance and ordinary walls; the
            // post-meeting spawn window skips distance after the wall check above.
            return ApplyListenerVolume(new PeerVoiceMix(baseGain, 0d, distance,
                airshipMeetingFallback ? "airship-meeting-fallback" : "airship-spawn-fallback",
                Muffled: ventMuffle, Reverb: ghostReverb), me, other, settings);
        }

        if (distance > maxDistance ||
            (settings.SpatialAudio && LinearDistanceGain(distance, maxDistance) <= 0))
        {
            return Muted(pan, distance, "out-of-range");
        }
        // 3.2.7 checks the proximity limit before centering the PannerNode.
        // Turning spatial audio off therefore keeps the range/wall rules but
        // removes both stereo placement and distance attenuation inside range.
        var distanceGain = settings.SpatialAudio ? LinearDistanceGain(distance, maxDistance) : 1d;

        if (ear == null && !cameraMuffle && settings.WallsBlockAudio && !me.IsDead &&
            WallCollision.Intersects(new Player { X = meX, Y = meY },
                new Player { X = otherX, Y = otherY }, state.Map, state.ClosedDoors))
        {
            return Muted(pan, distance, "wall-blocked");
        }

        return ApplyListenerVolume(new PeerVoiceMix(baseGain * distanceGain, pan, distance,
            cameraMuffle ? "camera" : "proximity", Muffled: ventMuffle && !cameraMuffle,
            CameraMuffled: cameraMuffle, Reverb: ghostReverb), me, other, settings);
    }

    private static PeerVoiceMix ApplyListenerVolume(PeerVoiceMix mix, Player me, Player other,
        SpatialVoiceSettings settings) =>
        me.IsDead && !other.IsDead
            ? mix with { Gain = mix.Gain * settings.CrewVolumeAsGhost }
            : mix;

    private static double LinearDistanceGain(double distance, double maxDistance)
    {
        if (maxDistance <= ReferenceDistance || distance >= maxDistance)
        {
            return distance <= ReferenceDistance ? 1d : 0d;
        }

        if (distance <= ReferenceDistance)
        {
            return 1d;
        }

        // Web Audio PannerNode: distanceModel=linear, refDistance=0.1, rolloffFactor=1.
        return Math.Clamp(1d - (distance - ReferenceDistance) / (maxDistance - ReferenceDistance), 0d, 1d);
    }

    private static double ResolveMaxDistance(AmongUsState state, Player me, SpatialVoiceSettings settings)
    {
        // NoS neutral roles can have a wide sight radius, but use the lobby voice range.
        var nosNeutral = state.Mod == AmongUsModType.NebulaOnTheShip &&
            (me.NosPlayer?.IsNeutral == true || me.IsThirdParty);
        var maxDistance = settings.VisionHearing && !nosNeutral && !IsImpostor(state, me)
            ? state.LightRadius + 0.5d : settings.MaxDistance;
        if (!double.IsFinite(maxDistance) || maxDistance <= 0.6d) return 1d;
        return maxDistance;
    }

    private static (double X, double Y) ResolveNosPosition(AmongUsState state, Player player, bool local)
    {
        if (state.Mod != AmongUsModType.NebulaOnTheShip) return (player.X, player.Y);
        var x = local ? state.NosLocalMicPosition?.X : player.NosPlayer?.SpeakerPositionX;
        var y = local ? state.NosLocalMicPosition?.Y : player.NosPlayer?.SpeakerPositionY;
        return x is double px && y is double py && double.IsFinite(px) && double.IsFinite(py)
            ? (px, py) : (player.X, player.Y);
    }

    private static double CalculatePan(double deltaX, bool spatialAudio, double maxDistance) =>
        spatialAudio && maxDistance > 0d
            ? Math.Clamp(deltaX / maxDistance, -1d, 1d)
            : 0d;

    private static bool CanHearRadio(AmongUsState state, Player me, Player other, SpatialVoiceSettings settings,
        bool nosJackalRadioHearable, bool isSnr) =>
        state.Mod == AmongUsModType.NebulaOnTheShip ? nosJackalRadioHearable :
        CanHearImpostorRadio(state, me, other, settings) ||
        CanHearJackalRadioAsGhost(me, other, settings) ||
        CanHearSnrJackalRadio(me, other, settings, isSnr);

    // 3.2.12: ghosts hear a living non-impostor's radio (SNR/NoS jackal) like impostor radio.
    internal static bool CanHearJackalRadioAsGhost(Player me, Player other, SpatialVoiceSettings settings) =>
        settings.JackalRadioEnabled && !settings.ImpostorRadioOnlyMode &&
        me.IsDead && !other.IsDead && !other.IsImpostor;

    private static bool CanHearImpostorRadio(AmongUsState state, Player me, Player other, SpatialVoiceSettings settings) =>
        (settings.ImpostorRadioEnabled || settings.ImpostorRadioOnlyMode) &&
        IsImpostor(state, other) && !other.IsDead &&
        ((IsImpostor(state, me) && !me.IsDead) || me.IsDead);

    private static bool IsImpostor(AmongUsState state, Player player) =>
        state.Mod == AmongUsModType.TownOfHostForE
            ? TohRoleCatalog.IsImpostor(player) : player.IsImpostor;

    private static bool CanHearSnrJackalRadio(Player me, Player other,
        SpatialVoiceSettings settings, bool isSnr) =>
        isSnr && settings.JackalRadioEnabled && !settings.ImpostorRadioOnlyMode &&
        !me.IsDead && !other.IsDead && me.SnrRole?.IsJackalTeam == true &&
        other.SnrRole?.IsJackalTeam == true;

    private static PeerVoiceMix CreateTaskRadioMix(Player me, Player other, double distance)
    {
        // In v3.2.7 the vent muffle is applied after radio selection, replacing
        // the radio high-pass while leaving its echo connected.
        var ventMuffle = (me.InVent && !me.IsDead) || (other.InVent && !other.IsDead);
        return new PeerVoiceMix(ventMuffle ? 0.5d : 1d, 0d, distance, "impostor-radio",
            Muffled: ventMuffle, RadioHighPass: !ventMuffle, RadioEcho: true);
    }

    private static PeerVoiceMix Muted(double pan, double distance, string reason) => new(0d, pan, distance, reason);
}
