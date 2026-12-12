#nullable enable
using System;
using System.Collections.Generic;
using System.Security.Claims;
using CentralServer.LobbyServer.Chat;
using EvoS.Framework.DataAccess.Daos;
using log4net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace CentralServer.ApiServer;

/// <summary>
/// The admin API's tournament (<see cref="TournamentManager"/>), the one the <c>Tournament</c> bot takes commands for:
/// list it, get it, create one, rename it and end it. Each but the list answers with the tournament. An admin's
/// tournament is for trying the bot out: the lobby answers its commands itself. A service's, created on the service
/// API, shows its token (<c>owner</c>); admins see, rename and end either. The manager's refusals are answered 400 for
/// a wrong name, 404 for no such tournament and 409 while another exists, with the manager's message and the kind of
/// refusal (<see cref="TournamentError"/>).
/// </summary>
public static class TournamentController
{
    private static readonly ILog log = LogManager.GetLogger(typeof(TournamentController));

    // To create a tournament or rename it
    public class TournamentRequest
    {
        public string? name { get; set; }
    }

    public class TournamentModel
    {
        public Guid id { get; set; }
        public string name { get; set; } = "";
        public DateTime createdAt { get; set; }
        // The admin who created it, for an admin's
        public long? createdByAccountId { get; set; }
        public string? createdByHandle { get; set; }
        // The service token that created it, for a service's
        public ServiceTokenOwnerModel? owner { get; set; }
    }

    public class TournamentsResponse
    {
        // The tournament, if there is one: one at a time
        public List<TournamentModel> tournaments { get; set; } = [];
    }

    // ApiServer.ErrorResponseModel, with the kind of refusal
    public class TournamentErrorModel
    {
        public string? message { get; set; }
        public string error { get; set; } = "";
    }

    // The manager and the DAO come from the API server's container, which hands out the lobby's services
    public static IResult GetTournaments(ClaimsPrincipal user, TournamentManager tournaments, AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out _, out _))
        {
            return error;
        }
        Tournament? tournament = tournaments.Get();
        return Results.Ok(new TournamentsResponse
        {
            tournaments = tournament is null ? [] : [ToModel(tournament, accounts)],
        });
    }

    public static IResult GetTournament(
        Guid id,
        ClaimsPrincipal user,
        TournamentManager tournaments,
        AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out _, out _))
        {
            return error;
        }
        Tournament? tournament = tournaments.Get(id);
        return tournament is null
            ? Refused(TournamentError.NotFound, $"No tournament {id}")
            : Results.Ok(ToModel(tournament, accounts));
    }

    public static IResult CreateTournament(
        [FromBody] TournamentRequest data,
        ClaimsPrincipal user,
        TournamentManager tournaments,
        AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }

        TournamentResult result = tournaments.Create(data.name, adminAccountId);
        log.Info($"API TOURNAMENT CREATE by {adminHandle} ({adminAccountId}): '{data.name}': "
                 + (result.Succeeded ? $"created {result.Tournament!.Id}" : $"{result.Error}: {result.Message}"));
        return Answer(result, accounts);
    }

    public static IResult RenameTournament(
        Guid id,
        [FromBody] TournamentRequest data,
        ClaimsPrincipal user,
        TournamentManager tournaments,
        AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }

        TournamentResult result = tournaments.Rename(id, data.name);
        log.Info($"API TOURNAMENT RENAME by {adminHandle} ({adminAccountId}): {id} '{data.name}'"
                 + (result.Succeeded ? "" : $": {result.Error}: {result.Message}"));
        return Answer(result, accounts);
    }

    public static IResult EndTournament(
        Guid id,
        ClaimsPrincipal user,
        TournamentManager tournaments,
        AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }

        TournamentResult result = tournaments.End(id);
        log.Info($"API TOURNAMENT END by {adminHandle} ({adminAccountId}): {id}"
                 + (result.Succeeded ? "" : $": {result.Error}: {result.Message}"));
        return Answer(result, accounts);
    }

    private static IResult Answer(TournamentResult result, AccountDao accounts)
    {
        return result.Succeeded
            ? Results.Ok(ToModel(result.Tournament!, accounts))
            : Refused(result.Error, result.Message);
    }

    private static IResult Refused(TournamentError kind, string? message)
    {
        return Refused(kind, new TournamentErrorModel { message = message, error = kind.ToString() });
    }

    // With the body of the API answering
    internal static IResult Refused<TBody>(TournamentError kind, TBody body)
    {
        return kind switch
        {
            TournamentError.InvalidRequest => Results.BadRequest(body),
            TournamentError.NotFound => Results.NotFound(body),
            TournamentError.TournamentExists or TournamentError.NoWebhook => Results.Conflict(body),
            // Not an ArgumentException, which the API server answers 400
            _ => throw new InvalidOperationException($"No answer for {kind}"),
        };
    }

    internal static TournamentModel ToModel(Tournament tournament, AccountDao accounts)
    {
        return new TournamentModel
        {
            id = tournament.Id,
            name = tournament.Name,
            createdAt = tournament.CreatedAt,
            createdByAccountId = tournament.CreatedByAccountId,
            createdByHandle = tournament.CreatedByAccountId is { } createdBy
                ? accounts.GetAccount(createdBy)?.Handle
                : null,
            owner = tournament.Owner is { } token
                ? new ServiceTokenOwnerModel { id = token.Id, name = token.Name }
                : null,
        };
    }
}
