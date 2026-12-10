#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Security.Claims;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Event;
using EvoS.Framework.DataAccess.Daos;
using log4net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using static CentralServer.ApiServer.MatchEventController;

namespace CentralServer.ApiServer;

/// <summary>
/// The service API's match events (<see cref="MatchEventManager"/>, <see cref="ServiceScope.Events"/>): a service
/// creates events and takes them through their states as an admin does, with the admin API's models and answers
/// (<see cref="MatchEventController"/>), but only its own. An event is the token's it was created with
/// (<see cref="MatchEventStatus.Owner"/>), and to a token any other event, an admin's or another token's, does
/// not exist: it is not listed, and asking for it answers 404. Admins see and run every event.
/// </summary>
public static class ServiceApiEventController
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ServiceApiEventController));

    private const string Scope = "Scope: `Events`.";
    private const string NotFoundAsGet = "404 (`NotFound`) if there is no such event of the token's";

    public static void MapRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/service/event", ListEvents)
            .RequireScope(ServiceScope.Events)
            .WithTags("Events")
            .WithSummary("The calling token's events")
            .WithDescription(
                "Every event the token created, oldest first, as `GET /api/service/event/{id}` shows it. Events an " +
                $"admin or another token created are not listed. {Scope}")
            .Produces<EventsResponse>();

        app.MapGet("/api/service/event/subTypes", GetSubTypes)
            .RequireScope(ServiceScope.Events)
            .WithTags("Events")
            .WithSummary("The sub types an event can be played as")
            .WithDescription(
                "The PvP sub types an event can be created with, each with how many characters each team's players " +
                "control in all (`teamACharacters`, `teamBCharacters`), how many characters a player can be given " +
                "(`charactersPerPlayer`), and the maps a match can be played on. " + Scope)
            .Produces<EventSubTypesResponse>();

        app.MapGet("/api/service/event/{id:guid}", GetEvent)
            .RequireScope(ServiceScope.Events)
            .WithTags("Events")
            .WithSummary("An event of the calling token")
            .WithDescription(
                "The event's `state`: `Pending` once created; `Active` once activated, its players blocked from " +
                "other games and from changing groups and grouped by team, waiting for a match; `InProgress` while " +
                "a match is played, from its start to its end, whichever way it ends; and then `Completed` or " +
                "`Cancelled`, which are final. Its teams, each player with the characters the event gives them " +
                "(none: the one they have selected) and the sub type they play. Its `matches`, oldest first: each " +
                "with its game's process code, map, start and end, and its `outcome`, `InProgress` until it is " +
                "over, then `TeamAWon`, `TeamBWon`, `Tie`, `NoResult` (the game server was lost, or the game ended " +
                "with none: by an admin, or as the event was cancelled) or `Cancelled` (called off before the game " +
                "began: a dodge, a player who left or went offline, a lost game server); while it is played, its " +
                "game's status, turn and score, and once it is over the turns and score it ended with. A finished " +
                "event is shown for a day after it finished.\n\n" +
                $"Refused with {NotFoundAsGet}: an admin's and another token's are not shown. {Scope}")
            .Produces<EventModel>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status404NotFound);

        app.MapPost("/api/service/event", CreateEvent)
            .RequireScope(ServiceScope.Events)
            .WithTags("Events")
            .WithSummary("Create an event")
            .WithDescription(
                "Creates a `Pending` event, which is the calling token's: on this API only the token sees and runs " +
                "it, and only the token gets its webhooks (`event.match.ended` and `event.finished`, in this API's " +
                "description). Its players are held to nothing until it is activated, but cannot be in another " +
                "event that has not finished. `subType` is one of `GET /api/service/event/subTypes`. Each team is a " +
                "list of players by `accountId`, the first its captain, who leads the team's group. A player may be " +
                "given `characters` by their names (e.g. `Scoundrel`): their own first, then the ones they control " +
                "besides it, which makes them play the sub type's asymmetric sub type for that many. A player given " +
                "none plays the character they have selected when a match starts. A team's characters must fill " +
                "the sub type's team, one for each player given none.\n\n" +
                "Refused with 400 (`InvalidRequest`) for no name, an unknown sub type, an empty team or one bigger " +
                "than a group, an unknown player, a player in the event twice, a character unknown, not playable in " +
                "PvP or twice in a team, or a team that does not fill the sub type's; and 409 " +
                "(`PlayerInAnotherEvent`) for a player in another event that has not finished, whoever created it. " +
                Scope)
            .Produces<EventModel>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status400BadRequest)
            .Produces<ServiceApiErrorModel>(StatusCodes.Status409Conflict);

        app.MapPost("/api/service/event/{id:guid}/activate", ActivateEvent)
            .RequireScope(ServiceScope.Events)
            .WithTags("Events")
            .WithSummary("Activate an event")
            .WithDescription(
                "From `Pending` to `Active`: each player is blocked from other games and from changing groups and " +
                "given the characters the event gives them, and each team is put in a group its captain leads. A " +
                "player who logs in later is put in their team's group then. A game a player is in already goes " +
                "on.\n\n" +
                $"Refused with {NotFoundAsGet}, and 409 (`WrongState`) for an event that is not `Pending`. {Scope}")
            .Produces<EventModel>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status404NotFound)
            .Produces<ServiceApiErrorModel>(StatusCodes.Status409Conflict);

        app.MapPost("/api/service/event/{id:guid}/start", StartMatch)
            .RequireScope(ServiceScope.Events)
            .WithTags("Events")
            .WithSummary("Start a match of an event")
            .WithDescription(
                "Starts a match of an `Active` event, unrated and without queue penalties for leaving it, on `map` " +
                "(one of the sub type's maps; the body may be left out) or on one picked from the sub type's pool, " +
                "with the characters the event gives the players. Answers once the game has taken the players in: " +
                "the event is `InProgress`, and the match is its last one. The draft or the loadout selection goes " +
                "on after that, and a match called off then ends `Cancelled`. Once the match is over, whichever way " +
                "it ends, the event is `Active` again, with the match's outcome in its `matches`, and the token gets " +
                "an `event.match.ended` webhook.\n\n" +
                $"Refused with 400 (`InvalidRequest`) for a map not of the pool, {NotFoundAsGet}, and 409 for an " +
                "event that is not `Active` (`WrongState`), a player offline (`PlayerOffline`) or in a game " +
                "(`PlayerInGame`), no game server free (`NoGameServer`), or a match called off as it starts " +
                $"(`MatchCalledOff`); the message names the players. {Scope}")
            .Produces<EventModel>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status400BadRequest)
            .Produces<ServiceApiErrorModel>(StatusCodes.Status404NotFound)
            .Produces<ServiceApiErrorModel>(StatusCodes.Status409Conflict);

        app.MapPost("/api/service/event/{id:guid}/complete", CompleteEvent)
            .RequireScope(ServiceScope.Events)
            .WithTags("Events")
            .WithSummary("Complete an event")
            .WithDescription(
                "From `Active` to `Completed`, which is final: the players' blocks are lifted, and they can be in " +
                "another event. Their groups are left as they are. The token gets an `event.finished` webhook, as " +
                "it does when an admin completes the event.\n\n" +
                $"Refused with {NotFoundAsGet}, and 409 (`WrongState`) for an event that is not `Active`, one whose " +
                $"match is being played included. {Scope}")
            .Produces<EventModel>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status404NotFound)
            .Produces<ServiceApiErrorModel>(StatusCodes.Status409Conflict);

        app.MapPost("/api/service/event/{id:guid}/cancel", CancelEvent)
            .RequireScope(ServiceScope.Events)
            .WithTags("Events")
            .WithSummary("Cancel an event")
            .WithDescription(
                "From any state but a final one to `Cancelled`, which is final: a match being played ends with no " +
                "result (`NoResult`), the players' blocks are lifted, and they can be in another event. Their " +
                "groups are left as they are. The token gets an `event.finished` webhook, and an " +
                "`event.match.ended` one for a match it ended, as it does when an admin cancels the event.\n\n" +
                $"Refused with {NotFoundAsGet}, and 409 (`WrongState`) for an event that has finished. {Scope}")
            .Produces<EventModel>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status404NotFound)
            .Produces<ServiceApiErrorModel>(StatusCodes.Status409Conflict);
    }

    public static IResult ListEvents(ClaimsPrincipal user, MatchEventManager events)
    {
        if (!TryGetToken(user, out ServiceTokenOwner? token))
        {
            return Results.Unauthorized();
        }
        return Results.Ok(new EventsResponse
        {
            events = events.GetEvents().Where(status => IsOwn(status, token)).Select(ToModel).ToList()
        });
    }

    public static IResult GetSubTypes(MatchEventManager events)
    {
        return Results.Ok(SubTypesOf(events));
    }

    public static IResult GetEvent(Guid id, ClaimsPrincipal user, MatchEventManager events)
    {
        if (!TryGetToken(user, out ServiceTokenOwner? token))
        {
            return Results.Unauthorized();
        }
        MatchEventStatus? status = events.GetStatus(id);
        return status is not null && IsOwn(status, token)
            ? Results.Ok(ToModel(status))
            : Answer(NotFound(id));
    }

    public static IResult CreateEvent([FromBody] CreateEventRequest data, ClaimsPrincipal user, MatchEventManager events)
    {
        if (!TryGetToken(user, out ServiceTokenOwner? token))
        {
            return Results.Unauthorized();
        }
        if (!TryParseTeam(data.teamA, out List<EventPlayerRequest> teamA, out string? parseError)
            || !TryParseTeam(data.teamB, out List<EventPlayerRequest> teamB, out parseError))
        {
            return Refusal(MatchEventError.InvalidRequest, parseError);
        }

        MatchEventResult result = events.CreateEvent(data.name ?? "", data.subType ?? "", teamA, teamB, token);
        log.Info($"SERVICE EVENT CREATE by {Describe(token)}: {data.name}, {data.subType}: "
                 + (result.Succeeded ? $"created {result.Status!.Id}" : $"{result.Error}: {result.Message}"));
        return Answer(result);
    }

    public static IResult ActivateEvent(Guid id, ClaimsPrincipal user, MatchEventManager events)
    {
        return Act(id, user, events, "ACTIVATE", () => events.ActivateEvent(id));
    }

    // The body may be left out, and so may the map
    public static IResult StartMatch(
        Guid id,
        [FromBody] StartMatchRequest? data,
        ClaimsPrincipal user,
        MatchEventManager events)
    {
        string? map = data?.map;
        if (string.IsNullOrWhiteSpace(map))
        {
            map = null;
        }
        return Act(id, user, events, $"START MATCH (map {map ?? "from the pool"})", () => events.StartMatch(id, map));
    }

    public static IResult CompleteEvent(Guid id, ClaimsPrincipal user, MatchEventManager events)
    {
        return Act(id, user, events, "COMPLETE", () => events.CompleteEvent(id));
    }

    public static IResult CancelEvent(Guid id, ClaimsPrincipal user, MatchEventManager events)
    {
        return Act(id, user, events, "CANCEL", () => events.CancelEvent(id));
    }

    private static IResult Act(
        Guid id,
        ClaimsPrincipal user,
        MatchEventManager events,
        string action,
        Func<MatchEventResult> act)
    {
        if (!TryGetToken(user, out ServiceTokenOwner? token))
        {
            return Results.Unauthorized();
        }
        MatchEventResult result = events.GetStatus(id) is { } status && IsOwn(status, token)
            ? act()
            : NotFound(id);
        log.Info($"SERVICE EVENT {action} by {Describe(token)}: {id}"
                 + (result.Succeeded ? "" : $": {result.Error}: {result.Message}"));
        return Answer(result);
    }

    private static bool TryGetToken(ClaimsPrincipal user, [NotNullWhen(true)] out ServiceTokenOwner? token)
    {
        string? id = user.FindFirstValue(ClaimTypes.NameIdentifier);
        token = id is null ? null : new ServiceTokenOwner(id, user.FindFirstValue(ClaimTypes.Name) ?? "");
        return token is not null;
    }

    private static bool IsOwn(MatchEventStatus status, ServiceTokenOwner token) => status.Owner?.Id == token.Id;

    private static MatchEventResult NotFound(Guid id) => MatchEventResult.Fail(MatchEventError.NotFound, $"No event {id}");

    private static IResult Answer(MatchEventResult result)
    {
        return result.Succeeded
            ? Results.Ok(ToModel(result.Status!))
            : Refusal(result.Error, result.Message);
    }

    // As the admin API answers it, with the service API's body
    private static IResult Refusal(MatchEventError kind, string? message) =>
        Refused(kind, new ServiceApiErrorModel { message = message, error = kind.ToString() });

    private static string Describe(ServiceTokenOwner token) => $"service token {token.Id} '{token.Name}'";
}
