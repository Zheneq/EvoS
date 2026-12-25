using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.BridgeServer;

// A game for a single human that is launched right away, without a queue or character select: practice or the tutorial
// (SoloGameLauncher)
public class SoloGame : Game
{
    private static readonly ILog log = LogManager.GetLogger(typeof(SoloGame));

    private readonly CharacterSelection _selection;
    private readonly long _owner;

    public SoloGame(
        long owner,
        BridgeServerProtocol server,
        GameType gameType,
        string map,
        List<GameSubType> subTypes,
        List<LobbyServerPlayerInfo> players,
        ISessionRegistry sessions,
        IClientNotifier notifier,
        IGameRegistry games,
        IQueuePenaltyManager penalties,
        IQueuePriorityManager priority,
        AccountDao accounts,
        MatchHistoryDao history,
        IGameReports reports,
        TimeProvider time)
        : base(FinalizationPolicy.Solo, sessions, notifier, games, penalties, priority, accounts, history, reports, time)
    {
        _selection = new CharacterSelection(this, sessions, notifier, accounts);
        _owner = owner;
        GameSubType = subTypes[0];
        Map = map;

        TeamInfo = new LobbyServerTeamInfo
        {
            TeamPlayerInfo = players
        };

        GameInfo = new LobbyGameInfo
        {
            AcceptedPlayers = 1,
            AcceptTimeout = TimeSpan.Zero,
            SelectTimeout = TimeSpan.Zero,
            LoadoutSelectTimeout = TimeSpan.Zero,
            SelectSubPhaseBan1Timeout = TimeSpan.Zero,
            SelectSubPhaseBan2Timeout = TimeSpan.Zero,
            SelectSubPhaseFreelancerSelectTimeout = TimeSpan.Zero,
            SelectSubPhaseTradeTimeout = TimeSpan.Zero,
            ActiveHumanPlayers = 1,
            ActivePlayers = players.Count,
            CreateTimestamp = UtcNow.Ticks,
            GameConfig = new LobbyGameConfig
            {
                GameOptionFlags = GameOptionFlag.NoInputIdleDisconnect,
                GameServerShutdownTime = -1,
                GameType = gameType,
                InstanceSubTypeBit = 1,
                IsActive = true,
                Map = map,
                ResolveTimeoutLimit = 1600,
                RoomName = "",
                Spectators = 0,
                SubTypes = subTypes,
                TeamABots = GameSubType.TeamABots,
                TeamAPlayers = GameSubType.TeamAPlayers,
                TeamBBots = GameSubType.TeamBBots,
                TeamBPlayers = GameSubType.TeamBPlayers,
            },
            GameResult = GameResult.NoResult,
            GameServerAddress = server.URI,
            GameServerProcessCode = server.ProcessCode,
            GameStatus = GameStatus.Assembling,
        };

        AssignServer(server);
    }

    // Brings the player in and launches the game in the background
    public void Start()
    {
        Assign();
        _ = StartAsync();
    }

    private void Assign()
    {
        GetClients().ForEach(c => c.JoinGame(this));
        SendGameAssignmentNotification(_owner);
    }

    protected override void SendGameAssignmentNotification(long accountId, bool reconnection = false)
    {
        LobbyServerPlayerInfo playerInfo = GetPlayerInfo(accountId);
        if (playerInfo is null) return;

        Notifier.Send(accountId, new GameAssignmentNotification
        {
            GameInfo = GameInfo,
            GameResult = GameInfo.GameResult,
            Observer = false,
            PlayerInfo = LobbyPlayerInfo.FromServer(playerInfo, 0, new MatchmakingQueueConfig()),
            Reconnection = reconnection,
            GameplayOverrides = GameConfig.GetGameplayOverrides()
        });
    }

    protected override void SendGameAssignmentNotification(MatchPlayerData data, bool reconnection = false)
    {
        SendGameAssignmentNotification(data.AccountId, reconnection);
    }

    public override void Terminate()
    {
        base.Terminate();
        IClientConnection conn = Sessions.GetClientConnection(_owner);
        if (conn?.CurrentGame == this)
        {
            conn.LeaveGame(this);
        }
    }

    private async Task StartAsync()
    {
        await Task.Yield(); // let CreateGameResponse be delivered before GameInfoNotification

        try
        {
            Launch();
        }
        catch (Exception e)
        {
            log.Error($"Failed to start {GameInfo.GameConfig.GameType} game for {LobbyServerUtils.GetHandle(_owner)}", e);
            CancelMatch();
        }
    }

    private void Launch()
    {
        SetGameStatus(GameStatus.Launching);
        SendGameInfoNotifications();

        if (!CheckIfAllParticipantsAreConnected()) return;

        StartGame();

        SetGameStatus(GameStatus.Launched);
        SendGameInfoNotifications();

        GetClients().ForEach(c => c.OnStartGame(this));

        SetGameStatus(GameStatus.Started);
        SendGameInfoNotifications();

        log.Info($"{GameInfo.GameConfig.GameType} game started for {LobbyServerUtils.GetHandle(_owner)}");
    }

    public override bool UpdateCharacterInfo(
        long accountId,
        LobbyCharacterInfo characterInfo,
        LobbyPlayerInfoUpdate update,
        bool isCharacterDataUpdate,
        out string errorMessage) =>
        _selection.UpdateCharacterInfo(accountId, characterInfo, update, isCharacterDataUpdate, out errorMessage);
}
