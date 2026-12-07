#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using CentralServer.LobbyServer.Event;
using EvoS.Framework.Network.Static;
using log4net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace CentralServer.ApiServer;

/// <summary>
/// The admin API's match events (<see cref="MatchEventManager"/>): list them and the sub types they can be played as,
/// create one, and take it through its states: activate it, start its matches, complete or cancel it. The manager
/// checks every request. Its refusals are answered 400 if the request is wrong whatever the event's state, 404 if there
/// is no such event, and 409 if not now: the event's state, a player busy or offline, no game server free. The body
/// has the manager's message and the kind of refusal (<see cref="MatchEventError"/>). An admin sees and runs every
/// event, a service's included. The service API's events (<see cref="ServiceApiEventController"/>) take and answer the
/// same models.
/// </summary>
public static class MatchEventController
{
    private static readonly ILog log = LogManager.GetLogger(typeof(MatchEventController));

    public class EventPlayerRequestModel
    {
        public long accountId { get; set; }
        // CharacterType names: their own character first, then the ones they control besides it. None or empty for
        // the one they have selected when a match starts.
        public List<string>? characters { get; set; }
    }

    public class CreateEventRequest
    {
        public string? name { get; set; }
        public string? subType { get; set; }
        public List<EventPlayerRequestModel>? teamA { get; set; }
        public List<EventPlayerRequestModel>? teamB { get; set; }
    }

    public class StartMatchRequest
    {
        // Null for one picked from the sub type's pool
        public string? map { get; set; }
    }

    public class EventPlayerModel
    {
        public long accountId { get; set; }
        public string handle { get; set; } = "";
        public List<string> characters { get; set; } = [];
        // The one they play: the event's, unless they control several characters
        public string subType { get; set; } = "";
    }

    public class EventMatchModel
    {
        public string? processCode { get; set; }
        public string? map { get; set; }
        public DateTime startedAt { get; set; }
        public DateTime? endedAt { get; set; }
        public string outcome { get; set; } = "";
        public string? gameStatus { get; set; }
        public int turns { get; set; }
        public int teamAPoints { get; set; }
        public int teamBPoints { get; set; }
    }

    public class EventServiceTokenModel
    {
        public string id { get; set; } = "";
        public string name { get; set; } = "";
    }

    public class EventModel
    {
        public Guid id { get; set; }
        public string name { get; set; } = "";
        public string state { get; set; } = "";
        public string subType { get; set; } = "";
        public List<EventPlayerModel> teamA { get; set; } = [];
        public List<EventPlayerModel> teamB { get; set; } = [];
        public DateTime createdAt { get; set; }
        public EventServiceTokenModel? owner { get; set; }
        public DateTime? finishedAt { get; set; }
        public List<EventMatchModel> matches { get; set; } = [];
    }

    public class EventsResponse
    {
        public List<EventModel> events { get; set; } = [];
    }

    public class MapModel
    {
        public string name { get; set; } = "";
        public string displayName { get; set; } = "";
    }

    public class EventSubTypeModel
    {
        public string name { get; set; } = "";
        public int teamACharacters { get; set; }
        public int teamBCharacters { get; set; }
        public List<int> charactersPerPlayer { get; set; } = [];
        public List<MapModel> maps { get; set; } = [];
    }

    public class EventSubTypesResponse
    {
        public List<EventSubTypeModel> subTypes { get; set; } = [];
    }

    // ApiServer.ErrorResponseModel, with the kind of refusal
    public class EventErrorModel
    {
        public string? message { get; set; }
        public string error { get; set; } = "";
    }

    // The manager comes from the API server's container, which hands out the lobby's services
    public static IResult ListEvents(ClaimsPrincipal user, MatchEventManager events)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out _, out _))
        {
            return error;
        }
        return Results.Ok(new EventsResponse { events = events.GetEvents().Select(ToModel).ToList() });
    }

    public static IResult GetEvent(Guid id, ClaimsPrincipal user, MatchEventManager events)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out _, out _))
        {
            return error;
        }
        MatchEventStatus? status = events.GetStatus(id);
        return status is null
            ? Refused(MatchEventError.NotFound, $"No event {id}")
            : Results.Ok(ToModel(status));
    }

    public static IResult GetSubTypes(ClaimsPrincipal user, MatchEventManager events)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out _, out _))
        {
            return error;
        }
        return Results.Ok(SubTypesOf(events));
    }

    internal static EventSubTypesResponse SubTypesOf(MatchEventManager events)
    {
        return new EventSubTypesResponse
        {
            subTypes = events.GetSubTypes()
                .Select(st => new EventSubTypeModel
                {
                    name = st.Name,
                    teamACharacters = st.TeamACharacters,
                    teamBCharacters = st.TeamBCharacters,
                    charactersPerPlayer = st.CharactersPerPlayer.ToList(),
                    maps = st.Maps
                        .Select(map => new MapModel { name = map, displayName = Maps.GetMapName.GetValueOrDefault(map, map) })
                        .ToList(),
                })
                .ToList()
        };
    }

    public static IResult CreateEvent([FromBody] CreateEventRequest data, ClaimsPrincipal user, MatchEventManager events)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }
        if (!TryParseTeam(data.teamA, out List<EventPlayerRequest> teamA, out string? parseError)
            || !TryParseTeam(data.teamB, out List<EventPlayerRequest> teamB, out parseError))
        {
            return Refused(MatchEventError.InvalidRequest, parseError);
        }

        MatchEventResult result = events.CreateEvent(data.name ?? "", data.subType ?? "", teamA, teamB);
        log.Info($"API EVENT CREATE by {adminHandle} ({adminAccountId}): {data.name}, {data.subType}: "
                 + (result.Succeeded ? $"created {result.Status!.Id}" : $"{result.Error}: {result.Message}"));
        return Answer(result);
    }

    public static IResult ActivateEvent(Guid id, ClaimsPrincipal user, MatchEventManager events)
    {
        return Act(id, user, "ACTIVATE", () => events.ActivateEvent(id));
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
        return Act(id, user, $"START MATCH (map {map ?? "from the pool"})", () => events.StartMatch(id, map));
    }

    public static IResult CompleteEvent(Guid id, ClaimsPrincipal user, MatchEventManager events)
    {
        return Act(id, user, "COMPLETE", () => events.CompleteEvent(id));
    }

    public static IResult CancelEvent(Guid id, ClaimsPrincipal user, MatchEventManager events)
    {
        return Act(id, user, "CANCEL", () => events.CancelEvent(id));
    }

    private static IResult Act(Guid id, ClaimsPrincipal user, string action, Func<MatchEventResult> act)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }
        MatchEventResult result = act();
        log.Info($"API EVENT {action} by {adminHandle} ({adminAccountId}): {id}"
                 + (result.Succeeded ? "" : $": {result.Error}: {result.Message}"));
        return Answer(result);
    }

    private static IResult Answer(MatchEventResult result)
    {
        return result.Succeeded
            ? Results.Ok(ToModel(result.Status!))
            : Refused(result.Error, result.Message);
    }

    internal static IResult Refused(MatchEventError kind, string? message)
    {
        return Refused(kind, new EventErrorModel { message = message, error = kind.ToString() });
    }

    // With the body of the API answering: the admin API's or the service API's
    internal static IResult Refused<TBody>(MatchEventError kind, TBody body)
    {
        return kind switch
        {
            MatchEventError.InvalidRequest => Results.BadRequest(body),
            MatchEventError.NotFound => Results.NotFound(body),
            MatchEventError.WrongState
                or MatchEventError.PlayerInAnotherEvent
                or MatchEventError.PlayerOffline
                or MatchEventError.PlayerInGame
                or MatchEventError.NoGameServer
                or MatchEventError.MatchCalledOff => Results.Conflict(body),
            // Not an ArgumentException, which the API server answers 400
            _ => throw new InvalidOperationException($"No answer for {kind}"),
        };
    }

    // Characters by their CharacterType names; a number is not one. The manager refuses one that cannot be played. A
    // player may be null in the JSON, though not in the model.
    internal static bool TryParseTeam(
        List<EventPlayerRequestModel?>? models,
        out List<EventPlayerRequest> team,
        out string? error)
    {
        team = [];
        foreach (EventPlayerRequestModel? model in models ?? [])
        {
            if (model is null)
            {
                error = "A team has a player that is null";
                return false;
            }
            List<CharacterType> characters = [];
            foreach (string name in model.characters ?? [])
            {
                if (!Enum.TryParse(name, out CharacterType character) || Enum.GetName(character) != name)
                {
                    error = $"Unknown character {name}";
                    return false;
                }
                characters.Add(character);
            }
            team.Add(new EventPlayerRequest(model.accountId, characters));
        }
        error = null;
        return true;
    }

    internal static EventModel ToModel(MatchEventStatus status)
    {
        return new EventModel
        {
            id = status.Id,
            name = status.Name,
            state = status.State.ToString(),
            subType = status.SubTypes[0],
            teamA = status.TeamA.Select(p => ToModel(p, status)).ToList(),
            teamB = status.TeamB.Select(p => ToModel(p, status)).ToList(),
            createdAt = status.CreatedAt,
            owner = status.Owner is { } token
                ? new EventServiceTokenModel { id = token.Id, name = token.Name }
                : null,
            finishedAt = status.FinishedAt,
            matches = status.Matches.Select(ToModel).ToList(),
        };
    }

    private static EventPlayerModel ToModel(EventPlayer player, MatchEventStatus status)
    {
        return new EventPlayerModel
        {
            accountId = player.AccountId,
            handle = player.Handle,
            characters = player.Characters.Select(c => c.ToString()).ToList(),
            subType = status.SubTypes[player.SubTypeIndex],
        };
    }

    private static EventMatchModel ToModel(EventMatch match)
    {
        return new EventMatchModel
        {
            processCode = match.ProcessCode,
            map = match.Map,
            startedAt = match.StartedAt,
            endedAt = match.EndedAt,
            outcome = match.Outcome.ToString(),
            gameStatus = match.GameStatus?.ToString(),
            turns = match.Turns,
            teamAPoints = match.TeamAPoints,
            teamBPoints = match.TeamBPoints,
        };
    }
}
