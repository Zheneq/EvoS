using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;
using MoreLinq;

namespace CentralServer.BridgeServer;

public abstract class Game : IDraftHost, IFinalizationHost, ICancellationHost, ICharacterSelectionHost
{
    private static readonly ILog log = LogManager.GetLogger(typeof(Game));
    private readonly Lock ggPackLock = new();

    // ICharacterSelectionHost.SlotLock
    protected Lock SlotLock { get; } = new();

    protected readonly ISessionRegistry Sessions;
    protected readonly IClientNotifier Notifier;
    protected readonly IGameRegistry Games;
    protected readonly AccountDao Accounts;
    protected readonly TimeProvider Time;
    private readonly IQueuePenaltyManager _penalties;
    private readonly MatchCancellation _cancellation;

    // finalizationPolicy: how this kind of game ends
    protected Game(
        FinalizationPolicy finalizationPolicy,
        ISessionRegistry sessions,
        IClientNotifier notifier,
        IGameRegistry games,
        IQueuePenaltyManager penalties,
        IQueuePriorityManager priority,
        AccountDao accounts,
        MatchHistoryDao history,
        IGameReports reports,
        TimeProvider time)
    {
        Sessions = sessions;
        Notifier = notifier;
        Games = games;
        Accounts = accounts;
        Time = time;
        _penalties = penalties;
        QueuePriorityCompensation priorityCompensation = new(this, priority, time);
        _cancellation = new MatchCancellation(
            this, finalizationPolicy, sessions, penalties, priorityCompensation, reports);
        Finalizer = new MatchFinalizer(
            this, finalizationPolicy, history, penalties, priorityCompensation, reports, time);
    }

    protected DateTime UtcNow => Time.GetUtcNow().UtcDateTime;

    // The end of the game. A test's game can set one of its own, with fakes, in its constructor.
    protected MatchFinalizer Finalizer { get; init; }

    /// <summary>
    /// Raised once when the game ends, whichever way it does: the game server reports the end of the game or is lost,
    /// the match is cancelled (<see cref="IsCancelled"/>; a server lost while the game is being set up cancels it), or
    /// the lobby shuts down (<see cref="IGameRegistry.StopAllGames"/>). When the game server reports the end,
    /// <see cref="GameSummary"/> is set, and Elo is updated by the first handler, matchmaking's; any other end has no
    /// summary. Raised before the
    /// game's status becomes <see cref="GameStatus.Stopped"/> (a cancelled match keeps its status). Not raised for a
    /// game that has not begun (<see cref="HasBegun"/>): a custom game that ends in its lobby, whether it is closed,
    /// fails to start or the lobby shuts down, since its players were only gathering for it. A throwing handler is
    /// logged and does not stop the rest of the game's end.
    /// </summary>
    public event Action<Game> OnGameFinished = delegate { };

    // Set when OnGameFinished is raised, so that it is raised once (Interlocked)
    private bool _finished;

    public bool IsControlAllBots => GameSubType?.Mods.Contains(GameSubType.SubTypeMods.ControlAllBots) ?? false;

    public LobbyGameInfo GameInfo { protected set; get; } // TODO check it is set when needed
    public LobbyServerTeamInfo TeamInfo { protected set; get; } = new LobbyServerTeamInfo() { TeamPlayerInfo = new List<LobbyServerPlayerInfo>() };
    public string Map { protected set; get; } // TODO check it is set when needed

    public ServerGameMetrics GameMetrics { get; private set; } = new ServerGameMetrics();
    public LobbyGameSummary GameSummary { get; protected set; }
    // The players the match was made with; none for a custom or solo game
    public IEnumerable<MatchPlayerData> Players { get; protected set; } = [];
    public DateTime StopTime { protected set; get; }
    
    // Set when the game server reports Started, i.e. once every player has loaded (or timed out loading).
    // GameStatus can't tell this reliably because the lobby sets Started itself right after launching the game.
    // TODO fix GameStatus?
    public bool MatchStarted { private set; get; }

    public LeaverPenalties LeaverPenalties { get; } = new();

    // Set when an admin ends the game
    private bool EndedByAdmin;

    // Set when an admin ends the game with no result. The game server can't do that, so it ends the game as a tie.
    private bool EndedByAdminWithNoResult;

    // Whether the game has ended with a win or a tie. Losing the game server and an admin ending the game
    // with no result are recorded as a tie, but they are not a result.
    public bool HasResult => !EndedByAdminWithNoResult
                             && GameSummary?.GameResult is GameResult.TieGame or GameResult.TeamAWon or GameResult.TeamBWon;

    // Whether a team has won the game by itself. Ties and games ended by an admin don't count.
    public bool EndedNaturally => !EndedByAdmin
                                  && GameSummary?.GameResult is GameResult.TeamAWon or GameResult.TeamBWon;
    
    public BridgeServerProtocol Server { private set; get; } // TODO check it is set when needed

    public bool IsCancelled => _cancellation.IsCancelled;

    public GameSubType GameSubType { protected set; get; } // can be null

    // The sub types the game's match was made with (SubTypeCatalog), which have the settings of its sub type the client
    // is not sent: the draft's bans, the Elo update's config. A custom game's are the catalog's custom sub types as they
    // were when it was created. Null for a game of sub types that are not the catalog's (solo games).
    public SubTypeSnapshot SubTypeSnapshot { protected set; get; }

    public IReadOnlyDictionary<long, DateTime> QueueEntryTimes { get; protected set; } = new Dictionary<long, DateTime>();

    public string ProcessCode => GameInfo?.GameServerProcessCode;
    public GameStatus GameStatus => GameInfo?.GameStatus ?? GameStatus.None;

    // Draft
    public DraftController Draft { get; private set; }
    public FreelancerResolutionPhaseSubType PhaseSubType => Draft?.PhaseSubType ?? FreelancerResolutionPhaseSubType.UNDEFINED;
    public bool IsDraft => GameSubType?.Mods.Contains(GameSubType.SubTypeMods.RankedFreelancerSelection) ?? false;
    public bool IsDrafting => IsDraft && GameStatus == GameStatus.FreelancerSelecting;

    // The result does not change anyone's Elo (MatchParameters.SkipEloUpdate). The game is still saved to the match
    // history, as an unrated game of its sub type (MatchHistoryDao.MatchEntry.UnratedSubType), which does not count for
    // the confidence of that sub type's Elo (Elo.UpdateConfidence).
    public bool SkipEloUpdate { get; protected set; }

    // Leaving the game is not held against anyone (MatchParameters.SkipQueuePenalties): no queue penalty
    // (QueuePenaltyManager.IssueQueuePenalties), and no dodge reported to the admin log (MatchCancellation).
    public bool SkipQueuePenalties { get; protected set; }

    public void AssignServer(BridgeServerProtocol server)
    {
        if (Server is not null)
        {
            Server.OnGameEnded -= OnGameEnded;
            Server.OnStatusUpdate -= OnStatusUpdate;
            Server.OnGameMetricsUpdate -= OnGameMetricsUpdate;
            Server.OnPlayerDisconnect -= OnPlayerDisconnect;
            Server.OnServerDisconnect -= OnServerDisconnect;
        }

        Server = server;
        // TODO clear on destroy
        if (Server is not null)
        {
            Server.OnGameEnded += OnGameEnded;
            Server.OnStatusUpdate += OnStatusUpdate;
            Server.OnGameMetricsUpdate += OnGameMetricsUpdate;
            Server.OnPlayerDisconnect += OnPlayerDisconnect;
            Server.OnServerDisconnect += OnServerDisconnect;
        }

        log.Info($"{GetType().Name} {GameUtils.GameIdString(GameInfo)} is assigned to server {Server?.Name}");
    }

    public virtual void DisconnectPlayer(long accountId)
    {
        if (Server is null) return;
        GetPlayerInfos(accountId).ForEach(Server.DisconnectPlayer);
    }

    public virtual void OnPlayerDisconnectedFromLobby(long accountId)
    {

    }

    protected void OnGameEnded(BridgeServerProtocol server, LobbyGameSummary summary, LobbyGameSummaryOverrides overrides)
    {
        Finalizer.End(summary);
    }

    // The game server only ends a running match on an admin's request, so a game that isn't running is shut down.
    // It can't end a match with no result either, so that is sent as a tie, while the lobby still treats it
    // as having no result.
    public void AdminEndGame(GameResult gameResult)
    {
        if (GameStatus == GameStatus.Started)
        {
            EndedByAdmin = true;
            if (gameResult == GameResult.NoResult)
            {
                EndedByAdminWithNoResult = true;
                gameResult = GameResult.TieGame;
            }
            Server?.AdminShutdown(gameResult);
        }
        else
        {
            Server?.Shutdown();
        }
    }

    public void AdminClearCooldowns()
    {
        Server?.AdminClearCooldown();
    }

    protected void OnStatusUpdate(BridgeServerProtocol server, GameStatus newStatus)
    {
        log.Info($"Game {GameInfo?.Name} {newStatus}");

        GameInfo.GameStatus = newStatus;

        if (newStatus == GameStatus.Started)
        {
            MatchStarted = true;
        }

        if (GameInfo.GameStatus == GameStatus.Stopped)
        {
            foreach (IClientConnection client in GetClients())
            {
                if (!client.LeaveGame(this))
                {
                    continue;
                }

                if (GameInfo != null)
                {
                    //Unready people when game is finisht
                    ForceMatchmakingQueueNotification forceMatchmakingQueueNotification =
                        new ForceMatchmakingQueueNotification()
                        {
                            Action = ForceMatchmakingQueueNotification.ActionType.Leave,
                            GameType = GameInfo.GameConfig.GameType
                        };
                    client.Send(forceMatchmakingQueueNotification);
                }
            }
        }
    }

    private void OnGameMetricsUpdate(BridgeServerProtocol server, ServerGameMetrics gameMetrics)
    {
        GameMetrics = gameMetrics;
        log.Info($"Game {GameInfo?.Name} Turn {GameMetrics.CurrentTurn}, " +
                 $"{GameMetrics.TeamAPoints}-{GameMetrics.TeamBPoints}, " +
                 $"frame time: {GameMetrics.AverageFrameTime}");
    }

    protected void OnPlayerDisconnect(BridgeServerProtocol server, LobbyServerPlayerInfo playerInfo, LobbySessionInfo sessionInfo)
    {
        log.Info($"{LobbyServerUtils.GetHandle(playerInfo.AccountId)} left game {GameInfo?.GameServerProcessCode}");

        foreach (IClientConnection client in GetClients())
        {
            if (client.AccountId == playerInfo.AccountId)
            {
                client.LeaveGame(this);
                break;
            }
        }

        LobbyServerPlayerInfo lobbyPlayerInfo = GetPlayerInfo(playerInfo.AccountId);
        if (lobbyPlayerInfo != null)
        {
            lock (SlotLock)
            {
                lobbyPlayerInfo.ReplacedWithBots = true;
            }
        }

        _penalties.IssueQueuePenalties(playerInfo.AccountId, this);
    }

    protected async void OnServerDisconnect(BridgeServerProtocol server)
    {
        await Task.Delay(LobbyConfiguration.GetServerReconnectionTimeout(), Time);
        // A cancelled match has ended already: shutting its server down is what disconnects it
        if (Server != server || GameStatus == GameStatus.Stopped || IsCancelled)
        {
            return;
        }

        // If the server doesn't come back, a game that is still being set up can't start,
        // and a launched one ends with no result
        if (GameStatus is >= GameStatus.FreelancerSelecting and <= GameStatus.Launching)
        {
            CancelMatch();
        }
        else
        {
            OnGameEnded(server, null, null);
        }
    }

    protected void StartGame()
    {
        Dictionary<int, LobbySessionInfo> sessionInfos = TeamInfo.TeamPlayerInfo
            .ToDictionary(
                playerInfo => playerInfo.PlayerId,
                playerInfo => Sessions.GetSessionInfo(playerInfo.AccountId) ?? new LobbySessionInfo());  // fallback for bots TODO something smarter

        Server.SendJoinGameRequests(TeamInfo, sessionInfos, GameInfo.GameServerProcessCode);
        Server.LaunchGame(GameInfo, TeamInfo, sessionInfos);
    }

    protected void SetGameStatus(GameStatus status)
    {
        GameStatus oldStatus = GameInfo.GameStatus;
        GameInfo.GameStatus = status;
        if (oldStatus <= GameStatus.FreelancerSelecting && status > GameStatus.FreelancerSelecting)
        {
            UpdateFriendStatuses();
        }
    }

    // TODO there can be multiple
    public LobbyServerPlayerInfo GetPlayerInfo(long accountId)
    {
        return TeamInfo.TeamPlayerInfo.Find(p => p.AccountId == accountId && !p.IsRemoteControlled);
    }
    
    public IEnumerable<LobbyServerPlayerInfo> GetPlayerInfos(long accountId)
    {
        return TeamInfo.TeamPlayerInfo.Where(p => p.AccountId == accountId);
    }

    public LobbyServerPlayerInfo GetPlayerById(int playerId)
    {
        return TeamInfo.TeamPlayerInfo.Find(p => p.PlayerId == playerId);
    }

    // TODO distinct?
    public IEnumerable<long> GetPlayers(Team team)
    {
        return from p in TeamInfo.TeamInfo(team) select p.AccountId;
    }
    
    public IEnumerable<long> GetPlayersDistinct(Team team)
    {
        return GetPlayers(team).Distinct();
    }

    // TODO distinct?
    public IEnumerable<long> GetPlayers()
    {
        return from p in TeamInfo.TeamPlayerInfo select p.AccountId;
    }
    
    public IEnumerable<long> GetPlayersDistinct()
    {
        return GetPlayers().Distinct();
    }

    // No bots, no remote-controlled characters
    // IsAIControlled/IsHumanControlled can't be used, as they also account for ReplacedWithBots.
    public IEnumerable<LobbyServerPlayerInfo> GetHumanPlayerInfos()
    {
        return TeamInfo.TeamPlayerInfo.Where(p =>
            !p.IsNPCBot && !p.IsLoadTestBot && !p.IsRemoteControlled && !p.IsSpectator);
    }

    public List<IClientConnection> GetClients()
    {
        List<IClientConnection> clients = new List<IClientConnection>();

        if (TeamInfo?.TeamPlayerInfo == null)
        {
            return clients;
        }

        HashSet<long> accountIds = new HashSet<long>();
        foreach (LobbyServerPlayerInfo player in TeamInfo.TeamPlayerInfo)
        {
            if (player.IsNPCBot
                || player.ReplacedWithBots
                || accountIds.Contains(player.AccountId))
            {
                continue;
            }
            IClientConnection client = Sessions.GetClientConnection(player.AccountId);
            if (client != null)
            {
                accountIds.Add(client.AccountId);
                clients.Add(client);
            }
        }

        return clients;
    }

    protected void ForceReady()
    {
        SetReadyState(TeamInfo.TeamPlayerInfo, ReadyState.Ready);
    }

    public void ForceUnReady()
    {
        SetReadyState(TeamInfo.TeamPlayerInfo, ReadyState.Unknown);
    }

    private void SetReadyState(List<LobbyServerPlayerInfo> slots, ReadyState readyState)
    {
        lock (SlotLock)
        {
            slots.ForEach(p => p.ReadyState = readyState);
        }
    }

    public virtual void OnAccountVisualsUpdated(long accountId)
    {
        LobbyServerPlayerInfo serverPlayerInfo = GetPlayerInfo(accountId);
        PersistedAccountData account = Accounts.GetAccount(accountId);
        if (account != null)
        {
            lock (SlotLock)
            {
                serverPlayerInfo.TitleID = account.AccountComponent.SelectedTitleID;
                serverPlayerInfo.TitleLevel = account.AccountComponent.TitleLevels.GetValueOrDefault(account.AccountComponent.SelectedTitleID, 1);
                serverPlayerInfo.BannerID = account.AccountComponent.SelectedBackgroundBannerID;
                serverPlayerInfo.EmblemID = account.AccountComponent.SelectedForegroundBannerID;
                serverPlayerInfo.RibbonID = account.AccountComponent.SelectedRibbonID;
            }
        }
    }

    public int OnPlayerUsedGGPack(long accountId)
    {
        lock (ggPackLock)
        {
            Dictionary<long, int> ggPackUsedAccountIDs = new Dictionary<long, int>(GameInfo.ggPackUsedAccountIDs);
            int count = ggPackUsedAccountIDs.GetValueOrDefault(accountId) + 1;
            ggPackUsedAccountIDs[accountId] = count;
            GameInfo.ggPackUsedAccountIDs = ggPackUsedAccountIDs;
            return count;
        }
    }

    protected virtual void SendGameAssignmentNotification(MatchPlayerData data, bool reconnection = false)
    {
        LobbyServerPlayerInfo playerInfo = GetPlayerInfo(data.AccountId);
        GameAssignmentNotification notification = new GameAssignmentNotification
        {
            GameInfo = BuildGameInfo(GameInfo.GameConfig.GameType, GameInfo.GameConfig.SubTypes, data.SubTypeIndex, GameInfo.GameStatus),
            GameResult = GameInfo.GameResult,
            Observer = false,
            PlayerInfo = LobbyPlayerInfo.FromServer(playerInfo, 0, new MatchmakingQueueConfig()),
            Reconnection = reconnection,
            GameplayOverrides = GameConfig.GetGameplayOverrides()
        };

        Notifier.Send(data.AccountId, notification);
    }

    public void SendGameInfoNotifications()
    {
        if (GameInfo is null)
        {
            log.Warn($"Attempting to send game info notifications before creating game info!");
            return;
        }

        GameInfo.ActivePlayers = TeamInfo.TeamPlayerInfo.Count;
        GameInfo.UpdateTimestamp = UtcNow.Ticks;
        foreach (long player in GetPlayersDistinct())
        {
            IClientConnection playerConnection = Sessions.GetClientConnection(player);
            if (playerConnection != null && playerConnection.CurrentGame == this)
            {
                SendGameInfo(playerConnection);
            }
        }
    }

    public void SendGameInfo(IClientConnection playerConnection, GameStatus gamestatus = GameStatus.None)
    {
        // TODO do not mutate on send
        if (gamestatus != GameStatus.None)
        {
            GameInfo.GameStatus = gamestatus;
        }

        // TODO we need a common way to track these personalized subtype bits
        var gameInfo = GameInfo.Clone();
        var player = Players.FirstOrDefault(d => d.AccountId == playerConnection.AccountId);
        if (player != null && gameInfo.GameConfig.InstanceSubTypeBit != (ushort)(1 << player.SubTypeIndex))
        {
            // The player is shown the sub type they queued for (an asymmetric one), on a config of their own: the clone
            // shares the game's, whose sub type is what the game is to its match history, the Elo update and the game
            // server
            gameInfo.GameConfig = gameInfo.GameConfig.Clone();
            gameInfo.GameConfig.InstanceSubTypeBit = (ushort)(1 << player.SubTypeIndex);
        }

        LobbyServerPlayerInfo playerInfo = GetPlayerInfo(playerConnection.AccountId);
        GameInfoNotification notification = new GameInfoNotification
        {
            GameInfo = gameInfo,
            TeamInfo = LobbyTeamInfo.FromServer(TeamInfo, 0, new MatchmakingQueueConfig()),
            PlayerInfo = LobbyPlayerInfo.FromServer(playerInfo, 0, new MatchmakingQueueConfig())
        };

        playerConnection.Send(notification);
    }

    protected virtual void SendGameAssignmentNotification(long accountId, bool reconnection = false)
    {
        var player = Players.FirstOrDefault(p => p.AccountId == accountId);
        if (player is null)
        {
            log.Error($"Failed to send game assignment to {LobbyServerUtils.GetHandle(accountId)}");
            return;
        }
        SendGameAssignmentNotification(player, reconnection);
    }

    public virtual void SetPlayerReady(long accountId)
    {
        SetReadyState([GetPlayerInfo(accountId)], ReadyState.Ready);
    }

    public virtual void SetPlayerUnReady(long accountId)
    {
        SetReadyState([GetPlayerInfo(accountId)], ReadyState.Unknown);
    }

    // Cancels the match if the game server or a player is gone
    protected bool CheckIfAllParticipantsAreConnected() => _cancellation.CheckParticipantsConnected();

    protected void CancelMatch(string dodgerHandle = null, long? dodgerAccountId = null) =>
        _cancellation.Cancel(dodgerHandle, dodgerAccountId);

    public virtual void Terminate()
    {
        log.Info($"Terminating {ProcessCode}");
        Server?.Shutdown();
        Games.UnregisterGame(ProcessCode);
    }

    // The lobby shuts down (IGameRegistry.StopAllGames)
    internal void StopForShutdown() => Finalizer.StopForShutdown();

    // Protected for a test's game that stands in for its game server (EventGame)
    protected void RaiseGameFinished()
    {
        if (!HasBegun)
        {
            return;
        }

        if (!Interlocked.Exchange(ref _finished, true))
        {
            OnGameFinished.InvokeEach(this, $"Error in {nameof(OnGameFinished)} handler");
        }
    }

    // Whether the game has begun: one that has not ends without raising OnGameFinished
    protected virtual bool HasBegun => true;

    // isCharacterDataUpdate: the update changes character data (skin, cards, mods, etc.)
    // errorMessage: reason for the client when the update is rejected
    public abstract bool UpdateCharacterInfo(
        long accountId,
        LobbyCharacterInfo characterInfo,
        LobbyPlayerInfoUpdate update,
        bool isCharacterDataUpdate,
        out string errorMessage);

    public bool ReconnectPlayer(IClientConnection conn)
    {
        LobbyServerPlayerInfo playerInfo = GetPlayerInfo(conn.AccountId);
        var playerData = Players.FirstOrDefault(p => p.AccountId == conn.AccountId);
        if (playerInfo == null || playerData == null)
        {
            log.Error($"Cannot reconnect player {LobbyServerUtils.GetHandle(conn.AccountId)} to {ProcessCode}");
            return false;
        }

        conn.JoinGame(this);
        lock (SlotLock)
        {
            playerInfo.ReplacedWithBots = false;
        }
        SendGameAssignmentNotification(playerData, true);
        conn.OnStartGame(this);
        SendGameInfo(conn);
        Server.StartGameForReconnection(conn.AccountId);

        return true;
    }

    // Runs a start flow. One that throws would leave the players in character select until they leave,
    // so it is logged and the match is cancelled, as SoloGame does. The returned task does not fault.
    protected async Task RunStartFlow(Func<Task> startFlow) // TODO get rid of the argument, move it to class level?
    {
        try
        {
            await startFlow();
        }
        catch (Exception e)
        {
            log.Error($"Failed to start {GetType().Name} {ProcessCode}", e);
            try
            {
                CancelMatch();
            }
            catch (Exception cancelError)
            {
                log.Error($"Failed to cancel {ProcessCode}", cancelError);
            }
        }
    }

    // Add RankedFreelancerSelection in any of the GameSubTypes to enable drafting
    protected Task RunDraft()
    {
        return IsDraft ? CreateDraft().RunAsync() : Task.CompletedTask;
    }

    internal DraftController CreateDraft()
    {
        Draft = new DraftController(this, Time);
        return Draft;
    }

    IReadOnlyList<LobbyServerPlayerInfo> IDraftHost.Roster => [.. TeamInfo.TeamAPlayerInfo, .. TeamInfo.TeamBPlayerInfo];

    LobbyServerPlayerInfo IDraftHost.GetMainSlot(long accountId) => GetPlayerInfo(accountId);

    CancellationToken IDraftHost.CancellationToken => _cancellation.Token;

    bool IDraftHost.HasBans => SubTypeSnapshot?.HasBans(GameSubType.LocalizedName) ?? false;

    DraftTimeouts IDraftHost.Timeouts => new(
        Ban1: GameInfo.SelectSubPhaseBan1Timeout,
        Ban2: GameInfo.SelectSubPhaseBan2Timeout,
        Pick: GameInfo.SelectSubPhaseFreelancerSelectTimeout,
        Trade: GameInfo.SelectSubPhaseTradeTimeout);

    bool IDraftHost.CheckParticipantsConnected() => CheckIfAllParticipantsAreConnected();

    void IDraftHost.CancelMatch(string dodgerHandle, long? dodgerAccountId) => CancelMatch(dodgerHandle, dodgerAccountId);

    void IDraftHost.SendDraftSnapshot(FreelancerResolutionPhaseSubType phase, RankedResolutionPhaseData data)
    {
        GetClients().ForEach(c =>
        {
            if (c.CurrentGame != this)
            {
                return;
            }

            LobbyServerPlayerInfo player = GetPlayerInfo(c.AccountId);

            // Clone the data for each player to prevent data sharing between players
            RankedResolutionPhaseData rankedResolutionPhaseDataClone = data.Clone();

            // Client always thinks they are TeamA! we need to swap values if we are TeamB (this was a funny one to figure out)
            // Server side we already check if players are in TeamA or TeamB so we are fine
            if (player.TeamId == Team.TeamB)
            {
                // Swap EnemyBans and FriendlyBans
                (rankedResolutionPhaseDataClone.EnemyBans, rankedResolutionPhaseDataClone.FriendlyBans) =
                    (rankedResolutionPhaseDataClone.FriendlyBans, rankedResolutionPhaseDataClone.EnemyBans);

                // Swap EnemyTeamSelections and FriendlyTeamSelections
                (rankedResolutionPhaseDataClone.EnemyTeamSelections, rankedResolutionPhaseDataClone.FriendlyTeamSelections) =
                    (rankedResolutionPhaseDataClone.FriendlyTeamSelections, rankedResolutionPhaseDataClone.EnemyTeamSelections);
            }

            c.Send(new EnterFreelancerResolutionPhaseNotification()
            {
                SubPhase = phase,
                RankedData = rankedResolutionPhaseDataClone,
            });
        });
    }

    void IDraftHost.SetCharacters(IReadOnlyDictionary<int, CharacterType> characters)
    {
        List<(LobbyServerPlayerInfo Slot, LobbyCharacterInfo CharacterInfo)> changes = characters
            .Select(selection =>
            {
                LobbyServerPlayerInfo slot = GetPlayerById(selection.Key);
                return (slot, GetDraftedCharacterInfo(slot, selection.Value));
            })
            .ToList();

        lock (SlotLock)
        {
            foreach ((LobbyServerPlayerInfo slot, LobbyCharacterInfo characterInfo) in changes)
            {
                if (slot.IsAIControlled)
                {
                    // Update bots handle
                    slot.Handle = characterInfo.CharacterType.ToString();
                }
                slot.CharacterInfo = characterInfo;
            }
        }
    }

    private LobbyCharacterInfo GetDraftedCharacterInfo(LobbyServerPlayerInfo slot, CharacterType characterType)
    {
        if (!slot.IsAIControlled)
        {
            PersistedAccountData account = Accounts.GetAccount(slot.AccountId);
            return LobbyCharacterInfo.Of(account.CharacterData[characterType]);
        }

        return PvpRosterBuilder.GetDefaultCharacterInfo(characterType);
    }

    Lock ICharacterSelectionHost.SlotLock => SlotLock;

    void ICharacterSelectionHost.SendGameInfo(IClientConnection client) => SendGameInfo(client);

    bool ICancellationHost.IsServerConnected()
    {
        if (Server is null)
        {
            log.Error($"Failed to find server reserved for game {GameInfo.Name}");
            return false;
        }
        if (!Server.IsConnected)
        {
            log.Error($"Server {Server.URI} reserved for game {GameInfo.Name} has disconnected");
            return false;
        }
        return true;
    }

    bool ICancellationHost.IsPlaying(IClientConnection client) => client.CurrentGame == this;

    bool ICancellationHost.TakeOut(IClientConnection client) => client.LeaveGame(this);

    void ICancellationHost.UpdateFriendStatuses() => UpdateFriendStatuses();

    void ICancellationHost.EndCancelled() => Finalizer.EndCancelled();

    string IFinalizationHost.ServerName => Server?.Name;

    string IFinalizationHost.ServerAddress => Server?.URI;

    string IFinalizationHost.ServerBuildVersion => Server?.BuildVersion;

    LobbyGameSummary IFinalizationHost.GameSummary
    {
        get => GameSummary;
        set => GameSummary = value;
    }

    DateTime IFinalizationHost.StopTime
    {
        get => StopTime;
        set => StopTime = value;
    }

    void IFinalizationHost.RaiseGameFinished() => RaiseGameFinished();

    protected void UpdateFriendStatuses()
    {
        foreach (IClientConnection client in GetClients())
        {
            if (client is not null && client.IsConnected)
            {
                client.BroadcastRefreshFriendList();
            }
        }
    }

    protected LobbyGameInfo BuildGameInfo(GameType gameType, List<GameSubType> gameSubTypes, int subTypeIndex, GameStatus gameStatus)
    {
        GameSubType subType = gameSubTypes[subTypeIndex];

        TimeSpan? turnTime = Players
            .Select(p => p.SubTypeIndex)
            .Select(i => gameSubTypes[i].GameOverrides.TurnTimeSpan)
            .Max();
        if (turnTime != null)
        {
            subType.GameOverrides.TurnTimeSpan = turnTime;
        }

        return new LobbyGameInfo
        {
            AcceptedPlayers = TeamInfo.TeamPlayerInfo.Count(p => p.IsReady),
            AcceptTimeout = new TimeSpan(0, 0, 0),
            SelectTimeout = TimeSpan.FromSeconds(30),
            LoadoutSelectTimeout = TimeSpan.FromSeconds(30),
            SelectSubPhaseBan1Timeout = TimeSpan.FromSeconds(60),
            SelectSubPhaseBan2Timeout = TimeSpan.FromSeconds(30),
            SelectSubPhaseFreelancerSelectTimeout = TimeSpan.FromSeconds(30),
            SelectSubPhaseTradeTimeout = TimeSpan.FromSeconds(15),
            ActiveHumanPlayers = TeamInfo.TeamPlayerInfo.Count(p => p.IsHumanControlled),
            ActivePlayers = TeamInfo.TeamPlayerInfo.Count,
            CreateTimestamp = UtcNow.Ticks,
            GameConfig = new LobbyGameConfig
            {
                GameOptionFlags = GameOptionFlag.NoInputIdleDisconnect,
                GameServerShutdownTime = -1,
                GameType = gameType,
                InstanceSubTypeBit = (ushort)(1 << subTypeIndex),
                IsActive = true,
                Map = Map,
                ResolveTimeoutLimit = 1600, // TODO ?
                RoomName = "",
                Spectators = 0,
                SubTypes = gameSubTypes,
                TeamABots = subType.TeamABots, // TODO update with actual values (for antisocial)?
                TeamAPlayers = subType.TeamAPlayers,
                TeamBBots = subType.TeamBBots,
                TeamBPlayers = subType.TeamBPlayers,
            },
            GameResult = GameResult.NoResult,
            GameServerAddress = GetGameServerURI(),
            GameServerProcessCode = GetGameServerProcessCode(),
            GameStatus = gameStatus,
        };
    }
    

    protected virtual string GetGameServerProcessCode()
    {
        return Server.ProcessCode;
    }

    protected virtual string GetGameServerURI()
    {
        return Server.URI;
    }
}