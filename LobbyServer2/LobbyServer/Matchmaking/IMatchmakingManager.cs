using CentralServer.LobbyServer.Gamemode;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Group;
using EvoS.Framework.Network.Static;

namespace CentralServer.LobbyServer.Matchmaking;

public interface IMatchmakingManager
{
    bool Enabled { get; set; }
    List<MatchmakingQueue> GetQueues();
    MatchmakingQueue GetQueue(GameType gameType);
    void Update();
    /// <summary>
    /// Queues the group for its <see cref="GroupInfo.SelectedGameType"/>, the one its sub types are filtered for.
    /// False if it is not queued: a member has a queue penalty or is blocked from games, there is no queue for the game
    /// type, or a member was blocked while it was being added (it leaves the queue then, as on the block's unqueue);
    /// these reset the group's ready state, and the leader is told of a penalty or a block. False too if it is queued
    /// already.
    /// </summary>
    bool AddGroupToQueue(GroupInfo group);
    bool RemoveGroupFromQueue(GroupInfo group, bool suppressWarnings = false);
    bool IsQueued(GroupInfo group);

    /// <summary>
    /// Starts a game with the teams in the order given: the first player of a team is its first player in the game.
    /// The queue shuffles its teams before calling this.
    /// </summary>
    Task StartGameAsync(
        List<MatchPlayerData> teamA,
        List<MatchPlayerData> teamB,
        GameType gameType,
        List<GameSubType> gameSubTypes,
        SubTypeSnapshot subTypeSnapshot,
        int subTypeIndex,
        Dictionary<long, DateTime> queueEntryTimes = null,
        MatchParameters parameters = null);

    /// <summary>
    /// Starts a game as <see cref="StartGameAsync"/> does, and returns it once it has taken the players in: the start
    /// runs on this thread up to its first wait (the draft, or the loadout selection) and goes on in the background.
    /// A match that cannot start, for a player who is offline for one, comes back called off
    /// (<see cref="Game.IsCancelled"/>). Null if no game server is free.
    /// </summary>
    PvpGame StartGame(
        List<MatchPlayerData> teamA,
        List<MatchPlayerData> teamB,
        GameType gameType,
        List<GameSubType> gameSubTypes,
        SubTypeSnapshot subTypeSnapshot,
        int subTypeIndex,
        MatchParameters parameters);
    
    // subTypes: the sub types the game's match was made with, whose matchmaking config the update takes; the queue's
    // now if null
    void OnGameEnded(
        LobbyGameInfo gameInfo,
        LobbyGameSummary gameSummary,
        GameSubType gameSubType,
        List<MatchPlayerData> players,
        SubTypeSnapshot subTypes);

    /// <summary>
    /// Filters the group leader's selected sub types down to what the group can queue for and stores the result in
    /// <see cref="GroupInfo.SubTypeMask"/>. If it changed, refreshes the group, resetting the ready state if asked to.
    /// </summary>
    void UpdateSelectedSubTypes(GroupInfo groupInfo, bool resetReadyStateIfUpdated = true);
    void UpdateSelectedSubTypesForAccount(long accountId);
}
