using System;
using System.Collections.Generic;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework;

namespace CentralServer.BridgeServer;

// Gives the players of a match that came to nothing their place in the queue back: it was cancelled, or it ended with no
// winner. Only early in the match, and not to those who are to blame.
public class QueuePriorityCompensation(IMatchFacts match, IQueuePriorityManager priority, TimeProvider time)
{
    // culpritAccountId: the player the match was cancelled because of. Those who have left are to blame as well.
    public void Grant(long? culpritAccountId = null)
    {
        if (!IsEarly())
        {
            return;
        }
        foreach ((long accountId, DateTime queueTime) in match.QueueEntryTimes)
        {
            if (accountId == culpritAccountId || match.GetPlayerInfo(accountId)?.ReplacedWithBots == true)
            {
                continue;
            }
            priority.GrantCredit(accountId, queueTime);
        }
    }

    // Counted from when the match was formed; one with no game info never got past assembling
    private bool IsEarly()
    {
        if (match.GameInfo is null)
        {
            return true;
        }
        DateTime formedAt = new DateTime(match.GameInfo.CreateTimestamp, DateTimeKind.Utc);
        return time.GetUtcNow().UtcDateTime - formedAt <= LobbyConfiguration.GetQueuePriorityMatchAgeWindow();
    }
}
