#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using EvoS.Framework.DataAccess.Daos;
using log4net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace CentralServer.ApiServer;

/// <summary>
/// The admin API's service tokens (<see cref="ServiceTokenManager"/>): list them, create one, set or clear one's
/// webhook, revoke one. A token's JWT is answered once, when it is created, and its webhook secret once each time its
/// webhook URL is set. The manager's refusals are answered 400 for a wrong request, 404 for no such token and 409 for
/// one revoked already, with the manager's message and the kind of refusal (<see cref="ServiceTokenError"/>). Logs
/// never carry a webhook URL: its path or query may hold a secret of the receiver's.
/// </summary>
public static class ServiceTokenController
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ServiceTokenController));

    public class CreateServiceTokenRequest
    {
        public string? name { get; set; }
        public string? description { get; set; }
        // ServiceScope names
        public List<string>? scopes { get; set; }
        public bool renewable { get; set; }
        // Null for the longest allowed
        public int? lifetimeDays { get; set; }
        // Where the token's webhooks go; null or empty for none
        public string? webhookUrl { get; set; }
    }

    public class SetWebhookRequest
    {
        // Null or empty clears the webhook
        public string? webhookUrl { get; set; }
    }

    public class ServiceTokenModel
    {
        public string id { get; set; } = "";
        public string name { get; set; } = "";
        public string? description { get; set; }
        public List<string> scopes { get; set; } = [];
        public bool renewable { get; set; }
        public int lifetimeDays { get; set; }
        public string? webhookUrl { get; set; }
        public DateTime createdAt { get; set; }
        public long createdByAccountId { get; set; }
        public string? createdByHandle { get; set; }
        public DateTime? renewedAt { get; set; }
        public DateTime expiresAt { get; set; }
        public DateTime? revokedAt { get; set; }
        public long? revokedByAccountId { get; set; }
        public string? revokedByHandle { get; set; }
        public string status { get; set; } = "";
    }

    public class ServiceTokensResponse
    {
        public List<ServiceTokenModel> tokens { get; set; } = [];
        // What a new token may have: every scope there is, and the longest lifetime
        public List<string> scopes { get; set; } = [];
        public int maxLifetimeDays { get; set; }
    }

    public class CreatedServiceTokenResponse
    {
        public ServiceTokenModel token { get; set; } = new();
        // Shown this once: the lobby keeps only the token's secret
        public string jwt { get; set; } = "";
        // Shown this once too; null without a webhook
        public string? webhookSecret { get; set; }
    }

    public class WebhookSetResponse
    {
        public ServiceTokenModel token { get; set; } = new();
        // The receiver's new secret, shown this once; null when the webhook was cleared
        public string? webhookSecret { get; set; }
    }

    // ApiServer.ErrorResponseModel, with the kind of refusal
    public class ServiceTokenErrorModel
    {
        public string? message { get; set; }
        public string error { get; set; } = "";
    }

    // The manager and the DAO come from the API server's container, which hands out the lobby's services
    public static IResult GetTokens(ClaimsPrincipal user, ServiceTokenManager tokens, AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out _, out _))
        {
            return error;
        }
        return Results.Ok(new ServiceTokensResponse
        {
            tokens = tokens.GetTokens().Select(token => ToModel(token, accounts)).ToList(),
            scopes = Enum.GetNames<ServiceScope>().ToList(),
            maxLifetimeDays = ServiceTokenManager.MaxLifetimeDays,
        });
    }

    public static IResult CreateToken(
        [FromBody] CreateServiceTokenRequest data,
        ClaimsPrincipal user,
        ServiceTokenManager tokens,
        AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }
        if (!TryParseScopes(data.scopes, out List<ServiceScope> scopes, out string? parseError))
        {
            return Refused(ServiceTokenError.InvalidRequest, parseError);
        }

        ServiceTokenResult result = tokens.Create(
            data.name, data.description, scopes, data.renewable, data.lifetimeDays, data.webhookUrl, adminAccountId);
        log.Info($"API SERVICE TOKEN CREATE by {adminHandle} ({adminAccountId}): {data.name}: "
                 + (result.Succeeded ? $"created {result.Token!.Id}" : $"{result.Error}: {result.Message}"));
        return result.Succeeded
            ? Results.Ok(new CreatedServiceTokenResponse
            {
                token = ToModel(result.Token!, accounts),
                jwt = result.Jwt!,
                webhookSecret = result.WebhookSecret,
            })
            : Refused(result.Error, result.Message);
    }

    public static IResult SetWebhook(
        string id,
        [FromBody] SetWebhookRequest data,
        ClaimsPrincipal user,
        ServiceTokenManager tokens,
        AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }

        ServiceTokenResult result = tokens.SetWebhook(id, data.webhookUrl, adminAccountId);
        log.Info($"API SERVICE TOKEN WEBHOOK by {adminHandle} ({adminAccountId}): {id}: "
                 + (!result.Succeeded ? $"{result.Error}: {result.Message}"
                     : result.WebhookSecret is null ? "cleared"
                     : "set"));
        return result.Succeeded
            ? Results.Ok(new WebhookSetResponse
            {
                token = ToModel(result.Token!, accounts),
                webhookSecret = result.WebhookSecret,
            })
            : Refused(result.Error, result.Message);
    }

    public static IResult RevokeToken(string id, ClaimsPrincipal user, ServiceTokenManager tokens, AccountDao accounts)
    {
        if (!AdminController.ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
        {
            return error;
        }

        ServiceTokenResult result = tokens.Revoke(id, adminAccountId);
        log.Info($"API SERVICE TOKEN REVOKE by {adminHandle} ({adminAccountId}): {id}"
                 + (result.Succeeded ? "" : $": {result.Error}: {result.Message}"));
        return result.Succeeded
            ? Results.Ok(ToModel(result.Token!, accounts))
            : Refused(result.Error, result.Message);
    }

    private static IResult Refused(ServiceTokenError kind, string? message)
    {
        ServiceTokenErrorModel body = new() { message = message, error = kind.ToString() };
        return kind switch
        {
            ServiceTokenError.InvalidRequest => Results.BadRequest(body),
            ServiceTokenError.NotFound => Results.NotFound(body),
            ServiceTokenError.AlreadyRevoked => Results.Conflict(body),
            // Not an ArgumentException, which the API server answers 400
            _ => throw new InvalidOperationException($"No answer for {kind}"),
        };
    }

    // Scopes by their names only: not a number or another case
    private static bool TryParseScopes(List<string>? names, out List<ServiceScope> scopes, out string? error)
    {
        scopes = [];
        foreach (string name in names ?? [])
        {
            if (!Enum.TryParse(name, out ServiceScope scope) || Enum.GetName(scope) != name)
            {
                error = $"Unknown scope {name}";
                return false;
            }
            scopes.Add(scope);
        }
        error = null;
        return true;
    }

    private static ServiceTokenModel ToModel(ServiceTokenInfo token, AccountDao accounts)
    {
        return new ServiceTokenModel
        {
            id = token.Id,
            name = token.Name,
            description = token.Description,
            scopes = token.Scopes.Select(scope => scope.ToString()).ToList(),
            renewable = token.Renewable,
            lifetimeDays = token.LifetimeDays,
            webhookUrl = token.WebhookUrl,
            createdAt = token.CreatedAt,
            createdByAccountId = token.CreatedByAccountId,
            createdByHandle = accounts.GetAccount(token.CreatedByAccountId)?.Handle,
            renewedAt = token.RenewedAt,
            expiresAt = token.ExpiresAt,
            revokedAt = token.RevokedAt,
            revokedByAccountId = token.RevokedByAccountId,
            revokedByHandle = token.RevokedByAccountId is { } revokedBy ? accounts.GetAccount(revokedBy)?.Handle : null,
            status = token.Status.ToString(),
        };
    }
}
