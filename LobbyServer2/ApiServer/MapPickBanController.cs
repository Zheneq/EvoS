#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json.Serialization;
using CentralServer.LobbyServer.Chat;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using log4net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace CentralServer.ApiServer;

/// <summary>
/// The admin API's map pick/ban sessions (<see cref="MapPickBanManager"/>): list them, get one, start one for two
/// captains, abort one, and tell the settings of a new one. Each but the last answers with the session, which shows
/// its bans and picks so far, whose turn it is and until when, and once it is completed, the maps of the match. A
/// finished session is listed for a day, then gone. The manager's refusals are answered 400 for a wrong request or an
/// unknown player, 404 for no such session and 409 for an offline or busy captain or a finished session, with the
/// manager's message and the kind of refusal (<see cref="MapPickBanError"/>). A session a service started on the
/// service API (<see cref="ServiceApiMapPickBanController"/>) shows its token (<c>owner</c>); admins see and abort
/// every session.
/// </summary>
public static class MapPickBanController
{
    private static readonly ILog log = LogManager.GetLogger(typeof(MapPickBanController));

    public class StartMapPickBanRequest
    {
        public long captainAAccountId { get; set; }
        public long captainBAccountId { get; set; }
        // 1, 3 or 5
        public int pickCount { get; set; }
        // Seven map names; the default pool if none
        public List<string>? maps { get; set; }
        // How long a captain has for each ban or pick; the default if none
        public int? stepTimeSeconds { get; set; }
    }

    public class MapPickBanChoiceModel
    {
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public MapPickBanAction action { get; set; }
        public long captainAccountId { get; set; }
        public MapModel map { get; set; } = new();
        // Made for the captain once their time was up
        public bool random { get; set; }
        public DateTime at { get; set; }
    }

    public class MapPickBanModel
    {
        public Guid id { get; set; }
        public long captainAAccountId { get; set; }
        public string? captainAHandle { get; set; }
        public long captainBAccountId { get; set; }
        public string? captainBHandle { get; set; }
        public int pickCount { get; set; }
        public List<MapModel> pool { get; set; } = [];
        public int stepTimeSeconds { get; set; }
        public long? startedByAccountId { get; set; }
        public string? startedByHandle { get; set; }
        public ServiceTokenOwnerModel? owner { get; set; }
        public DateTime startedAt { get; set; }
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public MapPickBanState state { get; set; }
        // The bans and picks so far, in order
        public List<MapPickBanChoiceModel> choices { get; set; } = [];
        public int totalSteps { get; set; }
        // Whose turn it is, to do what, and when it is done at random; null once finished
        public long? currentCaptainAccountId { get; set; }
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public MapPickBanAction? currentAction { get; set; }
        public DateTime? stepDeadline { get; set; }
        // The maps of the match, in order, once completed; empty before and if aborted
        public List<MapModel> result { get; set; } = [];
        public DateTime? finishedAt { get; set; }
    }

    public class MapPickBansResponse
    {
        // The sessions in progress and the ones finished in the last day, newest first
        public List<MapPickBanModel> sessions { get; set; } = [];
    }

    // What a new session may have, and has unless the request says otherwise
    public class MapPickBanSettingsResponse
    {
        public List<int> pickCounts { get; set; } = [];
        public int poolSize { get; set; }
        public List<string> defaultPool { get; set; } = [];
        // The maps a pool may have
        public List<MapModel> maps { get; set; } = [];
        public int defaultStepTimeSeconds { get; set; }
        public int minStepTimeSeconds { get; set; }
        public int maxStepTimeSeconds { get; set; }
    }

    // ApiServer.ErrorResponseModel, with the kind of refusal
    public class MapPickBanErrorModel
    {
        public string? message { get; set; }
        public string error { get; set; } = "";
    }

    // The manager and the DAO come from the API server's container, which hands out the lobby's services
    public static IResult GetSessions(ClaimsPrincipal user, MapPickBanManager pickBans, AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out _, out _))
        {
            return error;
        }
        return Results.Ok(new MapPickBansResponse
        {
            sessions = pickBans.GetSessions().Select(session => ToModel(session, accounts)).ToList(),
        });
    }

    public static IResult GetSettings(ClaimsPrincipal user)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out _, out _))
        {
            return error;
        }
        return Results.Ok(Settings());
    }

    internal static MapPickBanSettingsResponse Settings()
    {
        return new MapPickBanSettingsResponse
        {
            pickCounts = [1, 3, 5],
            poolSize = MapPickBanManager.PoolSize,
            defaultPool = MapPickBanManager.DefaultPool.ToList(),
            maps = Maps.GetMapName.Keys.Select(MapModel.Of).ToList(),
            defaultStepTimeSeconds = (int)MapPickBanManager.DefaultStepTime.TotalSeconds,
            minStepTimeSeconds = (int)MapPickBanManager.MinStepTime.TotalSeconds,
            maxStepTimeSeconds = (int)MapPickBanManager.MaxStepTime.TotalSeconds,
        };
    }

    public static IResult GetSession(Guid id, ClaimsPrincipal user, MapPickBanManager pickBans, AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out _, out _))
        {
            return error;
        }
        MapPickBanStatus? session = pickBans.GetSession(id);
        return session is null
            ? Refused(MapPickBanError.NotFound, $"No map pick/ban session {id}")
            : Results.Ok(ToModel(session, accounts));
    }

    public static IResult StartSession(
        [FromBody] StartMapPickBanRequest data,
        ClaimsPrincipal user,
        MapPickBanManager pickBans,
        AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }

        TimeSpan? stepTime = data.stepTimeSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;
        MapPickBanResult result = pickBans.Start(
            data.captainAAccountId, data.captainBAccountId, data.pickCount, data.maps, stepTime, adminAccountId);
        log.Info($"API MAP PICK/BAN START by {adminHandle} ({adminAccountId}): "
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
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }

        MapPickBanResult result = pickBans.Abort(id);
        log.Info($"API MAP PICK/BAN ABORT by {adminHandle} ({adminAccountId}): {id}"
                 + (result.Succeeded ? "" : $": {result.Error}: {result.Message}"));
        return Answer(result, accounts);
    }

    private static IResult Answer(MapPickBanResult result, AccountDao accounts)
    {
        return result.Succeeded
            ? Results.Ok(ToModel(result.Session!, accounts))
            : Refused(result.Error, result.Message);
    }

    private static IResult Refused(MapPickBanError kind, string? message)
    {
        return Refused(kind, new MapPickBanErrorModel { message = message, error = kind.ToString() });
    }

    // With the body of the API answering
    internal static IResult Refused<TBody>(MapPickBanError kind, TBody body)
    {
        return kind switch
        {
            MapPickBanError.InvalidRequest or MapPickBanError.UnknownPlayer => Results.BadRequest(body),
            MapPickBanError.NotFound => Results.NotFound(body),
            MapPickBanError.CaptainOffline or MapPickBanError.CaptainBusy or MapPickBanError.NotInProgress =>
                Results.Conflict(body),
            // Not an ArgumentException, which the API server answers 400
            _ => throw new InvalidOperationException($"No answer for {kind}"),
        };
    }

    internal static MapPickBanModel ToModel(MapPickBanStatus session, AccountDao accounts)
    {
        return new MapPickBanModel
        {
            id = session.Id,
            captainAAccountId = session.CaptainAAccountId,
            captainAHandle = accounts.GetAccount(session.CaptainAAccountId)?.Handle,
            captainBAccountId = session.CaptainBAccountId,
            captainBHandle = accounts.GetAccount(session.CaptainBAccountId)?.Handle,
            pickCount = session.PickCount,
            pool = session.Pool.Select(ToModel).ToList(),
            stepTimeSeconds = (int)session.StepTime.TotalSeconds,
            startedByAccountId = session.StartedByAccountId,
            startedByHandle = session.StartedByAccountId is { } startedBy
                ? accounts.GetAccount(startedBy)?.Handle
                : null,
            owner = session.Owner is { } token ? new ServiceTokenOwnerModel { id = token.Id, name = token.Name } : null,
            startedAt = session.StartedAt,
            state = session.State,
            choices = session.Choices
                .Select(choice => new MapPickBanChoiceModel
                {
                    action = choice.Action,
                    captainAccountId = choice.CaptainAccountId,
                    map = ToModel(choice.Map),
                    random = choice.Random,
                    at = choice.At,
                })
                .ToList(),
            totalSteps = session.TotalSteps,
            currentCaptainAccountId = session.CurrentCaptainAccountId,
            currentAction = session.CurrentAction,
            stepDeadline = session.StepDeadline,
            result = session.Result.Select(ToModel).ToList(),
            finishedAt = session.FinishedAt,
        };
    }

    private static MapModel ToModel(MapOption map)
    {
        return new MapModel { name = map.Name, displayName = map.DisplayName };
    }
}
