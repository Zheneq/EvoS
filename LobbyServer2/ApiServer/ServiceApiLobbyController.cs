#nullable enable
using System.Collections.Generic;
using System.Linq;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace CentralServer.ApiServer;

/// <summary>
/// The service API's view of the lobby, read only: its status (<see cref="ServiceScope.LobbyStatus"/>), and players
/// looked up by handle or account id (<see cref="ServiceScope.Players"/>), each as the public status shows a player.
/// </summary>
public static class ServiceApiLobbyController
{
    /// <summary>The most players one batch lookup takes.</summary>
    public const int MaxBatchSize = 100;

    public class PlayerBatchRequest
    {
        public List<long>? accountIds { get; set; }
    }

    public class PlayersResponse
    {
        public List<StatusController.Player> players { get; set; } = [];
    }

    public static void MapRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/service/lobby/status", StatusController.GetSimpleStatus)
            .RequireScope(ServiceScope.LobbyStatus)
            .WithTags("Lobby")
            .WithSummary("The lobby's status")
            .WithDescription(
                "The players online or in a game, the queues, the game servers in use and the games. A game's map " +
                "and characters are hidden until its players pick their loadouts. The same as the public status of " +
                "the user API. Scope: `LobbyStatus`.")
            .Produces<StatusController.Status>();

        app.MapGet("/api/service/player", GetPlayerByHandle)
            .RequireScope(ServiceScope.Players)
            .WithTags("Players")
            .WithSummary("A player by handle")
            .WithDescription(
                "The player whose user name is the handle's part before `#`, as the lobby finds a player by handle; " +
                "the number after it is not checked. Refused with 404 (`NotFound`) if there is none. " +
                "Scope: `Players`.")
            .Produces<StatusController.Player>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status404NotFound);

        app.MapGet("/api/service/player/{accountId:long}", GetPlayer)
            .RequireScope(ServiceScope.Players)
            .WithTags("Players")
            .WithSummary("A player by account id")
            .WithDescription("Refused with 404 (`NotFound`) if there is none. Scope: `Players`.")
            .Produces<StatusController.Player>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status404NotFound);

        app.MapPost("/api/service/player/batch", GetPlayers)
            .RequireScope(ServiceScope.Players)
            .WithTags("Players")
            .WithSummary("Players by account id")
            .WithDescription(
                $"The players of up to {MaxBatchSize} account ids, in the order asked, each once; an id of no " +
                "player is left out. Refused with 400 (`InvalidRequest`) for no ids or too many. Scope: `Players`.")
            .Produces<PlayersResponse>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status400BadRequest);
    }

    // The DAOs and the session registry come from the API server's container, which hands out the lobby's services
    public static IResult GetPlayerByHandle(
        string handle,
        LoginDao logins,
        AccountDao accounts,
        ISessionRegistry sessions)
    {
        long? accountId = logins.Find(LobbyServerUtils.ExtractUsername(handle).ToLower())?.AccountId;
        PersistedAccountData? account = accountId is { } id ? accounts.GetAccount(id) : null;
        return account is null
            ? Results.NotFound(Error("NotFound", $"No player {handle}"))
            : Results.Ok(ToModel(account, sessions));
    }

    public static IResult GetPlayer(long accountId, AccountDao accounts, ISessionRegistry sessions)
    {
        PersistedAccountData? account = accounts.GetAccount(accountId);
        return account is null
            ? Results.NotFound(Error("NotFound", $"No player {accountId}"))
            : Results.Ok(ToModel(account, sessions));
    }

    public static IResult GetPlayers([FromBody] PlayerBatchRequest data, AccountDao accounts, ISessionRegistry sessions)
    {
        List<long> accountIds = data.accountIds?.Distinct().ToList() ?? [];
        if (accountIds.Count == 0 || accountIds.Count > MaxBatchSize)
        {
            return Results.BadRequest(
                Error("InvalidRequest", $"From 1 to {MaxBatchSize} account ids, not {accountIds.Count}"));
        }

        return Results.Ok(new PlayersResponse
        {
            players = accountIds
                .Select(accounts.GetAccount)
                .OfType<PersistedAccountData>()
                .Select(account => ToModel(account, sessions))
                .ToList()
        });
    }

    private static ServiceApiErrorModel Error(string error, string message) => new() { message = message, error = error };

    private static StatusController.Player ToModel(PersistedAccountData account, ISessionRegistry sessions) =>
        StatusController.Player.Of(account, null, sessions.GetClientConnection(account.AccountId));
}
