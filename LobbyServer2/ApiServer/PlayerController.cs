using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Chat;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.DirectoryServer.Account;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using log4net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Tokens;

namespace CentralServer.ApiServer;

/// <summary>The admin API's handlers that look a player up or act on one.</summary>
public static class PlayerController
{
    private static readonly ILog log = LogManager.GetLogger(typeof(PlayerController));

    public struct PlayerDetails
    {
        public StatusController.Player player { get; set; }
        public DateTime? bannedUntil { get; set; }
        public DateTime? mutedUntil { get; set; }
        public bool isVip { get; set; }
        public DateTime? queueBlockedUntil { get; set; }
        public int queueDodgeCount { get; set; }

        public static PlayerDetails Of(PersistedAccountData acc, ISessionRegistry sessions, TimeProvider time)
        {
            QueuePenalties queuePenalties =
                acc.AdminComponent.ActiveQueuePenalties?.GetValueOrDefault(GameType.PvP);
            return new PlayerDetails
            {
                player = StatusController.Player.Of(acc, sessions),
                bannedUntil = acc.AdminComponent.Locked ? acc.AdminComponent.LockedUntil : null,
                mutedUntil = acc.AdminComponent.Muted ? acc.AdminComponent.MutedUntil : null,
                isVip = acc.AccountComponent.IsVip(),
                queueBlockedUntil = queuePenalties?.QueueDodgeBlockTimeout > time.GetUtcNow().UtcDateTime
                    ? queuePenalties.QueueDodgeBlockTimeout
                    : null,
                queueDodgeCount = queuePenalties?.QueueDodgeCount ?? 0,
            };
        }
    }

    public static IResult GetUser(
        long accountId, AccountDao accounts, ISessionRegistry sessions, TimeProvider time)
    {
        PersistedAccountData account = accounts.GetAccount(accountId);
        if (account == null)
        {
            return Results.NotFound();
        }

        return Results.Json(PlayerDetails.Of(account, sessions, time));
    }

    public class BatchUserRequest
    {
        public List<long> accountIds { get; set; }
    }

    public static IResult GetUsers(
        [FromBody] BatchUserRequest request, AccountDao accounts, ISessionRegistry sessions)
    {
        if (request?.accountIds == null || request.accountIds.Count == 0)
        {
            return Results.BadRequest();
        }

        var response = new SearchResults
        {
            players = request
                .accountIds
                .Select(accounts.GetAccount)
                .Where(x => x != null)
                .Select(acc => StatusController.Player.Of(acc, sessions))
                .ToList()
        };

        return response.players.Count > 0
            ? Results.Json(response)
            : Results.NotFound();
    }

    public struct SearchResults
    {
        public List<StatusController.Player> players { get; set; }

        public static SearchResults Of(PersistedAccountData acc, ISessionRegistry sessions)
        {
            return new SearchResults
            {
                players = new List<StatusController.Player> { StatusController.Player.Of(acc, sessions) },
            };
        }

        public static SearchResults Of(List<PersistedAccountData> accounts, ISessionRegistry sessions)
        {
            return new SearchResults
            {
                players = accounts.Select(acc => StatusController.Player.Of(acc, sessions)).ToList(),
            };
        }
    }

    public static IResult FindUser(
        string query, LoginDao logins, AccountDao accounts, ISessionRegistry sessions)
    {
        query = query.ToLower();
        int delimiter = query.IndexOf('#');
        if (delimiter >= 0)
        {
            query = query.Substring(0, delimiter);
        }

        LoginDao.LoginEntry loginEntry = logins.Find(query.ToLower());
        if (loginEntry != null)
        {
            PersistedAccountData acc = accounts.GetAccount(loginEntry.AccountId);
            if (acc != null)
            {
                return Results.Json(SearchResults.Of(acc, sessions));
            }
        }

        List<LoginDao.LoginEntry> loginEntries = logins.FindRegex(query);
        List<PersistedAccountData> found = loginEntries
            .Select(x => accounts.GetAccount(x.AccountId))
            .Where(x => x != null)
            .ToList();
        if (!found.IsNullOrEmpty())
        {
            return Results.Json(SearchResults.Of(found, sessions));
        }

        return Results.NotFound();
    }

    public class PenaltyInfo
    {
        public long accountId { get; set; }
        public int durationMinutes { get; set; }
        public string description { get; set; }
    }

    public static IResult MuteUser(
        [FromBody] PenaltyInfo data, ClaimsPrincipal user, AdminManager admin, AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle)
            || !Validate(data, accounts, out error, out PersistedAccountData account))
        {
            return error;
        }

        string logString = data.durationMinutes > 0
            ? $"MUTE {account.Handle} for {TimeSpan.FromMinutes(data.durationMinutes)}"
            : $"UNMUTE {account.Handle}";
        log.Info($"API {logString} by {adminHandle} ({adminAccountId}): {data.description}");
        bool success = admin.Mute(data.accountId, TimeSpan.FromMinutes(data.durationMinutes), adminHandle, data.description);
        return success ? Results.Ok() : Results.Problem();
    }

    public static IResult BanUser(
        [FromBody] PenaltyInfo data, ClaimsPrincipal user, AdminManager admin, AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle)
            || !Validate(data, accounts, out error, out PersistedAccountData account))
        {
            return error;
        }

        string logString = data.durationMinutes > 0
            ? $"BAN {account.Handle} for {TimeSpan.FromMinutes(data.durationMinutes)}"
            : $"UNBAN {account.Handle}";
        log.Info($"API {logString} by {adminHandle} ({adminAccountId}): {data.description}");
        bool success = admin.Ban(data.accountId, TimeSpan.FromMinutes(data.durationMinutes), adminHandle, data.description);
        return success ? Results.Ok() : Results.Problem();
    }

    public static IResult ClearQueuePenalty(
        [FromBody] AccountIdModel data, ClaimsPrincipal user, AdminManager admin, AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }
        PersistedAccountData account = accounts.GetAccount(data.accountId);
        if (account == null)
        {
            return Results.NotFound();
        }
        log.Info($"API CLEAR QUEUE PENALTY {account.Handle} by {adminHandle} ({adminAccountId})");
        bool success = admin.ClearQueuePenalties(adminAccountId, data.accountId);
        return success ? Results.Ok() : Results.Problem();
    }

    public class VipInfo
    {
        public long accountId { get; set; }
        public bool isVip { get; set; }
    }

    public static IResult SetVip([FromBody] VipInfo data, ClaimsPrincipal user, AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }
        PersistedAccountData account = accounts.GetAccount(data.accountId);
        if (account == null)
        {
            return Results.NotFound();
        }
        string logString = data.isVip ? $"GRANT VIP {account.Handle}" : $"REVOKE VIP {account.Handle}";
        log.Info($"API {logString} by {adminHandle} ({adminAccountId})");
        accounts.Update(
            data.accountId, AccountParts.Account, acc => acc.AccountComponent.SetIsVip(data.isVip));
        return Results.Ok();
    }

    public class WhisperModel
    {
        public long accountId { get; set; }
        public string sender { get; set; }
        public string message { get; set; }
        public bool popup { get; set; } = false;
    }

    public static IResult SendWhisper(
        [FromBody] WhisperModel data, ClaimsPrincipal user, ChatManager chat, AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }

        if (string.IsNullOrEmpty(data.message))
        {
            return Results.BadRequest();
        }

        PersistedAccountData recipient = accounts.GetAccount(data.accountId);
        if (recipient == null)
        {
            return Results.NotFound();
        }

        log.Info($"API WHISPER by {adminHandle} ({adminAccountId}) to {recipient.Handle} ({data.accountId}) " +
                 $"(popup={data.popup}): {data.sender}: {data.message}");
        if (data.popup)
        {
            chat.BroadcastToPlayer(data.accountId, data.message);
        }
        else
        {
            chat.SendSystemWhisper(data.sender, data.accountId, data.message);
        }
        return Results.Ok();
    }

    public static IResult SendAdminMessage([FromBody] PenaltyInfo data, ClaimsPrincipal user, AdminManager admin)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }
        log.Info($"API ADMIN MESSAGE by {adminHandle} ({adminAccountId}) " +
            $"to {LobbyServerUtils.GetHandle(data.accountId)} ({data.accountId}): {data.description}");
        bool success = admin.SendAdminMessage(data.accountId, adminAccountId, data.description);
        return success ? Results.Ok() : Results.Problem();
    }

    public class AdminMessagesResponseModel
    {
        public List<AdminMessageEntryModel> entries { get; set; }
    }

    public class AdminMessageEntryModel
    {
        public long From { get; set; }
        public string FromHandle { get; set; }
        public string Text { get; set; }
        public DateTime SentAt { get; set; }
        public DateTime ViewedAt { get; set; }

        public static AdminMessageEntryModel Of(AdminMessageDao.AdminMessage e)
        {
            return new AdminMessageEntryModel
            {
                From = e.adminAccountId,
                FromHandle = LobbyServerUtils.GetHandle(e.adminAccountId),
                Text = e.message,
                SentAt = e.createdAt,
                ViewedAt = e.viewedAt,
            };
        }
    }

    public static IResult GetAdminMessages(
        long accountId, ClaimsPrincipal user, AdminMessageManager adminMessages, AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }
        PersistedAccountData account = accounts.GetAccount(accountId);
        if (account == null)
        {
            log.Error($"Cannot view admin messages: account {accountId} not found");
            return Results.NotFound();
        }
        return Results.Json(new AdminMessagesResponseModel
            {
                entries = adminMessages.GetAdminMessages(accountId)
                    .Select(AdminMessageEntryModel.Of)
                    .ToList()
            });
    }

    public class AccountIdModel
    {
        public long accountId { get; set; }
    }

    public static IResult GenerateTempPassword([FromBody] AccountIdModel data, ClaimsPrincipal user)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }
        log.Info($"API ADMIN GEN TEMP PW by {adminHandle} ({adminAccountId}) " +
            $"to {LobbyServerUtils.GetHandle(data.accountId)} ({data.accountId})");
        string tempPassword = LoginManager.GenerateTempPassword(data.accountId);
        return tempPassword.IsNullOrEmpty()
            ? Results.Problem()
            : Results.Ok(new RegistrationController.RegistrationCodeResponseModel { code = tempPassword });
    }

    private static bool Validate(
        PenaltyInfo data,
        AccountDao accounts,
        out IResult error,
        out PersistedAccountData account)
    {
        error = null;
        account = null;
        if (data.durationMinutes < 0)
        {
            error = Results.BadRequest();
            return false;
        }
        account = accounts.GetAccount(data.accountId);
        if (account == null)
        {
            error = Results.NotFound();
            return false;
        }

        return true;
    }
}
