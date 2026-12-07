#nullable enable
using System;
using CentralServer.LobbyServer.Event;
using log4net;
using static CentralServer.ApiServer.MatchEventController;

namespace CentralServer.ApiServer;

/// <summary>
/// Match events' webhooks (<see cref="WebhookSender"/>), each to the service token whose event it is
/// (<see cref="MatchEventStatus.Owner"/>), with the event as the service API shows it: <see cref="MatchEndedType"/>
/// when a match of the event is over, whichever way it ended, and <see cref="FinishedType"/> when the event is
/// completed or cancelled, by the token or by an admin. An admin's event sends none. A webhook's timestamp is when what
/// it tells of happened, as the event's status has it: the manager tells of it after releasing its lock, so possibly
/// after a later change. A lobby singleton, so that it listens from the lobby's start.
/// </summary>
public sealed class MatchEventWebhooks
{
    private static readonly ILog log = LogManager.GetLogger(typeof(MatchEventWebhooks));

    /// <summary>A match of the token's event is over.</summary>
    public const string MatchEndedType = "event.match.ended";

    /// <summary>The token's event was completed or cancelled.</summary>
    public const string FinishedType = "event.finished";

    private readonly WebhookSender _webhooks;

    public MatchEventWebhooks(MatchEventManager events, WebhookSender webhooks)
    {
        _webhooks = webhooks;
        events.MatchEnded += OnMatchEnded;
        events.EventFinished += OnEventFinished;
    }

    /// <summary>A <see cref="MatchEndedType"/>'s data: which of the event's matches ended, and the event.</summary>
    public sealed record MatchEndedData(int MatchIndex, EventModel Event);

    /// <summary>A <see cref="FinishedType"/>'s data.</summary>
    public sealed record FinishedData(EventModel Event);

    // The match that ended is the event's last one
    private void OnMatchEnded(MatchEventStatus status)
    {
        int index = status.Matches.Count - 1;
        Send(status, MatchEndedType, new MatchEndedData(index, ToModel(status)), status.Matches[index].EndedAt);
    }

    private void OnEventFinished(MatchEventStatus status)
    {
        Send(status, FinishedType, new FinishedData(ToModel(status)), status.FinishedAt);
    }

    private void Send(MatchEventStatus status, string type, object data, DateTime? happenedAt)
    {
        if (status.Owner is not { } owner)
        {
            return;
        }
        if (_webhooks.Enqueue(owner.Id, type, data, happenedAt) is null)
        {
            log.Debug($"No {type} webhook of event {status.Id} {status.Name} for service token {owner.Id} "
                      + $"'{owner.Name}': it is not active or has no webhook");
        }
    }
}
