using System;
using System.Linq;
using CentralServer.LobbyServer.Session;
using log4net;

namespace CentralServer.LobbyServer.Gamemode;

// Sends every online player the queue status again when a game type's sub types change (SubTypeCatalog.Changed), on the
// catalog's thread: the client takes a new one at any time, and redraws character select. Built for each player, as a
// player blocked from games sees every game type inactive (GameTypeAvailabilityManager). A send that fails is logged,
// and the others go on. The queued groups whose sub types moved leave the queue (MatchmakingManager).
public sealed class QueueStatusUpdates
{
    private static readonly ILog log = LogManager.GetLogger(typeof(QueueStatusUpdates));

    private readonly ISessionRegistry _sessions;
    private readonly GameTypeAvailabilityManager _availability;
    private readonly IClientNotifier _notifier;

    public QueueStatusUpdates(
        SubTypeCatalog subTypes,
        ISessionRegistry sessions,
        GameTypeAvailabilityManager availability,
        IClientNotifier notifier)
    {
        _sessions = sessions;
        _availability = availability;
        _notifier = notifier;
        subTypes.Changed += OnSubTypesChanged;
    }

    private void OnSubTypesChanged(SubTypeChange change)
    {
        foreach (long accountId in _sessions.GetOnlinePlayers().ToList())
        {
            try
            {
                _notifier.Send(accountId, _availability.GetQueueStatus(accountId));
            }
            catch (Exception e)
            {
                log.Error($"Failed to send the new {change.GameType} sub types to {accountId}", e);
            }
        }
    }
}
