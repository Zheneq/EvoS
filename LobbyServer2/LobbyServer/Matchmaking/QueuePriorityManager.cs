using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework;
using log4net;

namespace CentralServer.LobbyServer.Matchmaking;

/// <summary>
/// Tracks short-lived, in-memory "queue priority credits" granted to players whose match was
/// cancelled through no fault of their own (a dodge/disconnect during setup, a server/launch
/// failure, or a started game that collapsed early into a NoResult/Draw). If such a player
/// requeues within the requeue window, their group is stamped with their original queue time
/// instead of the current time, so they keep the position in line they had earned.
/// Nothing here is persisted.
/// </summary>
public class QueuePriorityManager(TimeProvider time) : IQueuePriorityManager
{
    private static readonly ILog log = LogManager.GetLogger(typeof(QueuePriorityManager));

    public static QueuePriorityManager Instance { get; internal set; } = new QueuePriorityManager(TimeProvider.System);

    private record PriorityCredit(DateTime OriginalQueueTime, DateTime ExpiresAt);

    private readonly ConcurrentDictionary<long, PriorityCredit> Credits = new();

    // ---- Static forwarders, for callers that are not converted yet: Game, MatchmakingQueue ----

    public static void GrantCredit(long accountId, DateTime originalQueueTime)
        => Instance.GrantCreditCore(accountId, originalQueueTime);

    public static bool TryGetGroupQueueTime(IEnumerable<long> members, out DateTime queueTime)
        => Instance.TryGetGroupQueueTimeCore(members, out queueTime);

    public static void Consume(IEnumerable<long> members) => Instance.ConsumeCore(members);

    // ---- Explicit IQueuePriorityManager implementation of the forwarded methods ----

    void IQueuePriorityManager.GrantCredit(long accountId, DateTime originalQueueTime)
        => GrantCreditCore(accountId, originalQueueTime);
    bool IQueuePriorityManager.TryGetGroupQueueTime(IEnumerable<long> members, out DateTime queueTime)
        => TryGetGroupQueueTimeCore(members, out queueTime);
    void IQueuePriorityManager.Consume(IEnumerable<long> members) => ConsumeCore(members);

    private DateTime UtcNow => time.GetUtcNow().UtcDateTime;

    private void GrantCreditCore(long accountId, DateTime originalQueueTime)
    {
        GrantCredit(accountId, originalQueueTime, UtcNow + LobbyConfiguration.GetQueuePriorityRequeueWindow());
    }

    public void GrantCredit(long accountId, DateTime originalQueueTime, DateTime expiresAt)
    {
        Credits[accountId] = new PriorityCredit(originalQueueTime, expiresAt);
        log.Info($"Granted queue priority credit to {LobbyServerUtils.GetHandle(accountId)} "
                 + $"(original queue time {originalQueueTime:o}, expires {expiresAt:o})");
    }

    private bool TryGetGroupQueueTimeCore(IEnumerable<long> members, out DateTime queueTime)
    {
        PruneExpired();
        queueTime = default;

        DateTime now = UtcNow;
        DateTime latest = DateTime.MinValue;
        bool any = false;
        foreach (long accountId in members)
        {
            any = true;
            if (!Credits.TryGetValue(accountId, out PriorityCredit credit) || credit.ExpiresAt <= now)
            {
                return false;
            }
            if (credit.OriginalQueueTime > latest)
            {
                latest = credit.OriginalQueueTime;
            }
        }

        if (!any)
        {
            return false;
        }

        queueTime = latest;
        return true;
    }

    private void ConsumeCore(IEnumerable<long> members)
    {
        foreach (long accountId in members)
        {
            Credits.TryRemove(accountId, out _);
        }
    }

    private void PruneExpired()
    {
        DateTime now = UtcNow;
        foreach (KeyValuePair<long, PriorityCredit> entry in Credits.ToList())
        {
            if (entry.Value.ExpiresAt <= now)
            {
                Credits.TryRemove(entry.Key, out _);
            }
        }
    }
}
