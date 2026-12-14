using CentralServer.LobbyServer.Gamemode;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CentralServer.LobbyServer.Group;
using EvoS.Framework.Network.Static;

namespace CentralServer.LobbyServer.Matchmaking;

/// <summary>
/// What a <see cref="MatchmakingQueue"/> needs from the <see cref="MatchmakingManager"/> that owns it.
/// </summary>
internal interface IQueueHost
{
    /// <summary>
    /// Whether matchmaking is running. While it is not, queues keep their groups but start no games.
    /// </summary>
    bool Enabled { get; }

    /// <summary>
    /// Starts a queue match, with the teams in the order given (the queue shuffles them) and the default
    /// <see cref="MatchParameters"/>.
    /// </summary>
    Task StartGameAsync(
        List<MatchPlayerData> teamA,
        List<MatchPlayerData> teamB,
        GameType gameType,
        List<GameSubType> gameSubTypes,
        SubTypeSnapshot subTypeSnapshot,
        int subTypeIndex,
        Dictionary<long, DateTime> queueEntryTimes);

    /// <summary>
    /// Whether the player is blocked from games (<see cref="Gamemode.GameTypeAvailabilityManager"/>) or has a queue
    /// block for the game type (<see cref="IQueuePenaltyManager.IsBlockedFromQueue"/>), either of which keeps a match
    /// they are in from starting.
    /// </summary>
    bool IsBlockedFromMatch(long accountId, GameType gameType);

    /// <inheritdoc cref="IMatchmakingManager.UpdateSelectedSubTypes"/>
    void UpdateSelectedSubTypes(GroupInfo groupInfo, bool resetReadyStateIfUpdated = true);

    /// <summary>
    /// Called after a group is removed from the queue, whatever the reason:
    /// it left, its members changed, or it was matched. <paramref name="queuedMembers"/> are the players it joined the
    /// queue with, who were told it was queued: a change of its members takes it out of the queue only once the change
    /// is made, so one of them may have left the group by now (or the group may be gone), and another may have joined it.
    /// </summary>
    void OnGroupLeftQueue(long groupId, IReadOnlyList<long> queuedMembers);
}
