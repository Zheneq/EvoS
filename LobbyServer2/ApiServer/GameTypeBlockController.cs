using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using CentralServer.LobbyServer.Gamemode;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using log4net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace CentralServer.ApiServer;

/// <summary>
/// The admin API's per-player blocks (<see cref="GameTypeAvailabilityManager"/>): list, add, edit and lift. Admins set
/// them before an event, so that a player does not start or join something by mistake, and may change any block, an
/// event's included. Adding never replaces a block and editing never re-creates a lifted one, so that an admin working
/// from a stale list is told so instead.
/// </summary>
public static class GameTypeBlockController
{
    private static readonly ILog log = LogManager.GetLogger(typeof(GameTypeBlockController));

    // Every flag there is. A bit no flag has would make a block that is listed but blocks nothing.
    private static readonly DisableFlags KnownFlags =
        Enum.GetValues<DisableFlags>().Aggregate(DisableFlags.None, (all, flag) => all | flag);

    public class GameTypeBlockModel
    {
        public string source { get; set; }
        public string reason { get; set; }
        public int flags { get; set; }
    }

    public class GameTypeBlocksResponse
    {
        public List<GameTypeBlockModel> blocks { get; set; }
    }

    public class GameTypeBlockRequest
    {
        public long accountId { get; set; }
        public string source { get; set; }
        public string reason { get; set; }
        public int flags { get; set; }
    }

    public class LiftGameTypeBlockRequest
    {
        public long accountId { get; set; }
        public string source { get; set; }
    }

    // The manager and the DAO come from the API server's container, which hands out the lobby's services
    public static IResult GetBlocks(
        long accountId,
        ClaimsPrincipal user,
        GameTypeAvailabilityManager availability,
        AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out _, out _))
        {
            return error;
        }
        if (accounts.GetAccount(accountId) is null)
        {
            return NoSuchPlayer();
        }

        return Results.Ok(new GameTypeBlocksResponse
        {
            blocks = availability.GetBlocks(accountId)
                .Select(b => new GameTypeBlockModel { source = b.Source, reason = b.Reason, flags = (int)b.Flags })
                .ToList()
        });
    }

    public static IResult AddBlock(
        [FromBody] GameTypeBlockRequest data,
        ClaimsPrincipal user,
        GameTypeAvailabilityManager availability,
        AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle)
            || !Validate(data, accounts, out error, out PersistedAccountData account))
        {
            return error;
        }

        if (!availability.TryAddBlock(data.accountId, data.source, data.reason, (DisableFlags)data.flags))
        {
            return Results.Conflict(new ApiServer.ErrorResponseModel
            {
                message = $"{account.Handle} already has a block from {data.source}. Use Edit to change it."
            });
        }
        log.Info($"API GAME TYPE BLOCK {account.Handle} ({data.accountId}) by {adminHandle} ({adminAccountId}): "
                 + $"source={data.source} flags={(DisableFlags)data.flags} reason={data.reason}");
        return Results.Ok();
    }

    public static IResult EditBlock(
        [FromBody] GameTypeBlockRequest data,
        ClaimsPrincipal user,
        GameTypeAvailabilityManager availability,
        AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle)
            || !Validate(data, accounts, out error, out PersistedAccountData account))
        {
            return error;
        }

        if (!availability.TryReplaceBlock(data.accountId, data.source, data.reason, (DisableFlags)data.flags))
        {
            return NoSuchBlock(account, data.source);
        }
        log.Info($"API GAME TYPE BLOCK EDIT {account.Handle} ({data.accountId}) by {adminHandle} ({adminAccountId}): "
                 + $"source={data.source} flags={(DisableFlags)data.flags} reason={data.reason}");
        return Results.Ok();
    }

    public static IResult LiftBlock(
        [FromBody] LiftGameTypeBlockRequest data,
        ClaimsPrincipal user,
        GameTypeAvailabilityManager availability,
        AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }
        if (string.IsNullOrWhiteSpace(data.source))
        {
            return Results.BadRequest(new ApiServer.ErrorResponseModel { message = "No source given" });
        }
        PersistedAccountData account = accounts.GetAccount(data.accountId);
        if (account is null)
        {
            return NoSuchPlayer();
        }

        if (!availability.Unblock(data.accountId, data.source))
        {
            return NoSuchBlock(account, data.source);
        }
        log.Info($"API GAME TYPE UNBLOCK {account.Handle} ({data.accountId}) by {adminHandle} ({adminAccountId}): "
                 + $"source={data.source}");
        return Results.Ok();
    }

    private static bool Validate(
        GameTypeBlockRequest data,
        AccountDao accounts,
        out IResult error,
        out PersistedAccountData account)
    {
        account = null;
        if (string.IsNullOrWhiteSpace(data.source) || string.IsNullOrWhiteSpace(data.reason))
        {
            error = Results.BadRequest(new ApiServer.ErrorResponseModel { message = "Both a source and a reason are needed" });
            return false;
        }
        if (data.flags <= 0 || (data.flags & ~(int)KnownFlags) != 0)
        {
            error = Results.BadRequest(new ApiServer.ErrorResponseModel { message = $"Invalid flags {data.flags}" });
            return false;
        }
        account = accounts.GetAccount(data.accountId);
        if (account is null)
        {
            error = NoSuchPlayer();
            return false;
        }

        error = null;
        return true;
    }

    private static IResult NoSuchPlayer()
    {
        return Results.NotFound(new ApiServer.ErrorResponseModel { message = "Player not found" });
    }

    // The admin's list may be stale: someone else, or the event that set it, may have lifted the block
    private static IResult NoSuchBlock(PersistedAccountData account, string source)
    {
        return Results.NotFound(new ApiServer.ErrorResponseModel
        {
            message = $"{account.Handle} has no block from {source}. It may have been lifted already."
        });
    }
}
