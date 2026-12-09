#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json.Serialization;
using CentralServer.LobbyServer.Chat;
using EvoS.Framework.DataAccess.Daos;
using log4net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace CentralServer.ApiServer;

/// <summary>
/// The admin API's confirmation prompts (<see cref="ConfirmationPromptManager"/>): list them, get one, put one to a
/// player, cancel one, and tell the settings of a new one. Each but the last answers with the prompt, which shows its
/// state: pending until the player answers it, it is cancelled or it expires. A finished prompt is listed for a day,
/// then gone. The manager's refusals are answered 400 for a wrong request or an unknown player, 404 for no such prompt
/// and 409 for one finished already, with the manager's message and the kind of refusal
/// (<see cref="ConfirmationPromptError"/>). A prompt a service created on the service API
/// (<see cref="ServiceApiPromptController"/>) shows its token (<c>owner</c>); admins see and cancel every prompt.
/// </summary>
public static class ConfirmationPromptController
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ConfirmationPromptController));

    public class CreatePromptRequest
    {
        public long accountId { get; set; }
        public string? text { get; set; }
        public int? lifetimeMinutes { get; set; }
    }

    public class PromptServiceTokenModel
    {
        public string id { get; set; } = "";
        public string name { get; set; } = "";
    }

    public class PromptModel
    {
        public string id { get; set; } = "";
        public long accountId { get; set; }
        public string? handle { get; set; }
        public string text { get; set; } = "";
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public ConfirmationPromptState state { get; set; }
        public DateTime createdAt { get; set; }
        // The admin who created it; null for a service's
        public long? createdByAccountId { get; set; }
        public string? createdByHandle { get; set; }
        // The service token it was created with; null for an admin's
        public PromptServiceTokenModel? owner { get; set; }
        public DateTime expiresAt { get; set; }
        public DateTime? finishedAt { get; set; }
    }

    public class PromptsResponse
    {
        // The pending prompts and the ones finished in the last day, newest first
        public List<PromptModel> prompts { get; set; } = [];
    }

    // What a new prompt may have, and has unless the request says otherwise
    public class PromptSettingsResponse
    {
        public int maxTextLength { get; set; }
        public int defaultLifetimeMinutes { get; set; }
        public int minLifetimeMinutes { get; set; }
        public int maxLifetimeMinutes { get; set; }
    }

    // ApiServer.ErrorResponseModel, with the kind of refusal
    public class PromptErrorModel
    {
        public string? message { get; set; }
        public string error { get; set; } = "";
    }

    // The manager and the DAO come from the API server's container, which hands out the lobby's services
    public static IResult GetPrompts(ClaimsPrincipal user, ConfirmationPromptManager prompts, AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out _, out _))
        {
            return error;
        }
        return Results.Ok(new PromptsResponse
        {
            prompts = prompts.GetPrompts().Select(prompt => ToModel(prompt, accounts)).ToList(),
        });
    }

    public static IResult GetSettings(ClaimsPrincipal user)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out _, out _))
        {
            return error;
        }
        return Results.Ok(new PromptSettingsResponse
        {
            maxTextLength = ConfirmationPromptManager.MaxTextLength,
            defaultLifetimeMinutes = (int)ConfirmationPromptManager.DefaultLifetime.TotalMinutes,
            minLifetimeMinutes = (int)ConfirmationPromptManager.MinLifetime.TotalMinutes,
            maxLifetimeMinutes = (int)ConfirmationPromptManager.MaxLifetime.TotalMinutes,
        });
    }

    public static IResult GetPrompt(
        string id,
        ClaimsPrincipal user,
        ConfirmationPromptManager prompts,
        AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out _, out _))
        {
            return error;
        }
        ConfirmationPromptDao.ConfirmationPrompt? prompt = prompts.GetPrompt(id);
        return prompt is null
            ? Refused(ConfirmationPromptError.NotFound, $"No prompt {id}")
            : Results.Ok(ToModel(prompt, accounts));
    }

    public static IResult CreatePrompt(
        [FromBody] CreatePromptRequest data,
        ClaimsPrincipal user,
        ConfirmationPromptManager prompts,
        AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }

        TimeSpan? lifetime = data.lifetimeMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null;
        ConfirmationPromptResult result = prompts.Create(data.accountId, data.text, lifetime, adminAccountId);
        log.Info($"API PROMPT CREATE by {adminHandle} ({adminAccountId}): for {data.accountId}: "
                 + (result.Succeeded ? $"created {result.Prompt!.Id}" : $"{result.Error}: {result.Message}"));
        return Answer(result, accounts);
    }

    public static IResult CancelPrompt(
        string id,
        ClaimsPrincipal user,
        ConfirmationPromptManager prompts,
        AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }

        ConfirmationPromptResult result = prompts.Cancel(id);
        log.Info($"API PROMPT CANCEL by {adminHandle} ({adminAccountId}): {id}"
                 + (result.Succeeded ? "" : $": {result.Error}: {result.Message}"));
        return Answer(result, accounts);
    }

    private static IResult Answer(ConfirmationPromptResult result, AccountDao accounts)
    {
        return result.Succeeded
            ? Results.Ok(ToModel(result.Prompt!, accounts))
            : Refused(result.Error, result.Message);
    }

    private static IResult Refused(ConfirmationPromptError kind, string? message)
    {
        return Refused(kind, new PromptErrorModel { message = message, error = kind.ToString() });
    }

    // With the body of the API answering: the admin API's or the service API's
    internal static IResult Refused<TBody>(ConfirmationPromptError kind, TBody body)
    {
        return kind switch
        {
            ConfirmationPromptError.InvalidRequest or ConfirmationPromptError.UnknownPlayer => Results.BadRequest(body),
            ConfirmationPromptError.NotFound => Results.NotFound(body),
            ConfirmationPromptError.NotPending => Results.Conflict(body),
            // Not an ArgumentException, which the API server answers 400
            _ => throw new InvalidOperationException($"No answer for {kind}"),
        };
    }

    internal static PromptModel ToModel(ConfirmationPromptDao.ConfirmationPrompt prompt, AccountDao accounts)
    {
        return new PromptModel
        {
            id = prompt.Id,
            accountId = prompt.AccountId,
            handle = accounts.GetAccount(prompt.AccountId)?.Handle,
            text = prompt.Text,
            state = prompt.State,
            createdAt = prompt.CreatedAt,
            createdByAccountId = prompt.CreatedByAccountId,
            createdByHandle = prompt.CreatedByAccountId is { } createdBy ? accounts.GetAccount(createdBy)?.Handle : null,
            owner = prompt.Owner is { } token ? new PromptServiceTokenModel { id = token.Id, name = token.Name } : null,
            expiresAt = prompt.ExpiresAt,
            finishedAt = prompt.FinishedAt,
        };
    }
}
