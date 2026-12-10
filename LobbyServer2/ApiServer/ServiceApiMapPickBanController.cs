#nullable enable
using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Security.Claims;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Chat;
using EvoS.Framework.DataAccess.Daos;
using log4net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using static CentralServer.ApiServer.MapPickBanController;

namespace CentralServer.ApiServer;

/// <summary>
/// The service API's map pick/ban sessions (<see cref="MapPickBanManager"/>, <see cref="ServiceScope.MapPickBan"/>): a
/// service starts sessions for two captains and follows them as an admin does, with the admin API's models and answers
/// (<see cref="MapPickBanController"/>), but only its own. A session is the token's it was started with
/// (<see cref="MapPickBanStatus.Owner"/>), and to a token any other session, an admin's or another token's, does not
/// exist: it is not listed, and asking for it answers 404. Admins see and abort every session.
/// </summary>
public static class ServiceApiMapPickBanController
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ServiceApiMapPickBanController));

    private const string Scope = "Scope: `MapPickBan`.";
    private const string NotFoundAsGet = "404 (`NotFound`) if there is no such session of the token's";

    public static void MapRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/service/mapPickBan", ListSessions)
            .RequireScope(ServiceScope.MapPickBan)
            .WithTags("Map pick/ban")
            .WithSummary("The calling token's map pick/ban sessions")
            .WithDescription(
                "The token's sessions in progress and the ones finished in the last day, newest first, as " +
                "`GET /api/service/mapPickBan/{id}` shows them. Sessions an admin or another token started are not " +
                $"listed. {Scope}")
            .Produces<MapPickBansResponse>();

        app.MapGet("/api/service/mapPickBan/settings", GetSettings)
            .RequireScope(ServiceScope.MapPickBan)
            .WithTags("Map pick/ban")
            .WithSummary("What a new session may have")
            .WithDescription(
                "The numbers of maps a session can set (`pickCounts`); the size of a pool (`poolSize`) and the pool " +
                "a session has if it is given none (`defaultPool`), by the maps' names in the game; every map a pool " +
                "may have (`maps`), with the name players see; and how long a captain has for each turn, in seconds: " +
                "by default, at least and at most. " + Scope)
            .Produces<MapPickBanSettingsResponse>();

        app.MapGet("/api/service/mapPickBan/{id:guid}", GetSession)
            .RequireScope(ServiceScope.MapPickBan)
            .WithTags("Map pick/ban")
            .WithSummary("A map pick/ban session of the calling token")
            .WithDescription(
                "The session's `state`: `InProgress` once started, then `Completed` after the last turn, or " +
                "`Aborted`; each but `InProgress` is final, and `finishedAt` is when the session got it. Its " +
                "`choices`, the bans and picks so far in order: each with the captain whose turn it was, the map, " +
                "and whether it was made at random (`random`) because the captain did not answer in time. While it " +
                "is in progress, whose turn it is (`currentCaptainAccountId`), to do what (`currentAction`: `Ban` " +
                "or `Pick`), and when the turn is taken at random (`stepDeadline`). Once it is completed, the maps " +
                "of the match in order (`result`): the picks, then the map left. A finished session is shown for a " +
                "day after it finished, then it is gone.\n\n" +
                $"Refused with {NotFoundAsGet}: an admin's and another token's are not shown. {Scope}")
            .Produces<MapPickBanModel>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status404NotFound);

        app.MapPost("/api/service/mapPickBan", StartSession)
            .RequireScope(ServiceScope.MapPickBan)
            .WithTags("Map pick/ban")
            .WithSummary("Start a map pick/ban session")
            .WithDescription(
                "Starts a session for two captains, which is the calling token's: on this API only the token sees " +
                "and aborts it, and only the token gets its webhooks (`mapPickBan.choice` for each ban and pick, and " +
                "`mapPickBan.finished`, in this API's description). The lobby's `Maps` chat bot whispers the " +
                "captain whose turn it is the maps left, and they answer by whispering back a number or a map's " +
                "name. Captain A (`captainAAccountId`) bans first, then the captains take turns, six in all: for 1 " +
                "map (`pickCount`), six bans; for 3, two bans, two picks and two bans; for 5, two bans and four " +
                "picks. The maps of the match are the picks, then the map left. Everyone in either captain's group " +
                "is told each ban and pick, and the maps of the match at the end.\n\n" +
                "`maps` is the pool: " + MapPickBanManager.PoolSize + " different maps by their names in the game " +
                "(`GET /api/service/mapPickBan/settings`), the default pool if left out. `stepTimeSeconds` is how " +
                $"long a captain has for each turn, from {(int)MapPickBanManager.MinStepTime.TotalSeconds} to " +
                $"{(int)MapPickBanManager.MaxStepTime.TotalSeconds}, and " +
                $"{(int)MapPickBanManager.DefaultStepTime.TotalSeconds} if left out. A turn not taken in time is " +
                "taken at random, so every session ends. A captain who logs out stays in the session, and their " +
                "time runs on; they are asked again when they log in.\n\n" +
                "Refused with 400 for a number of maps not of `pickCounts`, one captain twice, a time out of range " +
                "or a wrong pool (`InvalidRequest`), or no such player (`UnknownPlayer`); and 409 for a captain who " +
                "is not online (`CaptainOffline`) or is a captain in another session in progress, whoever started " +
                $"it (`CaptainBusy`). {Scope}")
            .Produces<MapPickBanModel>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status400BadRequest)
            .Produces<ServiceApiErrorModel>(StatusCodes.Status409Conflict);

        app.MapPost("/api/service/mapPickBan/{id:guid}/abort", AbortSession)
            .RequireScope(ServiceScope.MapPickBan)
            .WithTags("Map pick/ban")
            .WithSummary("Abort a map pick/ban session")
            .WithDescription(
                "From `InProgress` to `Aborted`, which is final: the session sets no maps. Both captains' groups " +
                "are told, and the captains can be in another session. The token gets a `mapPickBan.finished` " +
                "webhook, as it does when an admin aborts the session.\n\n" +
                $"Refused with {NotFoundAsGet}, and 409 (`NotInProgress`) for a session that is finished already: " +
                $"completed or aborted. {Scope}")
            .Produces<MapPickBanModel>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status404NotFound)
            .Produces<ServiceApiErrorModel>(StatusCodes.Status409Conflict);
    }

    // The manager and the DAO come from the API server's container, which hands out the lobby's services
    public static IResult ListSessions(ClaimsPrincipal user, MapPickBanManager pickBans, AccountDao accounts)
    {
        if (!TryGetToken(user, out ServiceTokenOwner? token))
        {
            return Results.Unauthorized();
        }
        return Results.Ok(new MapPickBansResponse
        {
            sessions = pickBans.GetSessions()
                .Where(session => IsOwn(session, token))
                .Select(session => ToModel(session, accounts))
                .ToList(),
        });
    }

    public static IResult GetSettings(ClaimsPrincipal user)
    {
        return TryGetToken(user, out _) ? Results.Ok(Settings()) : Results.Unauthorized();
    }

    public static IResult GetSession(Guid id, ClaimsPrincipal user, MapPickBanManager pickBans, AccountDao accounts)
    {
        if (!TryGetToken(user, out ServiceTokenOwner? token))
        {
            return Results.Unauthorized();
        }
        MapPickBanStatus? session = pickBans.GetSession(id);
        return session is not null && IsOwn(session, token)
            ? Results.Ok(ToModel(session, accounts))
            : Answer(NotFound(id), accounts);
    }

    public static IResult StartSession(
        [FromBody] StartMapPickBanRequest data,
        ClaimsPrincipal user,
        MapPickBanManager pickBans,
        AccountDao accounts)
    {
        if (!TryGetToken(user, out ServiceTokenOwner? token))
        {
            return Results.Unauthorized();
        }

        TimeSpan? stepTime = data.stepTimeSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;
        MapPickBanResult result = pickBans.Start(
            data.captainAAccountId, data.captainBAccountId, data.pickCount, data.maps, stepTime, token);
        log.Info($"SERVICE MAP PICK/BAN START by {Describe(token)}: "
                 + $"captains {data.captainAAccountId} and {data.captainBAccountId}: "
                 + (result.Succeeded ? $"started {result.Session!.Id}" : $"{result.Error}: {result.Message}"));
        return Answer(result, accounts);
    }

    public static IResult AbortSession(
        Guid id,
        ClaimsPrincipal user,
        MapPickBanManager pickBans,
        AccountDao accounts)
    {
        if (!TryGetToken(user, out ServiceTokenOwner? token))
        {
            return Results.Unauthorized();
        }

        // The owner never changes, so the session is still the token's when it is aborted
        MapPickBanResult result = pickBans.GetSession(id) is { } session && IsOwn(session, token)
            ? pickBans.Abort(id)
            : NotFound(id);
        log.Info($"SERVICE MAP PICK/BAN ABORT by {Describe(token)}: {id}"
                 + (result.Succeeded ? "" : $": {result.Error}: {result.Message}"));
        return Answer(result, accounts);
    }

    private static bool TryGetToken(ClaimsPrincipal user, [NotNullWhen(true)] out ServiceTokenOwner? token)
    {
        string? id = user.FindFirstValue(ClaimTypes.NameIdentifier);
        token = id is null ? null : new ServiceTokenOwner(id, user.FindFirstValue(ClaimTypes.Name) ?? "");
        return token is not null;
    }

    private static bool IsOwn(MapPickBanStatus session, ServiceTokenOwner token) => session.Owner?.Id == token.Id;

    private static MapPickBanResult NotFound(Guid id) =>
        MapPickBanResult.Fail(MapPickBanError.NotFound, $"No map pick/ban session {id}");

    // As the admin API answers it, with the service API's body
    private static IResult Answer(MapPickBanResult result, AccountDao accounts)
    {
        return result.Succeeded
            ? Results.Ok(ToModel(result.Session!, accounts))
            : Refused(result.Error,
                new ServiceApiErrorModel { message = result.Message, error = result.Error.ToString() });
    }

    private static string Describe(ServiceTokenOwner token) => $"service token {token.Id} '{token.Name}'";
}
