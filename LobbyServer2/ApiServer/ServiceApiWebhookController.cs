#nullable enable
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace CentralServer.ApiServer;

/// <summary>
/// The service API's part of webhooks (<see cref="WebhookSender"/>): a ping to the calling token's receiver, and the
/// webhook contract, which the OpenAPI document's description gives (<see cref="Description"/>). Where a token's
/// webhooks go is the admin's to set; no service API route sets or reads it.
/// </summary>
public static class ServiceApiWebhookController
{
    public class WebhookPingResponse
    {
        public string deliveryId { get; set; } = "";
    }

    /// <summary>What a receiver of webhooks needs to know, in Markdown, for the OpenAPI document's description.</summary>
    // Its line breaks are the source file's, which depend on the checkout
    internal static readonly string Description = $$$"""
        ## Webhooks

        The lobby can send webhooks to a service: POST requests to a receiver of its own, about what happens in the
        lobby. An admin sets the URL a token's webhooks go to, on the Service Tokens page, and is shown the token's
        webhook secret (`whsec_…`) once, which the receiver needs to verify them. No request to this API sets or reads
        either: `GET /api/service/token` shows only the host they go to (`webhookHost`). Setting the URL again gives
        a new secret, with which the webhooks still pending are signed from then on. The URL is `https`, or `http` to
        the lobby's own machine (`localhost` or a loopback IP address).

        ### A webhook

        Its body is JSON, the envelope Standard Webhooks (standardwebhooks.com) suggests:

        ```json
        {"type": "ping", "timestamp": "2026-01-01T12:00:00Z", "data": {"tokenId": "…", "tokenName": "…"}}
        ```

        `type` is what happened, `timestamp` when, in UTC, and `data` the type's details, in camelCase with enums by
        name. Its headers are Standard Webhooks' too:

        - `webhook-id`: the webhook's id, the same on each attempt to deliver it
        - `webhook-timestamp`: when this attempt was sent, in Unix seconds
        - `webhook-signature`: `v1,` and the base64 HMAC-SHA256 of `{webhook-id}.{webhook-timestamp}.{body}`, keyed
          with the secret's part after `whsec_`, decoded from base64

        ### Receiving

        1. Verify each webhook before using it: its signature, computed over the body's bytes as received, before
           parsing them, and compared in constant time with each `v1,` signature in the header (they are separated by
           spaces); and its `webhook-timestamp`, refused if more than 5 minutes from your clock, so that a webhook
           cannot be replayed later. A Standard Webhooks library, which there is for many languages, does both.
        2. Answer 2xx within 10 seconds, and do what takes longer afterwards. The answer's body is not read.
        3. Ignore a `webhook-id` you have handled already: a webhook may come more than once.

        ### Delivery

        - At least once, and in no set order: order by `timestamp` where it matters.
        - An answer other than 2xx, a redirect included (none is followed), no answer within 10 seconds or no
          connection is retried after 10 s, 1 min, 5 min, 30 min and 2 h. Then the webhook is dropped.
        - At most {{{WebhookSender.MaxInFlightPerToken}}} attempts to a token's receiver at a time, and at most
          {{{WebhookSender.MaxPendingPerToken}}} webhooks pending per token: beyond that, the oldest is dropped.
        - Pending webhooks are lost when the lobby restarts.
        - A token that is revoked or expires, or whose webhook is cleared, gets none of its pending webhooks.

        ### Types

        - `ping`: asked for with `POST /api/service/webhook/ping`, to check the receiver. `data`: the token's
          `tokenId` and `tokenName`.
        - `{{{MatchEventWebhooks.MatchEndedType}}}`: a match of one of the token's events is over, whichever way it
          ended: won, tied, with no result (as the event was cancelled while it was played, for one), or called off
          before its game began (`Cancelled`). `data`: the `event`, as `GET /api/service/event/{id}` shows it, and the
          `matchIndex` of the match in its `matches`. `timestamp`: when the match ended.
        - `{{{MatchEventWebhooks.FinishedType}}}`: one of the token's events was completed or cancelled, by the token or
          by an admin. `data`: the `event`. `timestamp`: when it finished.
        - `{{{ConfirmationPromptWebhooks.FinishedType}}}`: one of the token's prompts was finished, whichever way: the
          player confirmed or declined it, it was cancelled, by the token or by an admin, or it expired. `data`: the
          `prompt`, as `GET /api/service/prompt/{id}` shows it, its `state` final. `timestamp`: when it finished.
        - `{{{MapPickBanWebhooks.ChoiceType}}}`: a captain of one of the token's map pick/ban sessions banned or
          picked a map, or had one chosen at random as their time was up. `data`: the `session`, as
          `GET /api/service/mapPickBan/{id}` shows it, and the `choiceIndex` of the ban or pick in its `choices`.
          `timestamp`: when it was made.
        - `{{{MapPickBanWebhooks.FinishedType}}}`: one of the token's map pick/ban sessions was completed, after its
          last turn, which sends a `{{{MapPickBanWebhooks.ChoiceType}}}` too, or aborted, by the token or by an
          admin. `data`: the `session`, with the maps of the match (`result`) if it was completed. `timestamp`: when
          it finished.

        A token gets the webhooks of the events, prompts and map pick/ban sessions it created only; one an admin
        created sends none. An event's or a session's webhook shows it as it was when what the webhook tells of
        happened, and may come after one of a later change: `Completed`, `Cancelled` and `Aborted` are final.
        """.ReplaceLineEndings("\n");

    public static void MapRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost("/api/service/webhook/ping", Ping)
            .WithTags("Webhooks")
            .WithSummary("Send a ping webhook")
            .WithDescription(
                "Queues a `ping` webhook to the calling token's receiver, to check that it gets and verifies " +
                "webhooks, and answers its id, which the webhook carries as `webhook-id`. Accepted means queued: " +
                "only the receiver can tell whether it got it. While a ping of the token is still pending, its " +
                "retries included, this answers that ping's id and queues no other. Any token may ask, whatever its " +
                "scopes.\n\n" +
                "Refused with 409 (`NoWebhook`) for a token without a webhook, which an admin sets.")
            .Produces<WebhookPingResponse>(StatusCodes.Status202Accepted)
            .Produces<ServiceApiErrorModel>(StatusCodes.Status409Conflict);
    }

    // The sender comes from the API server's container, which hands out the lobby's services
    public static IResult Ping(ClaimsPrincipal user, WebhookSender webhooks)
    {
        // The token the request was authenticated with a moment ago
        string? tokenId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (tokenId is null)
        {
            return Results.Unauthorized();
        }

        string? deliveryId = webhooks.Ping(tokenId, user.FindFirstValue(ClaimTypes.Name) ?? "");
        return deliveryId is null
            ? Results.Conflict(new ServiceApiErrorModel
            {
                error = "NoWebhook",
                message = "The token has no webhook: an admin sets one on the Service Tokens page",
            })
            : Results.Accepted(value: new WebhookPingResponse { deliveryId = deliveryId });
    }
}
