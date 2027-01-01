using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using TanukiBCL.VoiceProbe.GameMemory;

namespace TanukiBCL.VoiceProbe.GameMemory;

public sealed class AmongUsMemoryReaderService : IDisposable
{
    private const int ProcessVmRead = 0x0010;
    private const int ProcessQueryInformation = 0x0400;
    private const uint MemCommit = 0x1000;
    private const uint PageNoAccess = 0x01;
    private const uint PageGuard = 0x100;
    private const string BaseUrl = "https://raw.githubusercontent.com/OhMyGuus/BetterCrewlink-Offsets/main";
    private const string FallbackBaseUrl = "https://cdn.jsdelivr.net/gh/OhMyGuus/BetterCrewlink-Offsets@main";

    private static readonly HttpClient HttpClient = new();
    private readonly object syncRoot = new();
    private CancellationTokenSource? cancellationTokenSource;
    private Task? monitorTask;
    private ReaderContext? context;
    private AmongUsProcessInfo? processInfo;
    private GameState oldGameState = GameState.Unknown;
    private int lastStateLobbyCodeInt = -1;
    private string lastErrorMessage = string.Empty;
    private DateTimeOffset lastErrorAt = DateTimeOffset.MinValue;
    private int menuUpdateTimer = 20;
    private long lastPlayerPtr;
    private string gameCode = "MENU";
    private string currentServer = string.Empty;
    private AmongUsModType currentMod = AmongUsModType.None;
    private DateTimeOffset nextModCheck = DateTimeOffset.MinValue;
    private readonly NosSnapshotReader nosReader = new();
    private readonly NosLiveRoleReader nosRoleReader = new();
    private DateTimeOffset nextNosAddonCheck;
    private List<string> nosAddonIds = [];
    private readonly NosPaletteReader nosPaletteReader = new();
    private int nosRound;
    private readonly SnrLiveRoleReader snrReader = new();
    private readonly SnrPushTracker snrPush = new();
    private readonly Dictionary<int, VoicePosition> snrVoiceOrigins = [];
    private int snrRound;
    private readonly TohLiveRoleReader tohReader = new();
    private int tohRound;

    public event EventHandler<AmongUsState>? StateChanged;
    public event EventHandler<string>? Error;
    public event EventHandler<string>? DiagnosticChanged;

    public void SetProcess(AmongUsProcessInfo? nextProcessInfo)
    {
        lock (syncRoot)
        {
            processInfo = nextProcessInfo;
            context?.Dispose();
            context = null;
            oldGameState = GameState.Unknown;
            lastStateLobbyCodeInt = -1;
            menuUpdateTimer = 20;
            lastPlayerPtr = 0;
            gameCode = "MENU";
            currentServer = string.Empty;
            currentMod = nextProcessInfo?.InstalledMod.Id ?? AmongUsModType.None;
            nextModCheck = DateTimeOffset.UtcNow.AddSeconds(2);
            nosReader.Reset();
            NosAddonLink.Shared.Dispose();
            nosRoleReader.Reset();
            nextNosAddonCheck = default;
            nosAddonIds = [];
            nosPaletteReader.Reset();
            nosRound = 0;
            snrReader.Reset();
            snrPush.Reset();
            snrVoiceOrigins.Clear();
            snrRound = 0;
            tohReader.Reset();
            tohRound = 0;
        }

        if (nextProcessInfo is null)
        {
            StateChanged?.Invoke(this, new AmongUsState { GameState = GameState.Menu, LobbyCode = "MENU" });
        }
    }

    public void Start()
    {
        if (monitorTask is { IsCompleted: false })
        {
            return;
        }

        cancellationTokenSource = new CancellationTokenSource();
        monitorTask = MonitorAsync(cancellationTokenSource.Token);
    }

    public void Stop()
    {
        cancellationTokenSource?.Cancel();
        NosAddonLink.Shared.Dispose();
    }

    public void Dispose()
    {
        Stop();
        context?.Dispose();
        snrPush.Dispose();
        cancellationTokenSource?.Dispose();
    }

    private async Task MonitorAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var state = await TryReadStateAsync(cancellationToken);
                if (state is not null &&
                    (state.GameState != GameState.Menu || state.OldGameState != GameState.Menu))
                {
                    StateChanged?.Invoke(this, state);
                }
            }
            catch (Exception ex)
            {
                ReportError(ex.Message);
                ReportDiagnostic($"read error: {ex.Message}");
            }

            try
            {
                await timer.WaitForNextTickAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<AmongUsState?> TryReadStateAsync(CancellationToken cancellationToken)
    {
        AmongUsProcessInfo? currentProcess;
        ReaderContext? currentContext;

        lock (syncRoot)
        {
            currentProcess = processInfo;
            currentContext = context;
        }

        if (currentProcess is null)
        {
            return null;
        }

        var mod = RefreshInstalledMod(currentProcess);
        if (mod != AmongUsModType.NebulaOnTheShip)
        {
            nosAddonIds = [];
            nextNosAddonCheck = default;
        }

        if (currentContext is null)
        {
            try
            {
                currentContext = await InitializeContextAsync(currentProcess, cancellationToken);
            }
            catch (Exception ex)
            {
                ReportError($"Among Us offset 初期化待機中: {ex.Message}");
                ReportDiagnostic($"offset init: {ex.Message}");
                return null;
            }

            lock (syncRoot)
            {
                context = currentContext;
            }
        }

        var previousGameState = oldGameState;
        var previousLobbyCodeInt = lastStateLobbyCodeInt;
        currentContext.LoadPlayerColors();

        var meetingHudState = ReadMeetingState(currentContext);
        var innerNetClient = currentContext.ReadPointer(currentContext.GameAssemblyBase, currentContext.Offsets.InnerNetClientBase);
        if (!currentContext.IsReadableAddress(innerNetClient, 4))
        {
            NosAddonLink.Shared.Dispose();
            ReportDiagnostic($"waiting for readable InnerNetClient: 0x{innerNetClient:X}");
            return new AmongUsState { Mod = mod, GameState = GameState.Menu,
                OldGameState = previousGameState, LobbyCode = "MENU" };
        }

        var rawGameState = currentContext.ReadInt32(innerNetClient + currentContext.Offsets.InnerNetClientGameState);
        var gameState = rawGameState switch
        {
            0 => GameState.Menu,
            1 or 3 => GameState.Lobby,
            _ => meetingHudState < 4 ? GameState.Discussion : GameState.Tasks
        };

        var lobbyCodeInt = gameState == GameState.Menu
            ? -1
            : currentContext.ReadInt32(innerNetClient + currentContext.Offsets.InnerNetClientGameId);
        gameCode = gameState == GameState.Menu
            ? string.Empty
            : lobbyCodeInt == previousLobbyCodeInt
                ? gameCode
                : GameCodeCodec.IntToGameCode(lobbyCodeInt);
        var isLocalGameCandidate = lobbyCodeInt == 32;
        var hostId = currentContext.ReadUInt32(innerNetClient + currentContext.Offsets.InnerNetClientHostId);
        var clientId = currentContext.ReadUInt32(innerNetClient + currentContext.Offsets.InnerNetClientClientId);

        var allPlayersPtr = currentContext.ReadPointer(currentContext.GameAssemblyBase, currentContext.Offsets.AllPlayersPtr);
        var allPlayers = currentContext.IsReadableAddress(allPlayersPtr, 4)
            ? currentContext.ReadPointer(allPlayersPtr, currentContext.Offsets.AllPlayers)
            : 0;
        var playerCount = currentContext.IsReadableAddress(allPlayersPtr, 4)
            ? currentContext.ReadInt32(allPlayersPtr, currentContext.Offsets.PlayerCount)
            : 0;
        var players = new List<Player>();
        Player? localPlayer = null;
        var map = MapType.Unknown;
        var maxPlayers = 10;

        if (currentServer.Length == 0 ||
            (previousGameState != gameState &&
             (previousGameState == GameState.Menu || previousGameState == GameState.Unknown)))
        {
            currentServer = currentContext.ReadCurrentServer();
        }

        if (gameState != GameState.Menu && playerCount != 0)
        {
            players = ReadPlayers(currentContext, allPlayers, Math.Min(playerCount, 40), unchecked((int)clientId), gameState);
            if (isLocalGameCandidate &&
                GameCodeCodec.LocalHostCode(unchecked((int)hostId), players) is { } localHostCode)
            {
                gameCode = localHostCode;
            }

            foreach (var player in players)
            {
                if (player.IsLocal)
                {
                    localPlayer = player;
                }
            }

            if (string.IsNullOrWhiteSpace(gameCode) && isLocalGameCandidate && localPlayer is not null)
            {
                gameCode = (localPlayer.NameHash % 99999).ToString();
            }

            (map, maxPlayers) = currentContext.ReadGameOptions();
        }

        if (previousGameState == GameState.Menu &&
            gameState == GameState.Lobby &&
            menuUpdateTimer > 0 &&
            string.IsNullOrWhiteSpace(gameCode) &&
            !isLocalGameCandidate &&
            playerCount == 0)
        {
            gameState = GameState.Menu;
            menuUpdateTimer--;
        }
        else
        {
            menuUpdateTimer = 20;
            lastPlayerPtr = allPlayers;
        }

        var lobbyCode = gameState != GameState.Menu ? gameCode : "MENU";
        lobbyCode = string.IsNullOrWhiteSpace(lobbyCode) ? "MENU" : lobbyCode;

        NosSnapshot? nos = null;
        if (mod == AmongUsModType.NebulaOnTheShip && DateTimeOffset.UtcNow >= nextNosAddonCheck)
        {
            nosAddonIds = NosAddonDetector.Read(Path.GetDirectoryName(currentProcess.ProcessPath));
            nextNosAddonCheck = DateTimeOffset.UtcNow.AddSeconds(30);
        }
        var nosPointerSize = currentContext.Is64Bit ? 8 : 4;
        var nosLobbyColors = mod == AmongUsModType.NebulaOnTheShip && gameState == GameState.Lobby
            ? nosPaletteReader.Update(currentProcess.ProcessId, nosPointerSize,
                currentContext.ReadBytes) : null;
        if (mod != AmongUsModType.NebulaOnTheShip || gameState == GameState.Menu) nosPaletteReader.Reset();
        foreach (var player in players)
            player.NosLobbyColor = !player.Disconnected && nosLobbyColors is not null &&
                player.Id >= 0 && player.Id < nosLobbyColors.Length ? nosLobbyColors[player.Id] : null;
        // 3.2.12 also reads the snapshot in the lobby so NoS skins, hats, visors and colors show there.
        if (mod == AmongUsModType.NebulaOnTheShip &&
            gameState is GameState.Tasks or GameState.Discussion or GameState.Lobby)
        {
            var nosInGame = gameState != GameState.Lobby;
            if (nosInGame && previousGameState is GameState.Menu or GameState.Lobby or GameState.Unknown)
                nosRound++;
            nos = nosReader.Update(currentProcess.ProcessId,
                $"{lobbyCode}:{nosRound}:{(nosInGame ? "game" : "lobby")}",
                nosPointerSize, currentContext.ReadBytes);
            foreach (var player in players)
            {
                var published = !player.Disconnected && nos?.Players.TryGetValue(player.Id, out var data) == true
                    ? data : null;
                player.NosPlayer = published;
                // The vanilla role is only a substitute and is not authoritative for NoS.
                player.IsImpostor = published?.IsImpostor ?? false;
                player.IsThirdParty = published?.IsNeutral ?? false;
                if (published is not null) player.AppearanceName = published.Name;
            }
        }
        else if (mod != AmongUsModType.NebulaOnTheShip || gameState == GameState.Menu)
        {
            nosReader.Reset();
            NosAddonLink.Shared.Dispose();
        }
        if (mod == AmongUsModType.NebulaOnTheShip && gameState is GameState.Tasks or GameState.Discussion)
        {
            var roles = nosRoleReader.Update(currentProcess.ProcessId, $"{lobbyCode}:{nosRound}",
                nosReader.SchemaVersion != 20261009, currentContext.ReadBytes);
            foreach (var player in players)
            {
                if (player.Disconnected || !roles.TryGetValue(player.Id, out var role)) continue;
                var bodyType = nosReader.SchemaVersion >= 20261009 ? player.NosPlayer?.BodyType : role.BodyType;
                player.NosRole = role with
                {
                    BodyType = bodyType,
                    IsBerserking = role.RoleName == "berserker" && bodyType.HasValue ? bodyType == 2 : null
                };
            }
        }
        else nosRoleReader.Reset();
        NosReadStatus? nosReadStatus = null;
        if (mod == AmongUsModType.NebulaOnTheShip)
        {
            var inGame = gameState is GameState.Tasks or GameState.Discussion;
            var missing = nos is null ? Array.Empty<int>() : players
                .Where(player => !player.Disconnected && !nos.Players.ContainsKey(player.Id))
                .Select(player => player.Id).ToArray();
            nosReadStatus = new NosReadStatus(inGame && (nos is null || missing.Length > 0),
                inGame && nos is not null && missing.Length > 0
                    ? $"NoSプレイヤーデータ未取得: PlayerId {string.Join(", ", missing)}"
                    : nosReader.Status,
                nosReader.SchemaVersion);
        }

        if (mod == AmongUsModType.SuperNewRoles &&
            gameState is GameState.Tasks or GameState.Discussion or GameState.Lobby)
        {
            if (gameState != GameState.Lobby && previousGameState is GameState.Menu or GameState.Lobby or GameState.Unknown)
                snrRound++;
            var snrRoles = snrReader.Update(currentProcess.ProcessId,
                $"{lobbyCode}:{snrRound}", currentContext.ReadBytes);
            var falling = gameState == GameState.Tasks
                ? snrPush.Update(currentProcess.ProcessId) : [];
            if (gameState != GameState.Tasks)
            {
                snrPush.Reset();
                snrVoiceOrigins.Clear();
            }
            foreach (var player in players)
            {
                ApplySnrPushState(player, falling);
                player.SnrRole = gameState != GameState.Lobby && !player.Disconnected && snrRoles.TryGetValue(player.Id, out var role)
                    ? role : null;
                player.IsThirdParty = player.SnrRole?.IsNeutral == true;
            }
            snrReader.ApplySecondaryCosmetics(players, currentContext.ReadBytes);
        }
        else if (mod != AmongUsModType.SuperNewRoles || gameState == GameState.Menu)
        {
            snrReader.Reset();
            snrPush.Reset();
            snrVoiceOrigins.Clear();
        }
        else
        {
            // A new lobby/round must not inherit a previous fall or voice origin.
            snrPush.Reset();
            snrVoiceOrigins.Clear();
        }

        if (mod == AmongUsModType.TownOfHostForE &&
            gameState is GameState.Lobby or GameState.Tasks or GameState.Discussion)
        {
            if (gameState is (GameState.Tasks or GameState.Discussion) &&
                previousGameState is (GameState.Menu or GameState.Lobby or GameState.Unknown))
                tohRound++;
            var roles = tohReader.Update(currentProcess.ProcessId,
                $"{lobbyCode}:{tohRound}", currentContext.ReadBytes);
            foreach (var player in players)
                player.TohRole = !player.Disconnected && roles.TryGetValue(player.Id, out var role)
                    ? role : null;
        }
        else tohReader.Reset();

        ReportDiagnostic(string.Join(" | ",
            $"raw={rawGameState}",
            $"state={gameState}",
            $"codeInt={lobbyCodeInt}",
            $"code={lobbyCode}",
            $"playersRaw={playerCount}",
            $"players={players.Count}",
            $"local={(localPlayer is null ? "none" : localPlayer.Name)}",
            $"client={clientId}",
            $"host={hostId}",
            mod == AmongUsModType.NebulaOnTheShip ? $"nos={nosReader.Status}" : string.Empty,
            mod == AmongUsModType.NebulaOnTheShip ? $"nosRole={nosRoleReader.Status}" : string.Empty,
            mod == AmongUsModType.SuperNewRoles ? $"snr={snrReader.Status}" : string.Empty,
            mod == AmongUsModType.TownOfHostForE ? $"toh={tohReader.Status}" : string.Empty,
            $"inner=0x{innerNetClient:X}",
            $"all=0x{allPlayers:X}"));

        var taskEnvironment = (!string.IsNullOrWhiteSpace(gameCode) || isLocalGameCandidate) && gameState == GameState.Tasks
            ? currentContext.ReadTaskEnvironment(map, localPlayer)
            : TaskEnvironment.Empty;

        var airshipMeetingByOutfit = AirshipMeetingRules.IsMeetingByOutfit(gameState, map, players);

        oldGameState = gameState;
        lastStateLobbyCodeInt = lobbyCodeInt;

        var tanukiAddonDetected = mod == AmongUsModType.NebulaOnTheShip &&
            nosAddonIds.Contains("tanuki.bcl.roles", StringComparer.Ordinal);

        bool linkActive = tanukiAddonDetected && gameState is GameState.Lobby or GameState.Tasks or GameState.Discussion;
        var linked = NosAddonLink.Shared.Update(linkActive ? currentProcess.ProcessId : 0,
            $"{lobbyCode}:{nosRound}:{(gameState == GameState.Lobby ? "lobby" : "game")}", nos?.AddonData,
            gameState == GameState.Lobby ? "lobby" : gameState == GameState.Discussion ? "meeting" : "tasks", localPlayer?.Id);
        var addonData = linked == null ? TanukiAddonData.Read(nos) : null;
        return new AmongUsState
        {
            GameExecutablePath = currentProcess.ProcessPath,
            Mod = mod,
            InstalledMod = mod,
            GameState = gameState,
            OldGameState = previousGameState,
            LobbyCodeInt = lobbyCodeInt,
            LobbyCode = lobbyCode,
            Players = players,
            PlayerColors = currentContext.PlayerColors.ToList(),
            HostId = unchecked((int)hostId),
            ClientId = unchecked((int)clientId),
            IsHost = hostId != 0 && hostId == clientId,
            CurrentServer = currentServer,
            MaxPlayers = maxPlayers,
            LightRadius = localPlayer?.LightRadius ?? 1d,
            Map = map,
            AirshipMeetingByOutfit = airshipMeetingByOutfit,
            OldMeetingHud = currentContext.Offsets.OldMeetingHud,
            SnrMeeting = mod == AmongUsModType.SuperNewRoles && gameState == GameState.Discussion
                ? snrReader.ReadMeeting(currentContext.ReadBytes) : null,
            NosReadStatus = nosReadStatus,
            RoleReaderStatus = mod switch
            {
                AmongUsModType.SuperNewRoles => snrReader.Status,
                AmongUsModType.TownOfHostForE => tohReader.Status,
                _ => null
            },
            NosRoleStatus = mod == AmongUsModType.NebulaOnTheShip ? nosRoleReader.Status : null,
            NosAddonIds = mod == AmongUsModType.NebulaOnTheShip ? nosAddonIds.ToList() : [],
            TohRoleCatalog = mod == AmongUsModType.TownOfHostForE
                ? tohReader.RoleCatalog.ToList() : [],
            NosLocalMicPosition = nos?.LocalMicPosition,
            NosLocalIsPseudocide = nos?.LocalIsPseudocide,
            NosLimitSpeechMuted = NosLimitSpeechState.Read(currentProcess.ProcessId, linkActive && gameState != GameState.Lobby, linked),
            NosInterviews = tanukiAddonDetected && gameState is GameState.Tasks or GameState.Discussion
                ? linked?.Read<NosInterviewState>("interviews") ?? NosVoiceRoleStateReader.ReadInterviews(currentProcess.ProcessId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) : [],
            NosBitCharacters = tanukiAddonDetected && gameState is GameState.Tasks or GameState.Discussion
                ? linked?.Read<NosBitCharacterState>("bits") ?? [] : [],
            NosKites = tanukiAddonDetected && gameState == GameState.Tasks ? linked?.Read<int>("kites") ?? [] : [],
            NosParrots = tanukiAddonDetected && gameState is GameState.Tasks or GameState.Discussion
                ? linked?.Read<NosParrotState>("parrots") ?? [] : [],
            NosWallEars = tanukiAddonDetected && gameState == GameState.Tasks
                ? linked?.Read<NosWallEarState>("ears") ?? NosVoiceRoleStateReader.ReadWallEars(currentProcess.ProcessId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) : [],
            NosVoiceJamming = tanukiAddonDetected && gameState == GameState.Discussion
                ? linked?.Read<NosVoiceJammingState>("jamming") ?? NosVoiceRoleStateReader.ReadVoiceJamming(currentProcess.ProcessId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) : [],
            NosHeroTransforms = tanukiAddonDetected && gameState == GameState.Tasks
                ? addonData?.Heroes ?? linked?.Read<NosHeroTransformState>("heroes") ?? NosVoiceRoleStateReader.ReadHeroTransforms(currentProcess.ProcessId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) : [],
            NosDyingVoices = tanukiAddonDetected && gameState is GameState.Tasks or GameState.Discussion
                ? linked?.Read<NosDyingVoiceState>("dying") ?? NosVoiceRoleStateReader.ReadDyingVoices(currentProcess.ProcessId,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) : [],
            NosRadios = nos?.Radios ?? [],
            NosMegaphones = tanukiAddonDetected && gameState == GameState.Tasks
                ? linked?.Read<NosMegaphoneState>("megaphones") ?? NosVoiceRoleStateReader.ReadMegaphones(currentProcess.ProcessId,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) : [],
            NosPortableMegaphones = tanukiAddonDetected && gameState == GameState.Tasks
                ? addonData?.Portable ?? linked?.Read<NosPortableMegaphoneState>("portable") ?? NosVoiceRoleStateReader.ReadPortable(currentProcess.ProcessId,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) : [],
            NosBibiriEchoes = tanukiAddonDetected &&
                gameState is GameState.Tasks or GameState.Discussion
                ? linked?.Read<NosBibiriEchoState>("echoes").Where(entry => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - entry.UnixMs <= 3000).ToList() ?? NosVoiceRoleStateReader.ReadBibiri(currentProcess.ProcessId,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) : [],
            CommsSabotaged = taskEnvironment.CommsSabotaged,
            CurrentCamera = taskEnvironment.CurrentCamera,
            ClosedDoors = taskEnvironment.ClosedDoors
        };
    }

    private void ApplySnrPushState(Player player, IReadOnlyList<int> falling)
    {
        player.SnrPushedFalling = !player.Disconnected && falling.Contains(player.Id);
        if (!player.SnrPushedFalling && !player.IsDead && !player.Disconnected)
            snrVoiceOrigins[player.Id] = new VoicePosition(player.X, player.Y);
        player.SnrPushOrigin = player.SnrPushedFalling && snrVoiceOrigins.TryGetValue(player.Id, out var origin)
            ? origin : null;
    }

    private AmongUsModType RefreshInstalledMod(AmongUsProcessInfo currentProcess)
    {
        lock (syncRoot)
        {
            if (DateTimeOffset.UtcNow < nextModCheck) return currentMod;
            nextModCheck = DateTimeOffset.UtcNow.AddSeconds(2);
        }

        try
        {
            using var process = Process.GetProcessById(currentProcess.ProcessId);
            var detected = global::TanukiBCL.VoiceProbe.GameProcessScanner.CreateProcessInfo(process).InstalledMod.Id;
            lock (syncRoot)
            {
                if (processInfo?.ProcessId == currentProcess.ProcessId) currentMod = detected;
                return currentMod;
            }
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
            System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            lock (syncRoot) return currentMod;
        }
    }

    private static List<Player> ReadPlayers(ReaderContext context, long allPlayers, int playerCount, int localClientId, GameState gameState)
    {
        var players = new List<Player>();
        if (allPlayers == 0 || playerCount <= 0)
        {
            return players;
        }

        var playerAddrPtr = allPlayers + context.Offsets.PlayerAddrPtr;

        for (var i = 0; i < playerCount; i++)
        {
            long playerDataAddress;
            try
            {
                var resolved = context.ResolveAddress(playerAddrPtr, context.Offsets.PlayerOffsets);
                playerDataAddress = resolved.Address + resolved.Last;
                playerAddrPtr += context.Is64Bit ? 8 : 4;
            }
            catch
            {
                continue;
            }

            if (playerDataAddress == 0 || gameState == GameState.Menu)
            {
                continue;
            }

            Player? player;
            try
            {
                player = ParsePlayer(context, playerDataAddress, localClientId);
            }
            catch
            {
                continue;
            }

            if (player is not null)
            {
                players.Add(player);
            }
        }

        return players;
    }

    private static Player? ParsePlayer(ReaderContext context, long playerDataAddress, int localClientId)
    {
        var buffer = context.ReadBytes(playerDataAddress, context.Offsets.PlayerBufferLength);
        var data = context.ParsePlayerStruct(buffer);

        if (context.Is64Bit)
        {
            data.ObjectPtr = context.ReadPointer(playerDataAddress + context.GetPlayerStructOffset("objectPtr"));
            data.OutfitsPtr = context.ReadPointer(playerDataAddress + context.GetPlayerStructOffset("outfitsPtr"));
            data.TaskPtr = context.ReadPointer(playerDataAddress + context.GetPlayerStructOffset("taskPtr"));
            data.RolePtr = context.ReadPointer(playerDataAddress + context.GetPlayerStructOffset("rolePtr"));
            var puidField = context.Offsets.PlayerStruct.FirstOrDefault(field => field.Name == "puid");
            if (puidField is not null)
            {
                data.PuidPtr = context.ReadPointer(playerDataAddress + puidField.Offset);
            }
        }

        if (data.ObjectPtr == 0)
        {
            return null;
        }

        var clientId = unchecked((int)context.ReadUInt32(data.ObjectPtr, context.Offsets.PlayerClientId));
        var isLocal = clientId == localClientId && data.Disconnected == 0;
        var positionOffsets = isLocal ? context.Offsets.PlayerLocalX : context.Offsets.PlayerRemoteX;
        var yOffsets = isLocal ? context.Offsets.PlayerLocalY : context.Offsets.PlayerRemoteY;

        var x = context.ReadFloat(data.ObjectPtr, positionOffsets);
        var y = context.ReadFloat(data.ObjectPtr, yOffsets);
        var currentOutfit = context.ReadUInt32(data.ObjectPtr, context.Offsets.PlayerCurrentOutfit);
        var isDummy = context.ReadByte(data.ObjectPtr, context.Offsets.PlayerIsDummy) > 0;
        var inVent = context.ReadByte(data.ObjectPtr, context.Offsets.PlayerInVent) > 0;
        var lightRadius = 1d;
        if (isLocal && context.Offsets.LightRadius.Length > 0)
        {
            try
            {
                var measured = context.ReadFloat(data.ObjectPtr, context.Offsets.LightRadius);
                if (float.IsFinite(measured)) lightRadius = measured;
            }
            catch (InvalidOperationException)
            {
                // A transient player object should not make the whole roster unreadable.
            }
        }

        var name = string.Empty;
        var color = unchecked((int)data.Color);
        var hatId = string.Empty;
        var skinId = string.Empty;
        var normalSkinId = string.Empty;
        var visorId = string.Empty;
        var currentName = string.Empty;
        var currentColor = -1;
        var currentHatId = string.Empty;
        var currentSkinId = string.Empty;
        var currentVisorId = string.Empty;
        var hasCurrentOutfit = false;

        if (data.OutfitsPtr != 0)
        {
            context.ReadDictionary(data.OutfitsPtr, 12, (keyAddress, valueAddress, index) =>
            {
                var key = context.ReadInt32(keyAddress);
                var value = context.ReadPointer(valueAddress);
                if (value == 0)
                {
                    return;
                }

                if (key == 0)
                {
                    var namePtr = context.ReadPointer(value, context.Offsets.PlayerOutfitName);
                    name = context.ReadString(namePtr, 1000);
                    var outfitColor = unchecked((int)context.ReadUInt32(value, context.Offsets.PlayerOutfitColorId));
                    var outfitHatId = context.ReadString(context.ReadPointer(value, context.Offsets.PlayerOutfitHatId));
                    var outfitSkinId = context.ReadString(context.ReadPointer(value, context.Offsets.PlayerOutfitSkinId));
                    var outfitVisorId = context.ReadString(context.ReadPointer(value, context.Offsets.PlayerOutfitVisorId));

                    color = outfitColor;
                    hatId = outfitHatId;
                    skinId = outfitSkinId;
                    visorId = outfitVisorId;
                    normalSkinId = outfitSkinId;
                }
                else if (currentOutfit is > 0 and <= 10 && key == currentOutfit)
                {
                    currentName = context.ReadString(context.ReadPointer(value, context.Offsets.PlayerOutfitName), 1000);
                    currentColor = unchecked((int)context.ReadUInt32(value, context.Offsets.PlayerOutfitColorId));
                    currentHatId = context.ReadString(context.ReadPointer(value, context.Offsets.PlayerOutfitHatId));
                    currentSkinId = context.ReadString(context.ReadPointer(value, context.Offsets.PlayerOutfitSkinId));
                    currentVisorId = context.ReadString(context.ReadPointer(value, context.Offsets.PlayerOutfitVisorId));
                    hasCurrentOutfit = true;
                }
            });
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            name = "unknown";
        }

        var roleTeam = data.RolePtr == 0 ? 0 : context.ReadUInt32(data.RolePtr, context.Offsets.PlayerRoleTeam);
        var cleanName = StripRichText(name);
        var appearanceName = string.IsNullOrWhiteSpace(currentName) ? cleanName : StripRichText(currentName);
        var appearanceColor = hasCurrentOutfit && currentColor >= 0 ? currentColor : color;
        var appearanceHat = hasCurrentOutfit ? currentHatId : hatId;
        var appearanceSkin = hasCurrentOutfit ? currentSkinId : skinId;
        var appearanceVisor = hasCurrentOutfit ? currentVisorId : visorId;
        var nameHash = HashCode(cleanName);
        var playerUid = context.ReadString(data.PuidPtr);

        return new Player
        {
            Id = unchecked((int)data.Id),
            NativeControlAddress = data.ObjectPtr,
            ClientId = clientId,
            Name = cleanName,
            PlayerUid = playerUid,
            NameHash = nameHash,
            PlayerConfigId = string.IsNullOrEmpty(playerUid) ? nameHash : HashCode(playerUid),
            ColorId = color,
            CurrentOutfit = unchecked((int)currentOutfit),
            AppearanceName = appearanceName,
            AppearanceColorId = appearanceColor,
            AppearanceHatId = appearanceHat,
            AppearanceSkinId = appearanceSkin,
            AppearanceVisorId = appearanceVisor,
            ShiftedColor = hasCurrentOutfit ? currentColor : -1,
            HatId = hatId,
            PetId = unchecked((int)data.Pet),
            SkinId = skinId,
            NormalSkinId = normalSkinId,
            VisorId = visorId,
            AppearanceId = $"{appearanceColor}|{appearanceHat}|{appearanceSkin}|{appearanceVisor}",
            Disconnected = data.Disconnected != 0,
            IsImpostor = roleTeam == 1,
            RoleTeam = roleTeam,
            IsThirdParty = roleTeam != 0 && roleTeam != 1,
            IsDead = data.Dead == 1,
            IsLocal = isLocal,
            IsDummy = isDummy,
            Bugged = !float.IsFinite(x) || !float.IsFinite(y) ||
                data.Disconnected != 0 || color < 0 ||
                color > Math.Max(context.PlayerColors.Count, 12),
            X = Math.Round(x, 4),
            Y = Math.Round(y, 4),
            InVent = inVent,
            LightRadius = lightRadius
        };
    }

    private static string StripRichText(string text)
    {
        var start = text.IndexOf('<');
        while (start >= 0)
        {
            var end = text.IndexOf('>', start);
            if (end < 0)
            {
                break;
            }

            text = text.Remove(start, end - start + 1);
            start = text.IndexOf('<');
        }

        return text;
    }

    private static int HashCode(string text)
    {
        var hash = 0;
        foreach (var character in text)
        {
            hash = unchecked((31 * hash) + character);
        }

        return hash;
    }

    private static int ReadMeetingState(ReaderContext context)
    {
        if (context.Offsets.MeetingHud.Length == 0)
        {
            return 4;
        }

        var meetingHud = context.ReadPointer(context.GameAssemblyBase, context.Offsets.MeetingHud);
        var meetingHudCachePtr = meetingHud == 0
            ? 0
            : context.ReadPointer(meetingHud, context.Offsets.ObjectCachePtr);

        return meetingHudCachePtr == 0
            ? 4
            : context.ReadInt32(meetingHud, context.Offsets.MeetingHudState);
    }

    private void ReportError(string message)
    {
        var now = DateTimeOffset.UtcNow;
        if (message == lastErrorMessage && (now - lastErrorAt).TotalSeconds < 5)
        {
            return;
        }

        lastErrorMessage = message;
        lastErrorAt = now;
        Error?.Invoke(this, message);
    }

    private void ReportDiagnostic(string message)
    {
        DiagnosticChanged?.Invoke(this, message);
    }

    private static async Task<ReaderContext> InitializeContextAsync(AmongUsProcessInfo processInfo, CancellationToken cancellationToken)
    {
        using var process = Process.GetProcessById(processInfo.ProcessId);
        var gameAssembly = process.Modules
            .Cast<ProcessModule>()
            .First(module => string.Equals(module.ModuleName, "GameAssembly.dll", StringComparison.OrdinalIgnoreCase));

        var handle = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, process.Id);
        if (handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("Among Us のメモリを開けません。管理者権限が必要な可能性があります。");
        }

        var context = new ReaderContext(handle, gameAssembly.BaseAddress.ToInt64(), gameAssembly.ModuleMemorySize, processInfo.Is64Bit);
        try
        {
            var lookup = await FetchJsonAsync($"{BaseUrl}/lookup.json", cancellationToken);
            var versions = lookup.RootElement.GetProperty("versions");
            var candidateFiles = new List<string>();

            try
            {
                var broadcastSignature = GetSignature(lookup.RootElement.GetProperty("patterns").GetProperty(processInfo.Is64Bit ? "x64" : "x86").GetProperty("broadcastVersion"));
                var broadcastLocation = context.FindPattern(broadcastSignature, getLocation: true);
                var broadcastVersion = context.ReadInt32(context.GameAssemblyBase + broadcastLocation);
                if (versions.TryGetProperty(broadcastVersion.ToString(), out var versionElement))
                {
                    AddOffsetCandidate(candidateFiles, versionElement);
                }
            }
            catch
            {
                // Some client/mod combinations do not match the broadcast signature. Fall through to full lookup probing.
            }

            if (versions.TryGetProperty("default", out var defaultVersionElement))
            {
                AddOffsetCandidate(candidateFiles, defaultVersionElement);
            }

            foreach (var versionElement in versions.EnumerateObject().Select(static property => property.Value))
            {
                AddOffsetCandidate(candidateFiles, versionElement);
            }

            Exception? lastException = null;
            foreach (var offsetFile in candidateFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var offsetsJson = await FetchJsonAsync($"{BaseUrl}/offsets/{(processInfo.Is64Bit ? "x64" : "x86")}/{offsetFile}", cancellationToken);
                    var offsets = BuildOffsets(context, offsetsJson.RootElement);
                    context.Offsets = offsets;
                    // Signature resolution is complete. The full GameAssembly
                    // snapshot is not needed for the recurring state reads.
                    context.ReleaseModuleSnapshot();
                    return context;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lastException = ex;
                }
            }

            throw new InvalidOperationException($"対応する Among Us offsets が見つかりませんでした。{context.ModuleReadSummary} 最後のエラー: {lastException?.Message ?? "unknown"}");
        }
        catch
        {
            context.Dispose();
            throw;
        }
    }

    internal static async Task VerifyModuleSnapshotReleaseAsync(int processId)
    {
        using var process = Process.GetProcessById(processId);
        var info = GameProcessScanner.CreateProcessInfo(process);
        using var initialized = await InitializeContextAsync(info, CancellationToken.None);
        if (initialized.GameAssemblySize <= 0 || initialized.ModuleReadSummary.Length == 0 ||
            initialized.RetainedModuleSnapshotBytes != 0)
            throw new InvalidOperationException("GameAssembly signature snapshot remained after offsets were resolved.");
        Console.WriteLine($"[PASS] GameAssembly signature snapshot released after offset initialization " +
            $"({initialized.GameAssemblySize / 1024d / 1024d:F1} MiB; {initialized.ModuleReadSummary})");
    }

    internal static void VerifyScalarReadAllocations()
    {
        var address = Marshal.AllocHGlobal(sizeof(long));
        try
        {
            var handle = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, Environment.ProcessId);
            if (handle == IntPtr.Zero) throw new InvalidOperationException("Could not open the current process for scalar read test.");
            using var reader = new ReaderContext(handle, 0, 0, is64Bit: true);
            Marshal.WriteInt64(address, 0x123456789abcdef0);
            if (reader.ReadPointer(address.ToInt64()) != 0x123456789abcdef0 ||
                reader.ReadInt32(address.ToInt64()) != unchecked((int)0x9abcdef0) ||
                reader.ReadUInt32(address.ToInt64()) != 0x9abcdef0 ||
                reader.ReadByte(address.ToInt64(), []) != 0xf0)
                throw new InvalidOperationException("Reusable scalar reads returned incorrect values.");
            var handle32 = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, Environment.ProcessId);
            if (handle32 == IntPtr.Zero) throw new InvalidOperationException("Could not open the current process for 32-bit pointer test.");
            using (var reader32 = new ReaderContext(handle32, 0, 0, is64Bit: false))
            {
                if (reader32.ReadPointer(address.ToInt64()) != 0x9abcdef0)
                    throw new InvalidOperationException("Reusable 32-bit pointer read returned an incorrect value.");
            }
            Marshal.WriteInt32(address, BitConverter.SingleToInt32Bits(1.25f));
            if (reader.ReadFloat(address.ToInt64(), []) != 1.25f)
                throw new InvalidOperationException("Reusable scalar float read returned an incorrect value.");
            Marshal.WriteInt64(address, 0x123456789abcdef0);
            for (var i = 0; i < 100; i++) reader.ReadPointer(address.ToInt64());
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 10_000; i++) reader.ReadPointer(address.ToInt64());
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (allocated > 8_192)
                throw new InvalidOperationException($"Scalar pointer reads allocated {allocated} bytes for 10,000 calls.");
            Console.WriteLine($"[PASS] Scalar game memory reads preserve values and allocate {allocated} bytes / 10,000 pointer reads");
        }
        finally { Marshal.FreeHGlobal(address); }
    }

    private static void AddOffsetCandidate(List<string> candidateFiles, JsonElement versionElement)
    {
        var offsetFile = versionElement.GetProperty("file").GetString();
        if (!string.IsNullOrWhiteSpace(offsetFile) &&
            !candidateFiles.Contains(offsetFile, StringComparer.OrdinalIgnoreCase))
        {
            candidateFiles.Add(offsetFile);
        }
    }

    private static ReaderOffsets BuildOffsets(ReaderContext context, JsonElement root)
    {
        var signatures = root.GetProperty("signatures");
        var innerNetClient = context.FindPattern(GetSignature(signatures.GetProperty("innerNetClient")));
        var meetingHud = TryFindPattern(context, signatures, "meetingHud");
        var gameData = context.FindPattern(GetSignature(signatures.GetProperty("gameData")));
        var palette = context.FindPattern(GetSignature(signatures.GetProperty("palette")));
        var playerControl = context.FindPattern(GetSignature(signatures.GetProperty("playerControl")));
        var shipStatus = signatures.TryGetProperty("shipStatus", out var shipStatusSignature)
            ? TryFindPattern(context, shipStatusSignature) ?? 0
            : 0;
        var miniGame = signatures.TryGetProperty("miniGame", out var miniGameSignature)
            ? TryFindPattern(context, miniGameSignature) ?? 0
            : 0;
        var gameOptionsBase = playerControl;
        if (root.TryGetProperty("newGameOptions", out var newGameOptionsElement) &&
            newGameOptionsElement.GetBoolean() &&
            signatures.TryGetProperty("gameOptionsManager", out var gameOptionsManagerSignature))
        {
            gameOptionsBase = TryFindPattern(context, gameOptionsManagerSignature) ?? gameOptionsBase;
        }

        var serverManager = signatures.TryGetProperty("serverManager", out var serverManagerSignature)
            ? TryFindPattern(context, serverManagerSignature) ?? 0
            : 0;

        var player = root.GetProperty("player");

        return new ReaderOffsets
        {
            InnerNetClientBase = ReplaceFirst(GetIntArray(root.GetProperty("innerNetClient").GetProperty("base")), innerNetClient),
            InnerNetClientGameState = root.GetProperty("innerNetClient").GetProperty("gameState").GetInt32(),
            InnerNetClientGameId = root.GetProperty("innerNetClient").GetProperty("gameId").GetInt32(),
            InnerNetClientHostId = root.GetProperty("innerNetClient").GetProperty("hostId").GetInt32(),
            InnerNetClientClientId = root.GetProperty("innerNetClient").GetProperty("clientId").GetInt32(),
            MeetingHud = meetingHud.HasValue ? ReplaceFirst(GetIntArray(root.GetProperty("meetingHud")), meetingHud.Value) : [],
            OldMeetingHud = root.TryGetProperty("oldMeetingHud", out var oldMeetingHud) && oldMeetingHud.GetBoolean(),
            ObjectCachePtr = GetIntArray(root.GetProperty("objectCachePtr")),
            MeetingHudState = GetIntArray(root.GetProperty("meetingHudState")),
            AllPlayersPtr = ReplaceFirst(GetIntArray(root.GetProperty("allPlayersPtr")), gameData),
            Palette = ReplaceFirst(GetIntArray(root.GetProperty("palette")), palette),
            PalettePlayerColor = GetIntArray(root.GetProperty("palette_playercolor")),
            PaletteShadowColor = GetIntArray(root.GetProperty("palette_shadowColor")),
            ShipStatus = TryReplaceFirst(root, "shipStatus", shipStatus),
            LightRadius = TryGetIntArray(root, "lightRadius"),
            ShipStatusSystems = TryGetIntArray(root, "shipStatus_systems"),
            ShipStatusAllDoors = TryGetIntArray(root, "shipstatus_allDoors"),
            DoorIsOpen = root.TryGetProperty("door_isOpen", out var doorIsOpen) ? doorIsOpen.GetInt32() : 0,
            DeconDoorUpperOpen = TryGetIntArray(root, "deconDoorUpperOpen"),
            DeconDoorLowerOpen = TryGetIntArray(root, "deconDoorLowerOpen"),
            HqHudSystemTypeCompletedConsoles = TryGetIntArray(root, "hqHudSystemType_CompletedConsoles"),
            HudOverrideSystemTypeIsActive = TryGetIntArray(root, "HudOverrideSystemType_isActive"),
            MiniGame = TryReplaceFirst(root, "miniGame", miniGame),
            PlanetSurveillanceMinigameCurrentCamera = TryGetIntArray(root, "planetSurveillanceMinigame_currentCamera"),
            PlanetSurveillanceMinigameCamerasCount = TryGetIntArray(root, "planetSurveillanceMinigame_camarasCount"),
            SurveillanceMinigameFilteredRoomsCount = TryGetIntArray(root, "surveillanceMinigame_FilteredRoomsCount"),
            GameOptionsData = ReplaceFirst(GetIntArray(root.GetProperty("gameoptionsData")), gameOptionsBase),
            GameOptionsMapId = GetIntArray(root.GetProperty("gameOptions_MapId")),
            GameOptionsMaxPlayers = GetIntArray(root.GetProperty("gameOptions_MaxPLayers")),
            ServerManagerCurrentServer = serverManager == 0 ? [] : ReplaceFirst(GetIntArray(root.GetProperty("serverManager_currentServer")), serverManager),
            AllPlayers = GetIntArray(root.GetProperty("allPlayers")),
            PlayerCount = GetIntArray(root.GetProperty("playerCount")),
            PlayerAddrPtr = root.GetProperty("playerAddrPtr").GetInt32(),
            PlayerBufferLength = player.GetProperty("bufferLength").GetInt32(),
            PlayerOffsets = GetIntArray(player.GetProperty("offsets")),
            PlayerStruct = BuildPlayerStruct(player.GetProperty("struct")),
            PlayerClientId = GetIntArray(player.GetProperty("clientId")),
            PlayerLocalX = GetIntArray(player.GetProperty("localX")),
            PlayerLocalY = GetIntArray(player.GetProperty("localY")),
            PlayerRemoteX = GetIntArray(player.GetProperty("remoteX")),
            PlayerRemoteY = GetIntArray(player.GetProperty("remoteY")),
            PlayerCurrentOutfit = GetIntArray(player.GetProperty("currentOutfit")),
            PlayerIsDummy = GetIntArray(player.GetProperty("isDummy")),
            PlayerInVent = GetIntArray(player.GetProperty("inVent")),
            PlayerRoleTeam = GetIntArray(player.GetProperty("roleTeam")),
            PlayerOutfitColorId = GetIntArray(player.GetProperty("outfit").GetProperty("colorId")),
            PlayerOutfitName = GetIntArray(player.GetProperty("outfit").GetProperty("playerName")),
            PlayerOutfitHatId = GetIntArray(player.GetProperty("outfit").GetProperty("hatId")),
            PlayerOutfitSkinId = GetIntArray(player.GetProperty("outfit").GetProperty("skinId")),
            PlayerOutfitVisorId = GetIntArray(player.GetProperty("outfit").GetProperty("visorId"))
        };
    }

    private static long? TryFindPattern(ReaderContext context, JsonElement signatures, string propertyName)
    {
        return signatures.TryGetProperty(propertyName, out var signature)
            ? TryFindPattern(context, signature)
            : null;
    }

    private static long? TryFindPattern(ReaderContext context, JsonElement signature)
    {
        try
        {
            return context.FindPattern(GetSignature(signature));
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static List<PlayerStructField> BuildPlayerStruct(JsonElement element)
    {
        var result = new List<PlayerStructField>();
        var offset = 0;

        foreach (var field in element.EnumerateArray())
        {
            var type = field.GetProperty("type").GetString() ?? string.Empty;
            var name = field.GetProperty("name").GetString() ?? string.Empty;
            var size = type switch
            {
                "SKIP" => field.TryGetProperty("skip", out var skip) ? skip.GetInt32() : 0,
                "BYTE" or "CHAR" => 1,
                "SHORT" or "USHORT" or "SHORT_BE" or "USHORT_BE" => 2,
                "INT" or "UINT" or "INT_BE" or "UINT_BE" or "FLOAT" => 4,
                _ => 4
            };

            result.Add(new PlayerStructField(name, type, offset, size));
            offset += size;
        }

        return result;
    }

    private static Signature GetSignature(JsonElement element)
    {
        return new Signature(
            element.GetProperty("sig").GetString() ?? string.Empty,
            element.GetProperty("patternOffset").GetInt32(),
            element.GetProperty("addressOffset").GetInt32());
    }

    private static int[] ReplaceFirst(int[] values, long firstValue)
    {
        var result = values.ToArray();
        if (result.Length == 0)
        {
            return result;
        }

        result[0] = unchecked((int)firstValue);
        return result;
    }

    private static int[] TryReplaceFirst(JsonElement root, string propertyName, long firstValue)
    {
        return root.TryGetProperty(propertyName, out var property) ? ReplaceFirst(GetIntArray(property), firstValue) : [];
    }

    private static int[] TryGetIntArray(JsonElement root, string propertyName)
    {
        return root.TryGetProperty(propertyName, out var property) ? GetIntArray(property) : [];
    }

    private static int[] GetIntArray(JsonElement element)
    {
        return element.ValueKind == JsonValueKind.Array
            ? element.EnumerateArray().Select(static value => value.GetInt32()).ToArray()
            : [element.GetInt32()];
    }

    private static async Task<JsonDocument> FetchJsonAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await HttpClient.GetStreamAsync(url, cancellationToken);
            return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        }
        catch when (url.StartsWith(BaseUrl, StringComparison.OrdinalIgnoreCase))
        {
            var fallbackUrl = FallbackBaseUrl + url[BaseUrl.Length..];
            await using var stream = await HttpClient.GetStreamAsync(fallbackUrl, cancellationToken);
            return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr processHandle, IntPtr baseAddress, byte[] buffer, int size, out IntPtr bytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr VirtualQueryEx(IntPtr processHandle, IntPtr address, out MemoryBasicInformation buffer, UIntPtr length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    private sealed record Signature(string Pattern, int PatternOffset, int AddressOffset);

    private sealed record TaskEnvironment(bool CommsSabotaged, CameraLocation CurrentCamera, List<int> ClosedDoors)
    {
        public static TaskEnvironment Empty { get; } = new(false, CameraLocation.None, []);
    }

    private sealed class ReaderOffsets
    {
        public int[] InnerNetClientBase { get; init; } = [];
        public int InnerNetClientGameState { get; init; }
        public int InnerNetClientGameId { get; init; }
        public int InnerNetClientHostId { get; init; }
        public int InnerNetClientClientId { get; init; }
        public int[] MeetingHud { get; init; } = [];
        public bool OldMeetingHud { get; init; }
        public int[] ObjectCachePtr { get; init; } = [];
        public int[] MeetingHudState { get; init; } = [];
        public int[] AllPlayersPtr { get; init; } = [];
        public int[] Palette { get; init; } = [];
        public int[] PalettePlayerColor { get; init; } = [];
        public int[] PaletteShadowColor { get; init; } = [];
        public int[] ShipStatus { get; init; } = [];
        public int[] LightRadius { get; init; } = [];
        public int[] ShipStatusSystems { get; init; } = [];
        public int[] ShipStatusAllDoors { get; init; } = [];
        public int DoorIsOpen { get; init; }
        public int[] DeconDoorUpperOpen { get; init; } = [];
        public int[] DeconDoorLowerOpen { get; init; } = [];
        public int[] HqHudSystemTypeCompletedConsoles { get; init; } = [];
        public int[] HudOverrideSystemTypeIsActive { get; init; } = [];
        public int[] MiniGame { get; init; } = [];
        public int[] PlanetSurveillanceMinigameCurrentCamera { get; init; } = [];
        public int[] PlanetSurveillanceMinigameCamerasCount { get; init; } = [];
        public int[] SurveillanceMinigameFilteredRoomsCount { get; init; } = [];
        public int[] GameOptionsData { get; init; } = [];
        public int[] GameOptionsMapId { get; init; } = [];
        public int[] GameOptionsMaxPlayers { get; init; } = [];
        public int[] ServerManagerCurrentServer { get; init; } = [];
        public int[] AllPlayers { get; init; } = [];
        public int[] PlayerCount { get; init; } = [];
        public int PlayerAddrPtr { get; init; }
        public int PlayerBufferLength { get; init; }
        public int[] PlayerOffsets { get; init; } = [];
        public List<PlayerStructField> PlayerStruct { get; init; } = [];
        public int[] PlayerClientId { get; init; } = [];
        public int[] PlayerLocalX { get; init; } = [];
        public int[] PlayerLocalY { get; init; } = [];
        public int[] PlayerRemoteX { get; init; } = [];
        public int[] PlayerRemoteY { get; init; } = [];
        public int[] PlayerCurrentOutfit { get; init; } = [];
        public int[] PlayerIsDummy { get; init; } = [];
        public int[] PlayerInVent { get; init; } = [];
        public int[] PlayerRoleTeam { get; init; } = [];
        public int[] PlayerOutfitColorId { get; init; } = [];
        public int[] PlayerOutfitName { get; init; } = [];
        public int[] PlayerOutfitHatId { get; init; } = [];
        public int[] PlayerOutfitSkinId { get; init; } = [];
        public int[] PlayerOutfitVisorId { get; init; } = [];
    }

    private sealed record PlayerStructField(string Name, string Type, int Offset, int Size);

    private sealed class PlayerData
    {
        public uint Id { get; set; }
        public uint Color { get; set; }
        public uint Pet { get; set; }
        public uint Disconnected { get; set; }
        public byte Dead { get; set; }
        public long ObjectPtr { get; set; }
        public long OutfitsPtr { get; set; }
        public long TaskPtr { get; set; }
        public long RolePtr { get; set; }
        public long PuidPtr { get; set; }
    }

    private sealed class ReaderContext : IDisposable
    {
        private byte[]? moduleBytes;
        // A context is read by one monitor iteration at a time; avoid a new array for every scalar poll.
        private readonly byte[] scalarBuffer = new byte[sizeof(long)];

        public ReaderContext(IntPtr handle, long gameAssemblyBase, int gameAssemblySize, bool is64Bit)
        {
            Handle = handle;
            GameAssemblyBase = gameAssemblyBase;
            GameAssemblySize = gameAssemblySize;
            Is64Bit = is64Bit;
        }

        public IntPtr Handle { get; }
        public long GameAssemblyBase { get; }
        public int GameAssemblySize { get; }
        public bool Is64Bit { get; }
        public ReaderOffsets Offsets { get; set; } = new();
        public List<PlayerColorPair> PlayerColors { get; private set; } = [];
        public string ModuleReadSummary { get; private set; } = string.Empty;
        public int RetainedModuleSnapshotBytes => moduleBytes?.Length ?? 0;

        public void ReleaseModuleSnapshot() => moduleBytes = null;

        public int ReadInt32(long address)
        {
            ReadBytesInto(address, scalarBuffer, sizeof(int));
            return BitConverter.ToInt32(scalarBuffer);
        }

        public uint ReadUInt32(long address)
        {
            ReadBytesInto(address, scalarBuffer, sizeof(uint));
            return BitConverter.ToUInt32(scalarBuffer);
        }

        public byte ReadByte(long address, IReadOnlyList<int> offsets)
        {
            var resolved = ResolveAddress(address, offsets);
            if (resolved.Address == 0) return 0;
            ReadBytesInto(resolved.Address + resolved.Last, scalarBuffer, sizeof(byte));
            return scalarBuffer[0];
        }

        public float ReadFloat(long address, IReadOnlyList<int> offsets)
        {
            var resolved = ResolveAddress(address, offsets);
            if (resolved.Address == 0) return 0;
            ReadBytesInto(resolved.Address + resolved.Last, scalarBuffer, sizeof(float));
            return BitConverter.ToSingle(scalarBuffer);
        }

        public long ReadPointer(long address, IReadOnlyList<int> offsets)
        {
            var resolved = ResolveAddress(address, offsets);
            return resolved.Address == 0 ? 0 : ReadPointerOrZero(resolved.Address + resolved.Last);
        }

        public uint ReadUInt32(long address, IReadOnlyList<int> offsets)
        {
            var resolved = ResolveAddress(address, offsets);
            return resolved.Address == 0 ? 0 : ReadUInt32(resolved.Address + resolved.Last);
        }

        public int ReadInt32(long address, IReadOnlyList<int> offsets)
        {
            var resolved = ResolveAddress(address, offsets);
            return resolved.Address == 0 ? 0 : ReadInt32(resolved.Address + resolved.Last);
        }

        public long FindPattern(Signature signature, bool getLocation = false)
        {
            moduleBytes ??= ReadModuleBytes();
            var pattern = ParsePattern(signature.Pattern);

            for (var i = 0; i <= moduleBytes.Length - pattern.Length; i++)
            {
                var matched = true;
                for (var j = 0; j < pattern.Length; j++)
                {
                    if (pattern[j].HasValue && moduleBytes[i + j] != pattern[j]!.Value)
                    {
                        matched = false;
                        break;
                    }
                }

                if (!matched)
                {
                    continue;
                }

                var instructionLocation = i + signature.PatternOffset;
                if (getLocation)
                {
                    return instructionLocation + signature.AddressOffset;
                }

                var offsetAddress = ReadInt32(GameAssemblyBase + instructionLocation);
                return Is64Bit
                    ? offsetAddress + instructionLocation + signature.AddressOffset
                    : offsetAddress - GameAssemblyBase;
            }

            throw new InvalidOperationException($"Pattern not found: {signature.Pattern}");
        }

        public int GetPlayerStructOffset(string name)
        {
            return Offsets.PlayerStruct.First(field => field.Name == name).Offset;
        }

        public PlayerData ParsePlayerStruct(byte[] buffer)
        {
            var data = new PlayerData();
            foreach (var field in Offsets.PlayerStruct)
            {
                if (field.Type == "SKIP" || field.Offset + field.Size > buffer.Length)
                {
                    continue;
                }

                switch (field.Name)
                {
                    case "id":
                        data.Id = ReadUInt32FromBuffer(buffer, field.Offset);
                        break;
                    case "color":
                        data.Color = ReadUInt32FromBuffer(buffer, field.Offset);
                        break;
                    case "pet":
                        data.Pet = field.Size switch
                        {
                            1 => buffer[field.Offset],
                            2 => BitConverter.ToUInt16(buffer, field.Offset),
                            _ => ReadUInt32FromBuffer(buffer, field.Offset)
                        };
                        break;
                    case "disconnected":
                        data.Disconnected = ReadUInt32FromBuffer(buffer, field.Offset);
                        break;
                    case "dead":
                        data.Dead = buffer[field.Offset];
                        break;
                    case "objectPtr":
                        data.ObjectPtr = ReadUInt32FromBuffer(buffer, field.Offset);
                        break;
                    case "outfitsPtr":
                        data.OutfitsPtr = ReadUInt32FromBuffer(buffer, field.Offset);
                        break;
                    case "taskPtr":
                        data.TaskPtr = ReadUInt32FromBuffer(buffer, field.Offset);
                        break;
                    case "rolePtr":
                        data.RolePtr = ReadUInt32FromBuffer(buffer, field.Offset);
                        break;
                    case "puid":
                        data.PuidPtr = ReadUInt32FromBuffer(buffer, field.Offset);
                        break;
                }
            }

            return data;
        }

        public void LoadPlayerColors()
        {
            if (PlayerColors.Count > 0)
            {
                return;
            }

            try
            {
                var palettePtr = ReadPointer(GameAssemblyBase, Offsets.Palette);
                var playerColorsPtr = ReadPointer(palettePtr + Offsets.PalettePlayerColor[0]);
                var shadowColorsPtr = ReadPointer(palettePtr + Offsets.PaletteShadowColor[0]);
                var colorLength = ReadInt32(shadowColorsPtr, Offsets.PlayerCount);

                if (colorLength <= 0 || colorLength > 300)
                {
                    return;
                }

                var colors = new List<PlayerColorPair>();
                for (var i = 0; i < colorLength; i++)
                {
                    colors.Add(new PlayerColorPair
                    {
                        Main = ReadUInt32(playerColorsPtr + Offsets.PlayerAddrPtr + (i * 4)),
                        Shadow = ReadUInt32(shadowColorsPtr + Offsets.PlayerAddrPtr + (i * 4))
                    });
                }

                PlayerColors = colors;
            }
            catch
            {
                PlayerColors = [];
            }
        }

        public (MapType Map, int MaxPlayers) ReadGameOptions()
        {
            try
            {
                var gameOptionsPtr = ReadPointer(GameAssemblyBase, Offsets.GameOptionsData);
                if (gameOptionsPtr == 0)
                {
                    return (MapType.Unknown, 15);
                }

                var map = (MapType)ReadByte(gameOptionsPtr, Offsets.GameOptionsMapId);
                var maxPlayers = ReadByte(gameOptionsPtr, Offsets.GameOptionsMaxPlayers);
                return (Enum.IsDefined(typeof(MapType), map) ? map : MapType.Unknown, maxPlayers <= 0 ? 15 : maxPlayers);
            }
            catch
            {
                return (MapType.Unknown, 15);
            }
        }

        public string ReadCurrentServer()
        {
            try
            {
                if (Offsets.ServerManagerCurrentServer.Length == 0 || Offsets.ServerManagerCurrentServer[0] == 0)
                {
                    return string.Empty;
                }

                var currentServer = ReadPointer(GameAssemblyBase, Offsets.ServerManagerCurrentServer);
                return ReadString(currentServer);
            }
            catch
            {
                return string.Empty;
            }
        }

        public TaskEnvironment ReadTaskEnvironment(MapType map, Player? localPlayer)
        {
            var closedDoors = new List<int>();
            var commsSabotaged = false;
            var currentCamera = CameraLocation.None;

            try
            {
                var shipPtr = Offsets.ShipStatus.Length == 0 ? 0 : ReadPointer(GameAssemblyBase, Offsets.ShipStatus);
                if (shipPtr == 0)
                {
                    return TaskEnvironment.Empty;
                }

                var systemsPtr = Offsets.ShipStatusSystems.Length == 0 ? 0 : ReadPointer(shipPtr, Offsets.ShipStatusSystems);
                if (systemsPtr != 0)
                {
                    ReadDictionary(systemsPtr, 47, (keyAddress, valueAddress, _) =>
                    {
                        var key = ReadInt32(keyAddress);
                        var value = ReadPointer(valueAddress);
                        if (value == 0)
                        {
                            return;
                        }

                        if (key == 14)
                        {
                            commsSabotaged = ReadCommsSabotage(value, map);
                        }
                        else if (key == 18 && map == MapType.MiraHq)
                        {
                            var lowerDoorOpen = Offsets.DeconDoorLowerOpen.Length > 0 && ReadInt32(value, Offsets.DeconDoorLowerOpen) != 0;
                            var upperDoorOpen = Offsets.DeconDoorUpperOpen.Length > 0 && ReadInt32(value, Offsets.DeconDoorUpperOpen) != 0;
                            if (!lowerDoorOpen)
                            {
                                closedDoors.Add(0);
                            }

                            if (!upperDoorOpen)
                            {
                                closedDoors.Add(1);
                            }
                        }
                    });
                }

                currentCamera = ReadCurrentCamera(map, localPlayer);

                if (map != MapType.MiraHq)
                {
                    ReadClosedDoors(shipPtr, closedDoors);
                }
            }
            catch
            {
                return new TaskEnvironment(commsSabotaged, currentCamera, closedDoors);
            }

            return new TaskEnvironment(commsSabotaged, currentCamera, closedDoors);
        }

        private bool ReadCommsSabotage(long systemValuePtr, MapType map)
        {
            try
            {
                return map switch
                {
                    MapType.Airship or MapType.Polus or MapType.TheSkeld or MapType.Submerged =>
                        Offsets.HudOverrideSystemTypeIsActive.Length > 0 &&
                        ReadUInt32(systemValuePtr, Offsets.HudOverrideSystemTypeIsActive) == 1,
                    MapType.Fungle or MapType.MiraHq =>
                        Offsets.HqHudSystemTypeCompletedConsoles.Length > 0 &&
                        ReadUInt32(systemValuePtr, Offsets.HqHudSystemTypeCompletedConsoles) < 2,
                    _ => false
                };
            }
            catch
            {
                return false;
            }
        }

        private CameraLocation ReadCurrentCamera(MapType map, Player? localPlayer)
        {
            try
            {
                if (Offsets.MiniGame.Length == 0)
                {
                    return CameraLocation.None;
                }

                var minigamePtr = ReadPointer(GameAssemblyBase, Offsets.MiniGame);
                var minigameCachePtr = minigamePtr == 0 || Offsets.ObjectCachePtr.Length == 0
                    ? 0
                    : ReadPointer(minigamePtr, Offsets.ObjectCachePtr);
                if (minigameCachePtr == 0 || localPlayer is null)
                {
                    return CameraLocation.None;
                }

                if (map is MapType.Polus or MapType.Airship &&
                    Offsets.PlanetSurveillanceMinigameCurrentCamera.Length > 0 &&
                    Offsets.PlanetSurveillanceMinigameCamerasCount.Length > 0)
                {
                    var currentCameraId = ReadUInt32(minigamePtr, Offsets.PlanetSurveillanceMinigameCurrentCamera);
                    var camerasCount = ReadUInt32(minigamePtr, Offsets.PlanetSurveillanceMinigameCamerasCount);
                    return currentCameraId <= 5 && camerasCount == 6 ? (CameraLocation)currentCameraId : CameraLocation.None;
                }

                if (map == MapType.TheSkeld && Offsets.SurveillanceMinigameFilteredRoomsCount.Length > 0)
                {
                    var roomCount = ReadUInt32(minigamePtr, Offsets.SurveillanceMinigameFilteredRoomsCount);
                    var dx = localPlayer.X - -12.9364;
                    var dy = localPlayer.Y - -2.7928;
                    return roomCount == 4 && Math.Sqrt((dx * dx) + (dy * dy)) < 0.6
                        ? CameraLocation.Skeld
                        : CameraLocation.None;
                }
            }
            catch
            {
                return CameraLocation.None;
            }

            return CameraLocation.None;
        }

        private void ReadClosedDoors(long shipPtr, List<int> closedDoors)
        {
            try
            {
                if (Offsets.ShipStatusAllDoors.Length == 0 || Offsets.PlayerCount.Length == 0 || Offsets.DoorIsOpen == 0)
                {
                    return;
                }

                var allDoors = ReadPointer(shipPtr, Offsets.ShipStatusAllDoors);
                if (allDoors == 0)
                {
                    return;
                }

                // Airship's upstream collision map has door IDs through 20.
                var doorCount = Math.Min(ReadInt32(allDoors, Offsets.PlayerCount), 64);
                for (var doorIndex = 0; doorIndex < doorCount; doorIndex++)
                {
                    var door = ReadPointer(allDoors + Offsets.PlayerAddrPtr + (doorIndex * (Is64Bit ? 8 : 4)));
                    if (door == 0)
                    {
                        continue;
                    }

                    var doorOpen = ReadInt32(door + Offsets.DoorIsOpen) == 1;
                    if (!doorOpen)
                    {
                        closedDoors.Add(doorIndex);
                    }
                }
            }
            catch
            {
                // Doors are optional for voice mixing; keep the rest of the state readable.
            }
        }

        public void ReadDictionary(long address, int maxLength, Action<long, long, int> callback)
        {
            var entries = ReadPointer(address + (Is64Bit ? 0x18 : 0x0c));
            var length = Math.Min((int)ReadUInt32(address + (Is64Bit ? 0x20 : 0x10)), maxLength);

            for (var i = 0; i < length; i++)
            {
                var offset = entries + ((Is64Bit ? 0x20 : 0x10) + (i * (Is64Bit ? 0x18 : 0x10)));
                callback(offset, offset + (Is64Bit ? 0x10 : 0x0c), i);
            }
        }

        public string ReadString(long address, int maxLength = 50)
        {
            try
            {
                if (address == 0)
                {
                    return string.Empty;
                }

                var length = Math.Clamp(ReadInt32(address + (Is64Bit ? 0x10 : 0x08)), 0, maxLength);
                if (length <= 0)
                {
                    return string.Empty;
                }

                return System.Text.Encoding.Unicode.GetString(ReadBytes(address + (Is64Bit ? 0x14 : 0x0c), length * 2)).Replace("\0", string.Empty);
            }
            catch
            {
                return string.Empty;
            }
        }

        public void Dispose()
        {
            moduleBytes = null;
            if (Handle != IntPtr.Zero)
            {
                CloseHandle(Handle);
            }
        }

        private static byte?[] ParsePattern(string pattern)
        {
            return pattern
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(static part => part.Contains('?') ? (byte?)null : Convert.ToByte(part, 16))
                .ToArray();
        }

        public long ReadPointer(long address)
        {
            ReadBytesInto(address, scalarBuffer, Is64Bit ? sizeof(long) : sizeof(uint));
            return Is64Bit ? BitConverter.ToInt64(scalarBuffer) : BitConverter.ToUInt32(scalarBuffer);
        }

        public long ReadPointerOrZero(long address)
        {
            var pointerSize = Is64Bit ? 8 : 4;
            if (!IsReadableAddress(address, pointerSize))
            {
                return 0;
            }

            var pointer = ReadPointer(address);
            return IsReadableAddress(pointer, 1) ? pointer : 0;
        }

        public (long Address, int Last) ResolveAddress(long address, IReadOnlyList<int> offsets)
        {
            for (var i = 0; i < offsets.Count - 1; i++)
            {
                address = ReadPointerOrZero(address + offsets[i]);
                if (address == 0)
                {
                    break;
                }
            }

            return (address, offsets.Count > 0 ? offsets[^1] : 0);
        }

        public byte[] ReadBytes(long address, int size)
        {
            var buffer = new byte[size];
            ReadBytesInto(address, buffer, size);
            return buffer;
        }

        private void ReadBytesInto(long address, byte[] buffer, int size)
        {
            if (!IsReadableAddress(address, size))
            {
                throw new InvalidOperationException($"Among Us memory address is not readable at 0x{address:X}.");
            }

            if (!ReadProcessMemory(Handle, new IntPtr(address), buffer, size, out var bytesRead) ||
                bytesRead.ToInt64() != size)
            {
                throw new InvalidOperationException($"Failed to read Among Us memory at 0x{address:X}.");
            }
        }

        public bool IsReadableAddress(long address, int size)
        {
            if (address <= 0 || size <= 0)
            {
                return false;
            }

            var querySize = (UIntPtr)Marshal.SizeOf<MemoryBasicInformation>();
            if (VirtualQueryEx(Handle, new IntPtr(address), out var info, querySize) == UIntPtr.Zero ||
                info.State != MemCommit ||
                (info.Protect & (PageNoAccess | PageGuard)) != 0)
            {
                return false;
            }

            var regionStart = info.BaseAddress.ToInt64();
            var regionEnd = checked(regionStart + (long)info.RegionSize);
            return address >= regionStart && checked(address + size) <= regionEnd;
        }

        private static uint ReadUInt32FromBuffer(byte[] buffer, int offset)
        {
            return offset + 4 <= buffer.Length ? BitConverter.ToUInt32(buffer, offset) : 0;
        }

        private byte[] ReadModuleBytes()
        {
            var buffer = new byte[GameAssemblySize];
            const int chunkSize = 0x1000;
            var chunk = new byte[chunkSize];
            long totalRead = 0;
            var failedChunks = 0;

            for (var offset = 0; offset < GameAssemblySize; offset += chunkSize)
            {
                var size = Math.Min(chunkSize, GameAssemblySize - offset);
                if (!ReadProcessMemory(Handle, new IntPtr(GameAssemblyBase + offset), chunk, size, out var bytesRead) ||
                    bytesRead.ToInt64() <= 0)
                {
                    failedChunks++;
                    continue;
                }

                var read = Math.Min((int)bytesRead, size);
                Array.Copy(chunk, 0, buffer, offset, read);
                totalRead += read;
            }

            ModuleReadSummary = $"moduleRead={totalRead}/{GameAssemblySize} failedPages={failedChunks}";
            return buffer;
        }
    }
}
