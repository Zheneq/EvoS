#nullable enable
using System;
using CentralServer.LobbyServer.Chat;
using EvoS.Framework.DataAccess.Daos;
using log4net;
using static CentralServer.ApiServer.MapPickBanController;

namespace CentralServer.ApiServer;

/// <summary>
/// Map pick/ban sessions' webhooks (<see cref="WebhookSender"/>), each to the service token whose session it is
/// (<see cref="MapPickBanStatus.Owner"/>), with the session as the service API shows it: <see cref="ChoiceType"/> for
/// each ban and pick, the captain's or made at random, and <see cref="FinishedType"/> when the session is completed or
/// aborted, by the token or by an admin. The last turn sends both, with the session completed in each. An admin's
/// session sends none. A webhook's timestamp is when what it tells of happened, as the session's status has it: the
/// manager tells of it after releasing its lock, so possibly after a later change. A lobby singleton, so that it
/// listens from the lobby's start.
/// </summary>
public sealed class MapPickBanWebhooks
{
    private static readonly ILog log = LogManager.GetLogger(typeof(MapPickBanWebhooks));

    /// <summary>A captain of the token's session banned or picked a map, or had one chosen at random.</summary>
    public const string ChoiceType = "mapPickBan.choice";

    /// <summary>The token's session was completed or aborted.</summary>
    public const string FinishedType = "mapPickBan.finished";

    private readonly AccountDao _accounts;
    private readonly WebhookSender _webhooks;

    public MapPickBanWebhooks(MapPickBanManager pickBans, AccountDao accounts, WebhookSender webhooks)
    {
        _accounts = accounts;
        _webhooks = webhooks;
        pickBans.ChoiceMade += OnChoiceMade;
        pickBans.SessionFinished += OnSessionFinished;
    }

    /// <summary>A <see cref="ChoiceType"/>'s data: which of the session's choices was made, and the session.</summary>
    public sealed record ChoiceData(int ChoiceIndex, MapPickBanModel Session);

    /// <summary>A <see cref="FinishedType"/>'s data.</summary>
    public sealed record FinishedData(MapPickBanModel Session);

    // The choice made is the session's last one
    private void OnChoiceMade(MapPickBanStatus session)
    {
        int index = session.Choices.Count - 1;
        Send(session, ChoiceType, model => new ChoiceData(index, model), session.Choices[index].At);
    }

    private void OnSessionFinished(MapPickBanStatus session)
    {
        Send(session, FinishedType, model => new FinishedData(model), session.FinishedAt);
    }

    // The session's model is made for a token's session only: it looks up the captains' handles
    private void Send(MapPickBanStatus session, string type, Func<MapPickBanModel, object> data, DateTime? happenedAt)
    {
        if (session.Owner is not { } owner)
        {
            return;
        }
        if (_webhooks.Enqueue(owner.Id, type, data(ToModel(session, _accounts)), happenedAt) is null)
        {
            log.Debug($"No {type} webhook of map pick/ban session {session.Id} for service token {owner.Id} "
                      + $"'{owner.Name}': it is not active or has no webhook");
        }
    }
}
