#nullable enable
using CentralServer.LobbyServer.Chat;
using EvoS.Framework.DataAccess.Daos;
using log4net;
using static CentralServer.ApiServer.TournamentController;

namespace CentralServer.ApiServer;

/// <summary>
/// The tournament's webhook (<see cref="WebhookSender"/>), to the service token that created it
/// (<see cref="Tournament.Owner"/>): <see cref="EndedType"/> when it is ended, by the token or by an admin, with the
/// tournament as the service API showed it. An admin's tournament sends none. The players' commands are calls, not
/// webhooks (<see cref="TournamentCalls"/>). A lobby singleton, so that it listens from the lobby's start.
/// </summary>
public sealed class TournamentWebhooks
{
    private static readonly ILog log = LogManager.GetLogger(typeof(TournamentWebhooks));

    /// <summary>The token's tournament was ended.</summary>
    public const string EndedType = "tournament.ended";

    private readonly AccountDao _accounts;
    private readonly WebhookSender _webhooks;

    public TournamentWebhooks(TournamentManager tournaments, AccountDao accounts, WebhookSender webhooks)
    {
        _accounts = accounts;
        _webhooks = webhooks;
        tournaments.Ended += OnEnded;
    }

    /// <summary>An <see cref="EndedType"/>'s data.</summary>
    public sealed record EndedData(TournamentModel Tournament);

    private void OnEnded(Tournament tournament)
    {
        if (tournament.Owner is not { } owner)
        {
            return;
        }
        if (_webhooks.Enqueue(owner.Id, EndedType, new EndedData(ToModel(tournament, _accounts))) is null)
        {
            log.Debug($"No {EndedType} webhook of tournament {tournament.Id} for service token {owner.Id} "
                      + $"'{owner.Name}': it is not active or has no webhook");
        }
    }
}
