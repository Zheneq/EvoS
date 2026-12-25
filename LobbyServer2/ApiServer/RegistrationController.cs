using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Utils;
using EvoS.DirectoryServer.Account;
using EvoS.Framework;
using EvoS.Framework.DataAccess.Daos;
using log4net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace CentralServer.ApiServer;

/// <summary>The admin API's handlers of registration codes and of the username requests made on Discord.</summary>
public static class RegistrationController
{
    private static readonly ILog log = LogManager.GetLogger(typeof(RegistrationController));

    public class RegistrationCodeRequestModel
    {
        public string issueFor { get; set; }
    }

    public class RegistrationCodeResponseModel
    {
        public string code { get; set; }
    }

    public static IResult IssueRegistrationCode(
        [FromBody] RegistrationCodeRequestModel data,
        ClaimsPrincipal user,
        LoginDao logins,
        RegistrationCodeDao registrationCodes,
        TimeProvider time)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }

        if (!LoginManager.IsAllowedUsername(data.issueFor))
        {
            return Results.BadRequest(new ApiServer.ErrorResponseModel { message = "Invalid username" });
        }

        if (logins.Find(data.issueFor.ToLower()) is not null)
        {
            return Results.Conflict(new ApiServer.ErrorResponseModel { message = "Username already in use" });
        }

        log.Info($"API ISSUE by {adminHandle} ({adminAccountId}): {data.issueFor}");
        string code = Guid.NewGuid().ToString();
        DateTime now = time.GetUtcNow().UtcDateTime;
        registrationCodes.Save(new RegistrationCodeDao.RegistrationCodeEntry
            {
                Code = code,
                IssuedAt = now,
                ExpiresAt = EvosConfiguration.GetRegistrationCodeLifetime().Ticks > 0
                    ? now.Add(EvosConfiguration.GetRegistrationCodeLifetime())
                    : DateTime.MaxValue,
                IssuedBy = adminAccountId,
                IssuedTo = data.issueFor.Trim().ToLower(),
                UsedBy = 0
            });
        return Results.Ok(new RegistrationCodeResponseModel { code = code });
    }

    public class RegistrationCodesResponseModel
    {
        public List<RegistrationCodeEntryModel> entries { get; set; }
    }

    public class RegistrationCodeEntryModel
    {
        public string Code { get; set; }
        public long IssuedBy { get; set; }
        public string IssuedByHandle { get; set; }
        public long IssuedTo { get; set; }
        public string IssuedToHandle { get; set; }
        public DateTime IssuedAt { get; set; }
        public DateTime ExpiresAt { get; set; }
        public DateTime UsedAt { get; set; }
        public string DiscordUserId { get; set; }
        public string DiscordUserName { get; set; }
        public string DiscordDisplayName { get; set; }
        public string DiscordAvatarUrl { get; set; }

        public static RegistrationCodeEntryModel Of(RegistrationCodeDao.RegistrationCodeEntry e)
        {
            return new RegistrationCodeEntryModel
            {
                Code = e.Code,
                IssuedBy = e.IssuedBy,
                IssuedByHandle = LobbyServerUtils.GetHandle(e.IssuedBy),
                IssuedTo = e.UsedBy,
                IssuedToHandle = e.UsedBy == 0 ? e.IssuedTo : LobbyServerUtils.GetHandle(e.UsedBy),
                IssuedAt = e.IssuedAt,
                ExpiresAt = e.ExpiresAt,
                UsedAt = e.UsedAt,
                DiscordUserId = e.DiscordUserId == 0 ? null : e.DiscordUserId.ToString(),
                DiscordUserName = e.DiscordUserName,
                DiscordDisplayName = e.DiscordDisplayName,
                DiscordAvatarUrl = e.DiscordAvatarUrl,
            };
        }
    }

    public static IResult GetRegistrationCodes(
        ClaimsPrincipal user, RegistrationCodeDao registrationCodes, int limit = 0, int offset = 0, int before = 0)
    {
        if (offset > 0 && before >= 0)
        {
            return Results.BadRequest("You cannot specify both offset and issue time limit.");
        }

        if (!AdminController.ValidateAdmin(user, out IResult error, out _, out _))
        {
            return error;
        }

        if (limit <= 0 || limit > RegistrationCodeDao.LIMIT)
        {
            limit = RegistrationCodeDao.LIMIT;
        }

        List<RegistrationCodeEntryModel> entries = (before > 0
                ? registrationCodes.FindIssuedBefore(limit, DateTimeOffset.FromUnixTimeSeconds(before).UtcDateTime)
                : registrationCodes.FindAllIssued(limit, offset))
            .Select(RegistrationCodeEntryModel.Of)
            .ToList();
        return Results.Ok(new RegistrationCodesResponseModel { entries = entries });
    }

    public class UsernameRequestEntryModel
    {
        public string RequestedUsername { get; set; }
        public string DiscordUserId { get; set; }
        public string DiscordUserName { get; set; }
        public string DiscordDisplayName { get; set; }
        public string DiscordAvatarUrl { get; set; }
        public DateTime DiscordCreatedAt { get; set; }
        public DateTime? DiscordJoinedAt { get; set; }
        public DateTime RequestedAt { get; set; }

        public static UsernameRequestEntryModel Of(RegistrationCodeDao.RegistrationCodeEntry e)
        {
            return new UsernameRequestEntryModel
            {
                RequestedUsername = e.IssuedTo,
                DiscordUserId = e.DiscordUserId.ToString(),
                DiscordUserName = e.DiscordUserName,
                DiscordDisplayName = e.DiscordDisplayName,
                DiscordAvatarUrl = e.DiscordAvatarUrl,
                DiscordCreatedAt = e.DiscordCreatedAt,
                DiscordJoinedAt = e.DiscordJoinedAt,
                RequestedAt = e.RequestedAt,
            };
        }
    }

    public class UsernameRequestsResponseModel
    {
        public List<UsernameRequestEntryModel> entries { get; set; }
    }

    public class ConfirmUsernameRequestModel
    {
        public string DiscordUserId { get; set; }
        public string RequestedUsername { get; set; }
    }

    public class DeclineUsernameRequestModel
    {
        public string DiscordUserId { get; set; }
        public string RequestedUsername { get; set; }
        public string Reason { get; set; }
    }

    public static IResult GetUsernameRequests(ClaimsPrincipal user, RegistrationCodeDao registrationCodes)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out _, out _))
        {
            return error;
        }

        List<UsernameRequestEntryModel> entries = registrationCodes
            .FindByState(RegistrationCodeDao.RegistrationState.Requested, RegistrationCodeDao.LIMIT)
            .Select(UsernameRequestEntryModel.Of)
            .ToList();
        return Results.Ok(new UsernameRequestsResponseModel { entries = entries });
    }

    public static IResult ConfirmUsernameRequest(
        [FromBody] ConfirmUsernameRequestModel data, ClaimsPrincipal user, UsernameRequestManager usernameRequests)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }

        if (!ulong.TryParse(data.DiscordUserId, out ulong discordUserId))
        {
            return Results.BadRequest(new ApiServer.ErrorResponseModel { message = "Invalid Discord user id" });
        }

        var result = usernameRequests.Approve(
            discordUserId, data.RequestedUsername, adminAccountId, $"{adminHandle} ({adminAccountId})", out _);
        switch (result)
        {
            case UsernameRequestManager.Result.NotFound:
                return Results.NotFound(new ApiServer.ErrorResponseModel { message = "Request not found" });
            case UsernameRequestManager.Result.UsernameTaken:
                return Results.Conflict(new ApiServer.ErrorResponseModel { message = "Username already in use" });
            case UsernameRequestManager.Result.Success:
                return Results.Ok();
            default:
                log.Error($"Decline username request failed with {result}");
                return Results.InternalServerError();
        }
    }

    public static IResult DeclineUsernameRequest(
        [FromBody] DeclineUsernameRequestModel data, ClaimsPrincipal user, UsernameRequestManager usernameRequests)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }

        if (!ulong.TryParse(data.DiscordUserId, out ulong discordUserId))
        {
            return Results.BadRequest(new ApiServer.ErrorResponseModel { message = "Invalid Discord user id" });
        }

        UsernameRequestManager.Result result = usernameRequests.Decline(
            discordUserId, data.RequestedUsername, data.Reason, adminAccountId, $"{adminHandle} ({adminAccountId})", out _);
        switch (result)
        {
            case UsernameRequestManager.Result.NotFound:
                return Results.NotFound(new ApiServer.ErrorResponseModel { message = "Request not found" });
            case UsernameRequestManager.Result.Success:
                return Results.Ok();
            default:
                log.Error($"Decline username request failed with {result}");
                return Results.InternalServerError();
        }
    }
}
