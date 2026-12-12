#nullable enable
using System;
using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using CentralServer.LobbyServer.Chat;
using EvoS.Framework.DataAccess.Daos;
using log4net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using static CentralServer.ApiServer.TournamentController;

namespace CentralServer.ApiServer;

/// <summary>
/// The service API's tournament (<see cref="TournamentManager"/>, <see cref="ServiceScope.Tournament"/>): a service
/// creates the tournament the <c>Tournament</c> bot takes players' commands for, and runs it: the bot sends it each
/// command (<see cref="TournamentCalls"/>). It sees and changes the tournament as an admin does, with the admin API's
/// models and answers (<see cref="TournamentController"/>), but only its own. A tournament is the token's it was
/// created with (<see cref="Tournament.Owner"/>), and to a token any other, an admin's or another token's, does not
/// exist: it is not listed, and asking for it answers 404; creating one while it exists still answers 409, as one runs
/// at a time.
/// </summary>
public static class ServiceApiTournamentController
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ServiceApiTournamentController));

    private const string Scope = "Scope: `Tournament`.";
    private const string NotFoundAsGet = "404 (`NotFound`) if there is no such tournament of the token's";

    public static void MapRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/service/tournament", ListTournaments)
            .RequireScope(ServiceScope.Tournament)
            .WithTags("Tournament")
            .WithSummary("The calling token's tournament")
            .WithDescription(
                "The token's tournament, if it has one, as `GET /api/service/tournament/{id}` shows it, in a list: " +
                "the lobby runs one tournament at a time. One an admin or another token created is not listed. " +
                Scope)
            .Produces<TournamentsResponse>();

        app.MapGet("/api/service/tournament/{id:guid}", GetTournament)
            .RequireScope(ServiceScope.Tournament)
            .WithTags("Tournament")
            .WithSummary("A tournament of the calling token")
            .WithDescription(
                "The tournament: its `id`, the `name` the bot calls it by, when it was created (`createdAt`), and " +
                "the token that created it (`owner`). The lobby keeps nothing else of it: the teams are the " +
                "service's.\n\n" +
                $"Refused with {NotFoundAsGet}: an admin's and another token's are not shown. {Scope}")
            .Produces<TournamentModel>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status404NotFound);

        app.MapPost("/api/service/tournament", CreateTournament)
            .RequireScope(ServiceScope.Tournament)
            .WithTags("Tournament")
            .WithSummary("Create the tournament")
            .WithDescription(
                "Creates the tournament the lobby's `Tournament` chat bot takes players' commands for, which is the " +
                "calling token's: on this API only the token sees, renames and ends it. Players whisper the bot " +
                "`register <team name>`, `add-player <player> ...`, `remove-player <player> ...`, `status` and " +
                "`withdraw`; the bot checks only what it must (the team name's length, the players' accounts, that " +
                "the players added are the sender's friends), sends each command to the token's webhook URL as a " +
                $"call (`{TournamentCalls.RegisterType}`, `{TournamentCalls.AddPlayersType}`, " +
                $"`{TournamentCalls.RemovePlayersType}`, `{TournamentCalls.StatusType}` and " +
                $"`{TournamentCalls.WithdrawType}`: see Calls in this API's description), and whispers the answer " +
                "back to the player. The service keeps the teams and decides: whether registration is open, team " +
                "sizes, who may do what. To ask a player something, such as whether they agree to join a team, it " +
                "sends them a prompt (`POST /api/service/prompt`). Only the token gets the tournament's calls and " +
                $"its `{TournamentWebhooks.EndedType}` webhook.\n\n" +
                $"`name`, which the bot calls the tournament by: trimmed, {TournamentManager.MaxNameLength} " +
                "characters at most.\n\n" +
                "Refused with 400 (`InvalidRequest`) for no name or one too long; and 409 for a token with no " +
                "webhook URL (`NoWebhook`), which an admin sets on the token, or while a tournament exists, " +
                $"whoever created it (`TournamentExists`): one runs at a time. {Scope}")
            .Produces<TournamentModel>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status400BadRequest)
            .Produces<ServiceApiErrorModel>(StatusCodes.Status409Conflict);

        app.MapPut("/api/service/tournament/{id:guid}", RenameTournament)
            .RequireScope(ServiceScope.Tournament)
            .WithTags("Tournament")
            .WithSummary("Rename the tournament")
            .WithDescription(
                "Gives the tournament a new `name`, as a new one takes it: the bot calls it so from then on, and " +
                "the commands it sends carry it.\n\n" +
                $"Refused with 400 (`InvalidRequest`) for no name or one too long, and {NotFoundAsGet}. {Scope}")
            .Produces<TournamentModel>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status400BadRequest)
            .Produces<ServiceApiErrorModel>(StatusCodes.Status404NotFound);

        app.MapPost("/api/service/tournament/{id:guid}/end", EndTournament)
            .RequireScope(ServiceScope.Tournament)
            .WithTags("Tournament")
            .WithSummary("End the tournament")
            .WithDescription(
                "Ends the tournament, which deletes it: the bot tells players who whisper it that no tournament is " +
                "running, and a new one may be created. Answered with the tournament as it was. The token gets a " +
                $"`{TournamentWebhooks.EndedType}` webhook, as it does when an admin ends it.\n\n" +
                $"Refused with {NotFoundAsGet}. {Scope}")
            .Produces<TournamentModel>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status404NotFound);
    }

    // The manager and the DAO come from the API server's container, which hands out the lobby's services
    public static IResult ListTournaments(ClaimsPrincipal user, TournamentManager tournaments, AccountDao accounts)
    {
        if (!TryGetToken(user, out ServiceTokenOwner? token))
        {
            return Results.Unauthorized();
        }
        Tournament? tournament = tournaments.Get();
        return Results.Ok(new TournamentsResponse
        {
            tournaments = tournament is not null && IsOwn(tournament, token) ? [ToModel(tournament, accounts)] : [],
        });
    }

    public static IResult GetTournament(
        Guid id,
        ClaimsPrincipal user,
        TournamentManager tournaments,
        AccountDao accounts)
    {
        if (!TryGetToken(user, out ServiceTokenOwner? token))
        {
            return Results.Unauthorized();
        }
        Tournament? tournament = tournaments.Get(id);
        return tournament is not null && IsOwn(tournament, token)
            ? Results.Ok(ToModel(tournament, accounts))
            : Answer(NotFound(id), accounts);
    }

    public static IResult CreateTournament(
        [FromBody] TournamentRequest data,
        ClaimsPrincipal user,
        TournamentManager tournaments,
        AccountDao accounts)
    {
        if (!TryGetToken(user, out ServiceTokenOwner? token))
        {
            return Results.Unauthorized();
        }

        TournamentResult result = tournaments.Create(data.name, token);
        log.Info($"SERVICE TOURNAMENT CREATE by {Describe(token)}: '{data.name}': "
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
        if (!TryGetToken(user, out ServiceTokenOwner? token))
        {
            return Results.Unauthorized();
        }

        // The owner never changes and an id is never reused, so the tournament is still the token's when renamed
        TournamentResult result = tournaments.Get(id) is { } tournament && IsOwn(tournament, token)
            ? tournaments.Rename(id, data.name)
            : NotFound(id);
        log.Info($"SERVICE TOURNAMENT RENAME by {Describe(token)}: {id} '{data.name}'"
                 + (result.Succeeded ? "" : $": {result.Error}: {result.Message}"));
        return Answer(result, accounts);
    }

    public static IResult EndTournament(
        Guid id,
        ClaimsPrincipal user,
        TournamentManager tournaments,
        AccountDao accounts)
    {
        if (!TryGetToken(user, out ServiceTokenOwner? token))
        {
            return Results.Unauthorized();
        }

        TournamentResult result = tournaments.Get(id) is { } tournament && IsOwn(tournament, token)
            ? tournaments.End(id)
            : NotFound(id);
        log.Info($"SERVICE TOURNAMENT END by {Describe(token)}: {id}"
                 + (result.Succeeded ? "" : $": {result.Error}: {result.Message}"));
        return Answer(result, accounts);
    }

    private static bool TryGetToken(ClaimsPrincipal user, [NotNullWhen(true)] out ServiceTokenOwner? token)
    {
        string? id = user.FindFirstValue(ClaimTypes.NameIdentifier);
        token = id is null ? null : new ServiceTokenOwner(id, user.FindFirstValue(ClaimTypes.Name) ?? "");
        return token is not null;
    }

    private static bool IsOwn(Tournament tournament, ServiceTokenOwner token) => tournament.Owner?.Id == token.Id;

    private static TournamentResult NotFound(Guid id) =>
        TournamentResult.Fail(TournamentError.NotFound, $"No tournament {id}");

    // As the admin API answers it, with the service API's body
    private static IResult Answer(TournamentResult result, AccountDao accounts)
    {
        return result.Succeeded
            ? Results.Ok(ToModel(result.Tournament!, accounts))
            : Refused(result.Error,
                new ServiceApiErrorModel { message = result.Message, error = result.Error.ToString() });
    }

    private static string Describe(ServiceTokenOwner token) => $"service token {token.Id} '{token.Name}'";
}
