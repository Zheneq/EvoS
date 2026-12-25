using CentralServer.LobbyServer.Gamemode;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.CustomGames;

public class CustomGame : Game
{
    private static readonly ILog log = LogManager.GetLogger(typeof(CustomGame));

    private const bool AllowBots = true;
    
    public readonly long Owner;

    private readonly ICustomGameHost _host;
    private readonly CustomGameSelection _selection;
    private readonly IServerPool _servers;

    // host: the manager that lists the game
    // teamA: the owner's group
    // subTypes: the catalog's custom sub types, which have the settings of the game's sub type the client is not sent; the
    // client sends the sub type back with the game's config, and the game finds them by its name
    public CustomGame(
        ICustomGameHost host,
        long accountId,
        IReadOnlyList<long> teamA,
        LobbyGameConfig gameConfig,
        SubTypeSnapshot subTypes,
        IServerPool servers,
        ISessionRegistry sessions,
        IClientNotifier notifier,
        IGameRegistry games,
        IQueuePenaltyManager penalties,
        IQueuePriorityManager priority,
        AccountDao accounts,
        MatchHistoryDao history,
        IGameReports reports,
        TimeProvider time)
        : base(FinalizationPolicy.Custom, sessions, notifier, games, penalties, priority, accounts, history, reports, time)
    {
        _host = host;
        _servers = servers;
        Owner = accountId;
        _selection = new CustomGameSelection(this, accountId);
        SubTypeSnapshot = subTypes;
        // Name = $"CG-{LobbyServerUtils.GetHandle(accountId)}";

        LobbyGameInfo lobbyGameInfo = new LobbyGameInfo
        {
            AcceptedPlayers = teamA.Count,
            AcceptTimeout = new TimeSpan(0, 0, 0),
            SelectTimeout = TimeSpan.FromSeconds(30),
            LoadoutSelectTimeout = TimeSpan.FromSeconds(30),
            SelectSubPhaseBan1Timeout = TimeSpan.FromSeconds(60),
            SelectSubPhaseBan2Timeout = TimeSpan.FromSeconds(30),
            SelectSubPhaseFreelancerSelectTimeout = TimeSpan.FromSeconds(30),
            SelectSubPhaseTradeTimeout = TimeSpan.FromSeconds(30),
            ActiveHumanPlayers = teamA.Count,
            ActivePlayers = teamA.Count,
            CreateTimestamp = UtcNow.Ticks,
            GameConfig = gameConfig,
            GameResult = GameResult.NoResult,
            GameStatus = GameStatus.Assembling,
            GameServerProcessCode = GetGameServerProcessCode(),
        };
        lobbyGameInfo.GameConfig.GameType = GameType.Custom;
        GameSubType = gameConfig.SubTypes.ElementAtOrDefault(0);
        Map = gameConfig.Map;

        LobbyServerTeamInfo teamInfo = new LobbyServerTeamInfo()
        {
            TeamPlayerInfo = new List<LobbyServerPlayerInfo>()
        };

        int playerId = 1;
        foreach (long groupAccountId in teamA)
        {
            PersistedAccountData playerAccount = Accounts.GetAccount(groupAccountId);
            LobbyServerPlayerInfo teamPlayerInfo = LobbyServerPlayerInfo.Of(playerAccount);
            teamPlayerInfo.ReadyState = ReadyState.Unknown;
            teamPlayerInfo.TeamId = Team.TeamA;
            teamPlayerInfo.PlayerId = playerId++;
            teamPlayerInfo.Handle = playerAccount.Handle;
            teamPlayerInfo.IsGameOwner = groupAccountId == accountId;
            teamInfo.TeamPlayerInfo.Add(teamPlayerInfo);
        }

        TeamInfo = teamInfo;
        GameInfo = lobbyGameInfo;

        foreach (long groupAccountId in teamA)
        {
            if (Notifier.IsOnline(groupAccountId))
            {
                SendGameAssignmentNotification(groupAccountId);
            }
        }
    }

    protected sealed override string GetGameServerProcessCode()
    {
        return $"CustomGame-{Guid.NewGuid()}";
    }

    protected override string GetGameServerURI()
    {
        return "";
    }

    // In its lobby (Assembling), its players are only gathering for the game: it begins once it is started
    // (StartCustomGameAsync)
    protected override bool HasBegun => GameStatus != GameStatus.Assembling;

    public override void Terminate()
    {
        base.Terminate();
        foreach (LobbyServerPlayerInfo playerCheck in TeamInfo.TeamPlayerInfo)
        {
            if (playerCheck.AccountId == 0) continue;
            
            IClientConnection playerConnection = Sessions.GetClientConnection(playerCheck.AccountId);
            if (playerConnection?.CurrentGame == this)
            {
                playerConnection.LeaveGame(this);
            }
        }
    }
    
    // TODO HACK - BuildGameInfo currently doesn't work for custom
    protected sealed override void SendGameAssignmentNotification(long accountId, bool reconnection = false)
    {
        LobbyServerPlayerInfo playerInfo = GetPlayerInfo(accountId);
        GameAssignmentNotification notification = new GameAssignmentNotification
        {
            GameInfo = GameInfo,
            GameResult = GameInfo.GameResult,
            Observer = false,
            PlayerInfo = LobbyPlayerInfo.FromServer(playerInfo, 0, new MatchmakingQueueConfig()),
            Reconnection = reconnection,
            GameplayOverrides = GameConfig.GetGameplayOverrides()
        };

        Notifier.Send(accountId, notification);
    }

    // TODO HACK - BuildGameInfo currently doesn't work for custom
    protected override void SendGameAssignmentNotification(MatchPlayerData data, bool reconnection = false)
    {
        LobbyServerPlayerInfo playerInfo = GetPlayerInfo(data.AccountId);
        GameAssignmentNotification notification = new GameAssignmentNotification
        {
            GameInfo = GameInfo,
            GameResult = GameInfo.GameResult,
            Observer = false,
            PlayerInfo = LobbyPlayerInfo.FromServer(playerInfo, 0, new MatchmakingQueueConfig()),
            Reconnection = reconnection,
            GameplayOverrides = GameConfig.GetGameplayOverrides()
        };

        Notifier.Send(data.AccountId, notification);
    }

    public override bool UpdateCharacterInfo(
        long accountId,
        LobbyCharacterInfo characterInfo,
        LobbyPlayerInfoUpdate update,
        bool isCharacterDataUpdate,
        out string errorMessage) =>
        _selection.UpdateCharacterInfo(accountId, characterInfo, update, isCharacterDataUpdate, out errorMessage);

    public void BalanceTeams(List<BalanceTeamSlot> slots)
    {
        Dictionary<long, PersistedAccountData> accounts = TeamInfo.TeamPlayerInfo
            .Where(p => p.AccountId != 0 && p.ControllingPlayerId == 0)
            .ToDictionary(p => p.AccountId, p => Accounts.GetAccount(p.AccountId));
        lock (SlotLock)
        {
            TeamInfo = CreateBalancedTeamInfo(slots, accounts);
        }
        SendGameInfoNotifications();
        _host.NotifyUpdate();
    }

    // TODO slots are not used
    // TODO bots are removed
    private LobbyServerTeamInfo CreateBalancedTeamInfo(
        List<BalanceTeamSlot> slots, IReadOnlyDictionary<long, PersistedAccountData> accounts)
    {
        LobbyServerTeamInfo teamInfo = new LobbyServerTeamInfo()
        {
            TeamPlayerInfo = new List<LobbyServerPlayerInfo>()
        };

        int counter = 0;

        foreach (LobbyServerPlayerInfo player in TeamInfo.TeamPlayerInfo)
        {
            if (player.AccountId != 0 && player.ControllingPlayerId == 0)
            {
                // Not found: they joined since
                PersistedAccountData account = accounts.GetValueOrDefault(player.AccountId)
                                               ?? Accounts.GetAccount(player.AccountId);
                LobbyServerPlayerInfo playerInfo = LobbyServerPlayerInfo.Of(account);

                playerInfo.TeamId = player.TeamId == Team.Spectator ? player.TeamId : counter % 2 == 0 ? Team.TeamA : Team.TeamB;

                playerInfo.IsNPCBot = false;
                playerInfo.IsGameOwner = player.IsGameOwner;
                playerInfo.PlayerId = teamInfo.TeamPlayerInfo.Count + 1;
                playerInfo.ReadyState = ReadyState.Unknown;
                playerInfo.CharacterInfo = player.CharacterInfo;
                teamInfo.TeamPlayerInfo.Add(playerInfo);

                counter++;
            }
        }
        return teamInfo;
    }

    private LobbyServerTeamInfo CreateTeamInfo(LobbyTeamInfo originalTeamInfo)
    {
        LobbyServerTeamInfo teamInfo = new LobbyServerTeamInfo()
        {
            TeamPlayerInfo = new List<LobbyServerPlayerInfo>()
        };

        foreach (LobbyPlayerInfo player in originalTeamInfo.TeamPlayerInfo)
        {
            if (player.AccountId != 0 && player.ControllingPlayerId == 0)
            {
                PersistedAccountData account = Accounts.GetAccount(player.AccountId);
                LobbyServerPlayerInfo playerInfo = LobbyServerPlayerInfo.Of(account);
                playerInfo.TeamId = player.TeamId;
                playerInfo.IsNPCBot = false;
                playerInfo.IsGameOwner = player.IsGameOwner;
                playerInfo.PlayerId = teamInfo.TeamPlayerInfo.Count + 1;
                playerInfo.ReadyState = player.ReadyState;
                playerInfo.CharacterInfo = player.CharacterInfo;
                playerInfo.CustomGameVisualSlot = player.CustomGameVisualSlot;
                teamInfo.TeamPlayerInfo.Add(playerInfo);
            }
        }

        foreach (LobbyPlayerInfo player in originalTeamInfo.TeamPlayerInfo)
        {
            bool isProxy = player.AccountId != 0 && player.ControllingPlayerId != 0;
            bool isBot = player.AccountId == 0 && player.ControllingPlayerId == 0;
            bool isRealPlayer = player.AccountId != 0 && player.ControllingPlayerId == 0;
            if (isProxy || isBot && !AllowBots)
            {
                LobbyServerPlayerInfo controllingPlayer;

                if (isProxy)
                {
                    // use specified controller player
                    LobbyPlayerInfo lobbyPlayerInfo = originalTeamInfo.TeamPlayerInfo
                        .Find(p => p.PlayerId == player.ControllingPlayerId);
                    if (lobbyPlayerInfo is null)
                    {
                        log.Error($"Failed to find controlling player for {player.PlayerId} ({player.CharacterType})");
                        continue;
                    }
                    long controllingPlayerAccountId = lobbyPlayerInfo.AccountId;
                    controllingPlayer = teamInfo.TeamPlayerInfo.Find(p => p.AccountId == controllingPlayerAccountId);
                }
                else
                {
                    // get any real player on the same team or just any real player
                    controllingPlayer =
                        teamInfo.TeamPlayerInfo.FirstOrDefault(p => p.TeamId == player.TeamId)
                        ?? teamInfo.TeamPlayerInfo.FirstOrDefault();
                }
                
                if (controllingPlayer == null)
                {
                    log.Error($"Failed to find controlling player for {player.PlayerId} ({player.CharacterType}) (isProxy={isProxy})");
                    continue;
                }
                PersistedAccountData account = Accounts.GetAccount(controllingPlayer.AccountId);

                LobbyServerPlayerInfo playerInfo = LobbyServerPlayerInfo.Of(account);
                playerInfo.ReadyState = controllingPlayer.ReadyState;
                playerInfo.IsGameOwner = false;
                playerInfo.TeamId = player.TeamId;
                playerInfo.PlayerId = teamInfo.TeamPlayerInfo.Count + 1;
                playerInfo.IsNPCBot = false;
                playerInfo.Handle = controllingPlayer.Handle;
                playerInfo.CharacterInfo = LobbyCharacterInfo.Of(account.CharacterData[player.CharacterType]);
                playerInfo.ControllingPlayerId = controllingPlayer.PlayerId;
                playerInfo.ControllingPlayerInfo = controllingPlayer;
                playerInfo.CustomGameVisualSlot = player.CustomGameVisualSlot;
                playerInfo.Difficulty = player.Difficulty;
                controllingPlayer.ProxyPlayerIds.Add(playerInfo.PlayerId);
                teamInfo.TeamPlayerInfo.Add(playerInfo);

            }
            else if (isBot)
            {
                LobbyServerPlayerInfo playerInfo = new LobbyServerPlayerInfo
                {
                    ReadyState = ReadyState.Ready,
                    IsGameOwner = false,
                    TeamId = player.TeamId,
                    PlayerId = teamInfo.TeamPlayerInfo.Count + 1,
                    IsNPCBot = true,
                    Handle = player.Handle,
                    CharacterInfo = LobbyCharacterInfo.Of(
                        new PersistedCharacterData(player.CharacterType), 
                        EvoS.DirectoryServer.Character.CharacterManager.GetCharacterComponent(0, player.CharacterType)),
                    ControllingPlayerId = 0,
                    ControllingPlayerInfo = null,
                    CustomGameVisualSlot = player.CustomGameVisualSlot,
                    Difficulty = player.Difficulty,
                    BotCanTaunt = player.BotCanTaunt,
                };
                teamInfo.TeamPlayerInfo.Add(playerInfo);
            }
            else if (!isRealPlayer)
            {
                log.Error($"Player {player.PlayerId} ({player.CharacterType}) is neither a real player, nor a bot, nor a proxy");
            }
        }
        return teamInfo;
    }

    // Players come and go while the game is in its lobby, so a change of the roster (TeamInfo.TeamPlayerInfo) builds a new
    // list and swaps it in under the slot lock: other threads go through the list without it.

    // spectateIfFull: take a spectator slot if the teams are full
    // Returns false if there is no free slot
    public bool Join(long accountId, bool asSpectator, bool spectateIfFull = false)
    {
        PersistedAccountData newAccount = Accounts.GetAccount(accountId);
        LobbyServerPlayerInfo newPlayerInfo = LobbyServerPlayerInfo.Of(newAccount);
        newPlayerInfo.IsNPCBot = false;
        newPlayerInfo.IsGameOwner = false;

        lock (SlotLock)
        {
            if (!asSpectator && spectateIfFull && !HasFreeSlot(false))
            {
                asSpectator = true;
            }
            if (!HasFreeSlot(asSpectator))
            {
                return false;
            }

            List<LobbyServerPlayerInfo> roster = TeamInfo.TeamPlayerInfo;
            newPlayerInfo.TeamId = asSpectator
                ? Team.Spectator
                : TeamInfo.TeamAPlayerInfo.Count() >= GameInfo.GameConfig.TeamAPlayers
                    ? Team.TeamB
                    : Team.TeamA;
            // Not by the number of players: after one has left, that can be the id of one who is still here
            newPlayerInfo.PlayerId = roster.Select(p => p.PlayerId).DefaultIfEmpty().Max() + 1;
            TeamInfo.TeamPlayerInfo = [.. roster, newPlayerInfo];
        }

        SendGameAssignmentNotification(accountId);

        return true;
    }

    private bool HasFreeSlot(bool asSpectator)
    {
        LobbyGameConfig gameConfig = GameInfo.GameConfig;
        return asSpectator
            ? TeamInfo.SpectatorInfo.Count() < gameConfig.Spectators
            : TeamInfo.TeamAPlayerInfo.Count() + TeamInfo.TeamBPlayerInfo.Count() < gameConfig.TotalPlayers;
    }

    private void RemoveFromRoster(long accountId)
    {
        lock (SlotLock)
        {
            TeamInfo.TeamPlayerInfo = TeamInfo.TeamPlayerInfo.Where(p => p.AccountId != accountId).ToList();
        }
    }

    public void UpdateGameInfo(LobbyGameInfo gameInfo, LobbyTeamInfo teamInfo)
    {
        // Check if player is kicked
        foreach (LobbyServerPlayerInfo player in TeamInfo.TeamPlayerInfo)
        {
            if (player.AccountId != 0 && teamInfo.TeamPlayerInfo.All(u => u.AccountId != player.AccountId))
            {
                log.Info($"Player {player.AccountId} was kicked from the game {ProcessCode}");
                Notifier.Send(player.AccountId, new GameAssignmentNotification
                {
                    GameInfo = null,
                    GameResult = GameResult.ClientKicked,
                    Reconnection = false
                });
                Sessions.GetClientConnection(player.AccountId)?.LeaveGame(this);
            }
        }
        
        LobbyServerTeamInfo roster = CreateTeamInfo(teamInfo);
        lock (SlotLock)
        {
            TeamInfo = roster;
            _selection.CheckIfAllSelected();
        }
        GameInfo.GameConfig = gameInfo.GameConfig;
        ForceUnReady();

        SendGameInfoNotifications();
        _host.NotifyUpdate();
    }

    public override void DisconnectPlayer(long accountId)
    {
        base.DisconnectPlayer(accountId);
        OnPlayerLeft(accountId);
    }

    public override void OnPlayerDisconnectedFromLobby(long accountId)
    {
        OnPlayerLeft(accountId);
    }

    private void OnPlayerLeft(long accountId)
    {
        if (GameStatus > GameStatus.Launching)
        {
            return;
        }
        if (GameStatus >= GameStatus.FreelancerSelecting)
        {
            OnPlayerLeftNotYetLaunchedGame(accountId);
            return;
        }
        if (accountId == Owner)
        {
            log.Info($"Owner Left Game kicking all players");
            DisperseCustomGame(GameResult.OwnerLeft, accountId);

            _host.DeleteGame(Owner);
            Terminate();

            return;
        }
        
        RemoveFromRoster(accountId);

        if (TeamInfo.TeamPlayerInfo.Count > 0)
        {
            SendGameInfoNotifications();
        }
        else
        {
            // No players left remove server
            _host.DeleteGame(Owner);
        }
        _host.NotifyUpdate();
    }

    // Nobody can rejoin a game that hasn't launched, and the draft and the start flow go by the roster it started
    // with, so a player who leaves cancels the game, as in PvP. A spectator just goes: the game server must not
    // wait for them.
    private void OnPlayerLeftNotYetLaunchedGame(long accountId)
    {
        LobbyServerPlayerInfo playerInfo = GetPlayerInfo(accountId);
        if (playerInfo is null)
        {
            return;
        }
        if (playerInfo.IsSpectator)
        {
            RemoveFromRoster(accountId);
            SendGameInfoNotifications();
            return;
        }
        CancelMatch(playerInfo.Handle, accountId);
    }

    private void DisperseCustomGame(GameResult gameResult, long accountIdToIgnore = 0)
    {
        foreach (LobbyServerPlayerInfo playerCheck in TeamInfo.TeamPlayerInfo)
        {
            IClientConnection playerConnection = Sessions.GetClientConnection(playerCheck.AccountId);

            if (playerConnection is null)
            {
                continue;
            }
            
            if (accountIdToIgnore > 0 && playerCheck.AccountId != accountIdToIgnore)
            {
                playerConnection.Send(new GameAssignmentNotification
                {
                    GameInfo = null,
                    GameResult = gameResult,
                    Reconnection = false
                });
            }
            playerConnection.LeaveGame(this);
        }
    }

    public override void SetPlayerReady(long accountId)
    {
        base.SetPlayerReady(accountId);
        SendGameInfoNotifications();
        CheckCustomGameStart();
    }

    public override void SetPlayerUnReady(long accountId)
    {
        base.SetPlayerUnReady(accountId);
        SendGameInfoNotifications();
    }

    private void CheckCustomGameStart()
    {
        LobbyServerTeamInfo teamInfo = TeamInfo;
        bool allAreReady = !teamInfo.TeamPlayerInfo.Any(u => !u.IsReady && !u.IsSpectator);

        if (allAreReady && GameInfo.GameConfig.TotalHumanPlayers == (teamInfo.TeamAPlayerInfo.Count() + teamInfo.TeamBPlayerInfo.Count()))
        {
            StartCustomGame();
        }
    }

    private void StartCustomGame()
    {
        if (!_host.Enabled)
        {
            log.Info("Custom games are currently disabled");
            OnFailedToStart(LocalizationPayload.Create("DisabledByAdmin@Matchmaking"));
            return;
        }
        
        log.Info($"Starting Custom game...");

        // Get a server
        BridgeServerProtocol server = _servers.GetServer(true);
        if (server == null)
        {
            log.Info($"No available server for Custom game mode");
            OnFailedToStart(LocalizationPayload.Create("FailedStartGameServer@Frontend"));
            return;
        }
        
        // Remove custom game server
        _host.DeleteGame(Owner);

        AssignServer(server);
        BuildGameInfoCustomGame(GameInfo);
        if (!Games.RegisterGame(ProcessCode, this))
        {
            log.Info($"Failed to register custom game");
            CancelMatch();
            return;
        }
        _ = StartCustomGameAsync();
    }

    private void OnFailedToStart(LocalizationPayload msg)
    {
        GetClients().ForEach(c => c?.SendSystemMessage(msg));
        ForceUnReady();
        SendGameInfoNotifications();
    }

    public Task StartCustomGameAsync() => RunStartFlow(StartCustomGameFlowAsync);

    private async Task StartCustomGameFlowAsync()
    {
        // this all loads me into a custom game
        TeamInfo.TeamPlayerInfo.ForEach(p => log.Info($"Player {p.AccountId} is on team {p.TeamId}"));

        // Assign all users to the new Current Server
        GetClients().ForEach(c => c.JoinGame(this));

        // Assign players to game
        SetGameStatus(GameStatus.FreelancerSelecting);
        GetClients().ForEach(client => SendGameAssignmentNotification(client.AccountId));
        GetClients().ForEach(client => client.OnGameAssigned(this));

        await RunDraft();
        if (IsCancelled)
        {
            return;
        }

        SetGameStatus(GameStatus.LoadoutSelecting);

        if (!CheckIfAllParticipantsAreConnected())
        {
            return;
        }

        SendGameInfoNotifications();

        // Wait Loadout Selection time
        log.Info($"Waiting for {GameInfo.LoadoutSelectTimeout} to let players update their loadouts");

        await Task.Delay(GameInfo.LoadoutSelectTimeout, Time);
        if (IsCancelled)
        {
            return;
        }

        log.Info("Launching...");
        SetGameStatus(GameStatus.Launching);
        SendGameInfoNotifications();

        // If game server failed to start, we go back to the character select screen
        if (!CheckIfAllParticipantsAreConnected())
        {
            return;
        }

        StartGame();

        SetGameStatus(GameStatus.Launched);
        SendGameInfoNotifications();

        GetClients().ForEach(c => c.OnStartGame(this));

        //send this to or stats break 11hour debuging later lol
        SetGameStatus(GameStatus.Started);
        SendGameInfoNotifications();

        log.Info($"Game Custom started");
    }

    public void BuildGameInfoCustomGame(LobbyGameInfo gameinfo)
    {
        GameInfo = gameinfo.Clone();
        GameInfo.ActivePlayers = TeamInfo.TeamPlayerInfo.Count;
        GameInfo.LoadoutSelectTimeout = TimeSpan.FromSeconds(30);
        GameInfo.SelectSubPhaseBan1Timeout = TimeSpan.FromSeconds(60);
        GameInfo.SelectSubPhaseBan2Timeout = TimeSpan.FromSeconds(30);
        GameInfo.SelectSubPhaseFreelancerSelectTimeout = TimeSpan.FromSeconds(30);
        GameInfo.SelectSubPhaseTradeTimeout = TimeSpan.FromSeconds(30);
        GameInfo.AcceptedPlayers = TeamInfo.TeamPlayerInfo.Count;
        GameInfo.ActiveHumanPlayers = TeamInfo.TeamPlayerInfo.Count(p => p.IsHumanControlled);
        GameInfo.GameConfig.TeamAPlayers = TeamInfo.TeamAPlayerInfo.Count();
        GameInfo.GameConfig.TeamBPlayers = TeamInfo.TeamBPlayerInfo.Count();
        GameInfo.GameConfig.Spectators = TeamInfo.SpectatorInfo.Count();
        GameInfo.GameServerAddress = Server?.URI;
        GameInfo.GameServerProcessCode = Server?.ProcessCode;
        // GameInfo.GameServerProcessCode = this.ProcessCode; // TODO CUSTOM GAMES Actual server process code doesn't match the one on the client and in ServerManager, might cause issues
    }
}