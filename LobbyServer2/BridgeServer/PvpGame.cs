using CentralServer.LobbyServer.Gamemode;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.Static;
using log4net;
using MoreLinq.Extensions;

namespace CentralServer.BridgeServer;

public class PvpGame: Game
{
    private static readonly ILog log = LogManager.GetLogger(typeof(PvpGame));

    private readonly CharacterSelection _selection;
    private readonly PvpRosterBuilder _rosterBuilder;

    public PvpGame(
        BridgeServerProtocol server,
        ISessionRegistry sessions,
        IClientNotifier notifier,
        IGameRegistry games,
        IQueuePenaltyManager penalties,
        IQueuePriorityManager priority,
        AccountDao accounts,
        MatchHistoryDao history,
        IGameReports reports,
        TimeProvider time)
        : base(FinalizationPolicy.Pvp, sessions, notifier, games, penalties, priority, accounts, history, reports, time)
    {
        _selection = new CharacterSelection(this, sessions, notifier, accounts);
        _rosterBuilder = new PvpRosterBuilder(sessions, accounts);
        AssignServer(server);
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

    // Nobody can rejoin a game that hasn't been launched yet, so it can't go on without the player.
    // Canceling right away also means a dodger is penalized before they can queue for another game.
    private void OnPlayerLeft(long accountId)
    {
        if (GameStatus is >= GameStatus.FreelancerSelecting and <= GameStatus.Launching)
        {
            CancelMatch(GetPlayerInfo(accountId)?.Handle ?? LobbyServerUtils.GetHandle(accountId), accountId);
        }
    }

    // gameSubTypes: the game's own, which it may change
    // subTypeSnapshot: the sub types the match was made with (Game.SubTypeSnapshot)
    public Task StartGameAsync(
        List<MatchPlayerData> teamA,
        List<MatchPlayerData> teamB,
        GameType gameType,
        List<GameSubType> gameSubTypes,
        SubTypeSnapshot subTypeSnapshot,
        int subTypeIndex,
        Dictionary<long, DateTime> queueEntryTimes = null,
        MatchParameters parameters = null)
    {
        return RunStartFlow(() => StartGameFlowAsync(
            teamA, teamB, gameType, gameSubTypes, subTypeSnapshot, subTypeIndex, queueEntryTimes, parameters));
    }

    // Returns false if a player is not online any more, because of whom the match is cancelled
    protected bool FillTeams(List<MatchPlayerData> teamA, List<MatchPlayerData> teamB)
    {
        Players = [.. teamA, .. teamB];
        (LobbyServerTeamInfo roster, PersistedAccountData offlinePlayer) =
            _rosterBuilder.Build(teamA, teamB, GameSubType);
        TeamInfo = roster;
        if (offlinePlayer is not null)
        {
            CancelMatch(offlinePlayer.Handle, offlinePlayer.AccountId);
            return false;
        }
        return true;
    }

    private async Task StartGameFlowAsync(
        List<MatchPlayerData> teamA,
        List<MatchPlayerData> teamB,
        GameType gameType,
        List<GameSubType> gameSubTypes,
        SubTypeSnapshot subTypeSnapshot,
        int subTypeIndex,
        Dictionary<long, DateTime> queueEntryTimes,
        MatchParameters parameters)
    {
        parameters ??= MatchParameters.Default;
        SkipEloUpdate = parameters.SkipEloUpdate;
        SkipQueuePenalties = parameters.SkipQueuePenalties;
        GameSubType = gameSubTypes[subTypeIndex];
        SubTypeSnapshot = subTypeSnapshot;
        QueueEntryTimes = queueEntryTimes ?? new Dictionary<long, DateTime>();

        // Fill Teams
        if (!FillTeams(teamA, teamB))
        {
            return;
        }

        // The caller validates a preselected map; one outside the pool is played anyway
        if (parameters.PreselectedMap is not null
            && GameSubType.GameMapConfigs.All(conf => conf.Map != parameters.PreselectedMap))
        {
            log.Warn($"Preselected map {parameters.PreselectedMap} is not found in the {GameSubType.LocalizedName} pool");
        }

        Map = parameters.PreselectedMap ?? MatchmakingQueue.SelectMap(GameSubType);
        GameInfo = BuildGameInfo(gameType, gameSubTypes, subTypeIndex, GameStatus.Assembling);

        // Assign Current Server
        GetClients().ForEach(c => c.JoinGame(this));

        // Assign players to game
        SetGameStatus(GameStatus.FreelancerSelecting);
        Players.ForEach(player => SendGameAssignmentNotification(player));
        GetClients().ForEach(client => client.OnGameAssigned(this));

        await RunDraft();
        if (IsCancelled)
        {
            return;
        }

        // Check for duplicated and WillFill characters
        if (_selection.CheckDuplicatedAndFill())
        {
            // Wait for Freelancer selection time
            TimeSpan timeout = GameSubType.Mods.Contains(GameSubType.SubTypeMods.RankedFreelancerSelection) ? TimeSpan.Zero : GameInfo.SelectTimeout;
            TimeSpan timePassed = TimeSpan.Zero;
            bool allReady = false;

            log.Info($"Waiting for {timeout} to let players pick new characters");

            while (!allReady && timePassed <= timeout && !IsCancelled)
            {
                allReady = GetPlayers().All(player => GetPlayerInfo(player).ReadyState == ReadyState.Ready);

                if (!allReady)
                {
                    timePassed += TimeSpan.FromSeconds(1);
                    await Task.Delay(TimeSpan.FromSeconds(1), Time);
                }
            }
        }
        if (IsCancelled)
        {
            return;
        }

        // Enter loadout selection
        SetGameStatus(GameStatus.LoadoutSelecting);

        // Check if all characters have selected a new freelancer; if not, force them to change
        _selection.CheckIfAllSelected();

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

        // If game Server failed to start, we go back to the character select screen
        if (!CheckIfAllParticipantsAreConnected())
        {
            return;
        }

        StartGame();

        foreach (IClientConnection client in GetClients())
        {
            SendGameInfo(client);
        }

        SetGameStatus(GameStatus.Launched);
        // see AppState_CharacterSelect#Update (AppState_GroupCharacterSelect has HandleGameLaunched, it's much simpler)
        ForceReady();

        SendGameInfoNotifications();

        GetClients().ForEach(c => c.OnStartGame(this));

        //send this to or stats break 11hour debuging later lol
        SetGameStatus(GameStatus.Started);
        SendGameInfoNotifications();

        log.Info($"Game {gameType} started");
    }

    public override bool UpdateCharacterInfo(
        long accountId,
        LobbyCharacterInfo characterInfo,
        LobbyPlayerInfoUpdate update,
        bool isCharacterDataUpdate,
        out string errorMessage) =>
        _selection.UpdateCharacterInfo(accountId, characterInfo, update, isCharacterDataUpdate, out errorMessage);
}