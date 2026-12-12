#nullable enable
using System.Security.Claims;
using CentralServer.LobbyServer.Chat;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace CentralServer.ApiServer;

/// <summary>
/// The service API's part of webhooks (<see cref="WebhookSender"/>): a ping to the calling token's receiver, and the
/// contract of webhooks and calls, which the OpenAPI document's description gives (<see cref="Description"/>). Where a
/// token's webhooks go is the admin's to set; no service API route sets or reads it.
/// </summary>
public static class ServiceApiWebhookController
{
    public class WebhookPingResponse
    {
        public string deliveryId { get; set; } = "";
    }

    /// <summary>
    /// What a receiver of webhooks and calls needs to know, in Markdown, for the OpenAPI document's description.
    /// </summary>
    // Its line breaks are the source file's, which depend on the checkout
    internal static readonly string Description = $$$"""
        ## Webhooks

        The lobby can send webhooks to a service: POST requests to a receiver of its own, about what happens in the
        lobby. It sends calls the same way, whose answer it waits for: the players' commands for the token's
        tournament (see Calls). An admin sets the URL a token's webhooks and calls go to, on the Service Tokens page,
        and is shown the token's webhook secret (`whsec_…`) once, which the receiver needs to verify them. No request
        to this API sets or reads either: `GET /api/service/token` shows only the host they go to (`webhookHost`).
        Setting the URL again gives a new secret, with which the webhooks still pending are signed from then on. The
        URL is `https`, or `http` to the lobby's own machine (`localhost` or a loopback IP address).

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
        2. Answer a webhook 2xx within 10 seconds, and do what takes longer afterwards: it only tells of something,
           and the answer's body is not read. A call is answered once it is handled (see Calls).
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

        Each of these only tells of something: a 2xx acknowledges it, and its body is not read.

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
        - `{{{TournamentWebhooks.EndedType}}}`: the token's tournament was ended, by the token or by an admin: the bot
          takes no more commands for it. `data`: the `tournament`, as `GET /api/service/tournament/{id}` showed it.
          `timestamp`: when it ended.

        A token gets the webhooks of the events, prompts, map pick/ban sessions and tournament it created only; one
        an admin created sends none. An event's or a session's webhook shows it as it was when what the webhook tells
        of happened, and may come after one of a later change: `Completed`, `Cancelled` and `Aborted` are final.

        ### Calls

        A call is a player's command to the lobby's `Tournament` chat bot for the token's tournament
        (`POST /api/service/tournament`): the bot sends it to the token's receiver, waits for the answer, and whispers
        it back to the player. It is sent as a webhook is, to the same URL, with the same envelope, headers and
        signature, but at once and once: it is neither queued nor retried. The player waits for it, and may send the
        command again.

        ```json
        {"type": "{{{TournamentCalls.RegisterType}}}", "timestamp": "2026-12-20T18:03:12Z",
         "data": {"tournament": {"id": "…", "name": "Spring Cup"},
                  "player": {"accountId": 101, "handle": "Ann#1234"},
                  "teamName": "Night Owls"}}
        ```

        1. Verify it as a webhook.
        2. Handle it, then answer, within 10 seconds. The answer is what the player is told, by its status:
           - a 2xx with a JSON object body, `{}` at least: done. A `message` in it is whispered to the player; without
             one, the bot says its own (that the team is registered, `Added.`, `Removed.`, that the organizers have
             nothing to tell them, that they have withdrawn).
           - a 4xx with a JSON object body with a `message`: refused, for that reason, which is whispered to the
             player: `409 {"message": "Registration for Spring Cup closed on Friday."}`.
           - anything else: the organizers could not be reached, and the player is told to try again later. That is a
             2xx without a JSON object body (what a receiver gives that does not handle the call's type, or that
             answers before handling it), a 4xx without a message (what a failed signature check or a wrong path
             gives), any other status, a redirect (none is followed), no answer within 10 seconds, or no connection.
        3. A `message` is a string, whispered as written, trimmed and cut at
           {{{WebhookSender.MaxCallMessageLength}}} characters; a blank one is none. At most
           {{{WebhookSender.MaxCallAnswerBytes / 1024}}} KB of the body is read: a longer one is no JSON object.
        4. Expect repeats. If your answer is lost on the way, the player may send the command again, as a new call
           with a new `webhook-id`: a second `{{{TournamentCalls.RegisterType}}}` from a captain, a
           `{{{TournamentCalls.AddPlayersType}}}` of a player added already. Answer it as its effect is now: done, or
           refused with a message.

        Each call's `data` has the `tournament` (`id` and `name`) and the `player` who sent the command (`accountId`
        and `handle`), and:

        - `{{{TournamentCalls.RegisterType}}}`: `teamName`, the team the player registers, with them as its captain:
          as they typed it, trimmed, at most {{{TournamentBot.MaxTeamNameLength}}} characters.
        - `{{{TournamentCalls.AddPlayersType}}}`: `players` (`accountId` and `handle` each), whom the player adds to
          their team: each once, at most {{{TournamentBot.MaxPlayers}}}, each the player's friend.
        - `{{{TournamentCalls.RemovePlayersType}}}`: `players`, whom the player takes off their team: each once, at
          most {{{TournamentBot.MaxPlayers}}}, any players.
        - `{{{TournamentCalls.StatusType}}}`: nothing more. The player asks what you have to tell them.
        - `{{{TournamentCalls.WithdrawType}}}`: nothing more. The player leaves the tournament.

        The lobby checks only what it must to send a call: the bot refuses a command that fails a check itself, and
        sends nothing. Whether registration is open, team sizes and who may do what are yours to check. The bot
        answers only the player who sent the command: to ask a player something, such as whether they agree to join
        the team they were added to, or to tell a captain their team is complete, send them a prompt
        (`POST /api/service/prompt`), and follow its `{{{ConfirmationPromptWebhooks.FinishedType}}}`.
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
