using System;
using System.Collections.Generic;
using System.Threading.Tasks;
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
    Task StartGameAsync(List<MatchPlayerData> teamA, List<MatchPlayerData> teamB,
        GameType gameType, List<GameSubType> gameSubTypes, int subTypeIndex,
        Dictionary<long, DateTime> queueEntryTimes = null, MatchParameters parameters = null);
    void OnGameEnded(LobbyGameInfo gameInfo, LobbyGameSummary gameSummary,
        GameSubType gameSubType, List<MatchPlayerData> players);

    /// <summary>
    /// Filters the group leader's selected sub types down to what the group can queue for and stores the result in
    /// <see cref="GroupInfo.SubTypeMask"/>. If it changed, refreshes the group, resetting the ready state if asked to.
    /// </summary>
    void UpdateSelectedSubTypes(GroupInfo groupInfo, bool resetReadyStateIfUpdated = true);
    void UpdateSelectedSubTypesForAccount(long accountId);
}
