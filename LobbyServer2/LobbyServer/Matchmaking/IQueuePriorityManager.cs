using System;
using System.Collections.Generic;

namespace CentralServer.LobbyServer.Matchmaking;

/// <summary>
/// Queue priority credits for players whose match was cancelled through no fault of their own,
/// see <see cref="QueuePriorityManager"/>.
/// </summary>
public interface IQueuePriorityManager
{
    /// <summary>
    /// Grants (or refreshes) a priority credit for a player, remembering the queue time they had
    /// before their match was cancelled. The credit expires after the configured requeue window.
    /// </summary>
    void GrantCredit(long accountId, DateTime originalQueueTime);

    void GrantCredit(long accountId, DateTime originalQueueTime, DateTime expiresAt);

    /// <summary>
    /// If every member has a live (non-expired) priority credit, returns true and outputs the
    /// latest of their original queue times (conservative). Does not consume the credits.
    /// </summary>
    bool TryGetGroupQueueTime(IEnumerable<long> members, out DateTime queueTime);

    /// <summary>
    /// Removes the priority credits of the given members. Call after they have successfully
    /// requeued so a credit cannot be reused.
    /// </summary>
    void Consume(IEnumerable<long> members);
}
