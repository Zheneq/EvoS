#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Security.Cryptography;
using EvoS.DirectoryServer;
using EvoS.Framework;
using EvoS.Framework.DataAccess.Daos;
using log4net;
using Microsoft.IdentityModel.Tokens;

namespace CentralServer.ApiServer;

/// <summary>A service token as the APIs show it: all but its secrets.</summary>
public record ServiceTokenInfo(
    string Id,
    string Name,
    string? Description,
    IReadOnlyList<ServiceScope> Scopes,
    bool Renewable,
    int LifetimeDays,
    string? WebhookUrl,
    DateTime CreatedAt,
    long CreatedByAccountId,
    DateTime? RenewedAt,
    DateTime ExpiresAt,
    DateTime? RevokedAt,
    long? RevokedByAccountId,
    ServiceTokenStatus Status);

/// <summary>Why an operation on a service token did nothing.</summary>
public enum ServiceTokenError
{
    None,
    InvalidRequest, // no name, no scope or an unknown one, a lifetime out of range, a webhook URL that is not allowed,
                    // or a new token or webhook while the service API is off
    NotFound,       // no such token
    AlreadyRevoked, // the token is revoked already
    InvalidToken,   // the JWT is not one of an active token: not a JWT, an unknown token, an expired or revoked one, or
                    // signed with a secret the token no longer has
    NotRenewable,   // the token was not created renewable
    Superseded,     // the token was renewed or revoked by another request while this one renewed it
}

/// <summary>What an operation on a service token did: the token after it, with its JWT if it issued one and its
/// webhook secret if it set a webhook, or why it did nothing.</summary>
public sealed record ServiceTokenResult(
    ServiceTokenInfo? Token,
    string? Jwt,
    string? WebhookSecret,
    ServiceTokenError Error,
    string? Message)
{
    public bool Succeeded => Error == ServiceTokenError.None;

    internal static ServiceTokenResult Of(ServiceTokenInfo token, string? jwt = null, string? webhookSecret = null) =>
        new(token, jwt, webhookSecret, ServiceTokenError.None, null);

    internal static ServiceTokenResult Fail(ServiceTokenError error, string message) =>
        new(null, null, null, error, message);
}

/// <summary>Where an active token's webhooks go, and the key they are signed with.</summary>
public sealed record ServiceTokenWebhook(Uri Url, byte[] Key);

/// <summary>
/// Service tokens, which external software, such as a tournament's, uses on the service API. An admin creates a
/// token with the scopes it needs and a lifetime of up to <see cref="MaxLifetimeDays"/>, and gets its JWT, which is
/// shown once: the lobby keeps only the token's secret. The JWT is signed with <c>ServiceApiKey</c> and that secret, and
/// the token is looked up on every request, so revoking it refuses it at once. A token created renewable may renew
/// itself: that replaces its secret, which invalidates every JWT issued before, and makes it last its lifetime from
/// then on.
/// <para>
/// An admin may give a token a webhook URL, at its creation or later (<see cref="ServiceWebhooks"/> has the rules), to
/// which the lobby sends that token's webhooks. They are signed with a key derived from <c>ServiceApiKey</c> and a salt
/// the token keeps, new with each URL, and shown once as the webhook secret. A renewal keeps it.
/// </para>
/// </summary>
/// <param name="serviceApiKey">The key JWTs are signed with, with each token's secret, and webhook keys are derived
/// from: <c>ServiceApiKey</c>, unless a test gives its own. Empty when the service API is off, and then no token can be
/// created or have a webhook.</param>
public sealed class ServiceTokenManager(ServiceTokenDao tokens, TimeProvider time, string? serviceApiKey = null)
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ServiceTokenManager));

    private readonly string _serviceApiKey = serviceApiKey ?? EvosConfiguration.GetServiceApiKey();

    /// <summary>The longest a token may last, and how long one lasts unless its creator says otherwise.</summary>
    public static int MaxLifetimeDays => EvosConfiguration.GetServiceTokenLifetimeDays();

    private DateTime UtcNow => time.GetUtcNow().UtcDateTime;

    /// <summary>Every token, the expired and revoked ones included, newest first.</summary>
    public IReadOnlyList<ServiceTokenInfo> GetTokens()
    {
        DateTime now = UtcNow;
        return tokens.FindAll().Select(token => Info(token, now)).ToList();
    }

    /// <param name="lifetimeDays">Null for <see cref="MaxLifetimeDays"/></param>
    /// <param name="webhookUrl">Null or empty for no webhook</param>
    public ServiceTokenResult Create(
        string? name,
        string? description,
        IReadOnlyCollection<ServiceScope>? scopes,
        bool renewable,
        int? lifetimeDays,
        string? webhookUrl,
        long adminAccountId)
    {
        if (_serviceApiKey.Length == 0)
        {
            return Invalid("A service token needs the service API, which is off: ServiceApiKey is not set");
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            return Invalid("A name is required");
        }
        if (scopes is null || scopes.Count == 0)
        {
            return Invalid("At least one scope is required");
        }
        ServiceScope[] unknown = scopes.Where(scope => !Enum.IsDefined(scope)).ToArray();
        if (unknown.Length > 0)
        {
            return Invalid($"Unknown scopes: {string.Join(", ", unknown)}");
        }
        int days = lifetimeDays ?? MaxLifetimeDays;
        if (days < 1 || days > MaxLifetimeDays)
        {
            return Invalid($"The lifetime must be from 1 to {MaxLifetimeDays} days");
        }
        Uri? webhook = null;
        if (!string.IsNullOrWhiteSpace(webhookUrl) && !TryParseWebhook(webhookUrl, out webhook, out string? error))
        {
            return Invalid(error);
        }

        DateTime now = UtcNow;
        ServiceTokenDao.ServiceToken token = new ServiceTokenDao.ServiceToken
        {
            Id = Guid.NewGuid().ToString(),
            Name = name.Trim(),
            Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
            Secret = NewSecret(),
            Scopes = scopes.Distinct().Order().ToList(),
            Renewable = renewable,
            LifetimeDays = days,
            CreatedAt = now,
            CreatedByAccountId = adminAccountId,
            ExpiresAt = now.AddDays(days),
            WebhookUrl = webhook?.AbsoluteUri,
            WebhookSalt = webhook is null ? null : NewWebhookSalt(),
        };
        tokens.Insert(token);
        log.Info($"Created service token {token.Id} '{token.Name}': {string.Join(", ", token.Scopes)}, "
                 + $"{(renewable ? "renewable" : "not renewable")}, expires {token.ExpiresAt:O}"
                 + (webhook is null ? "" : $", webhook to {ServiceWebhooks.LogTarget(webhook)}"));
        return ServiceTokenResult.Of(
            Info(token, now), EvosAuth.GenerateServiceToken(token, _serviceApiKey, now), WebhookSecret(token));
    }

    /// <summary>
    /// Sets where the token's webhooks go, with a new webhook secret, which this answers once: the receiver needs it
    /// to verify them from then on, the ones still being retried included. Null or empty clears the webhook. A revoked
    /// token's webhook cannot change.
    /// </summary>
    public ServiceTokenResult SetWebhook(string id, string? webhookUrl, long adminAccountId)
    {
        Uri? webhook = null;
        if (!string.IsNullOrWhiteSpace(webhookUrl) && !TryParseWebhook(webhookUrl, out webhook, out string? error))
        {
            return Invalid(error);
        }

        ServiceTokenDao.ServiceToken? token = tokens.Find(id);
        if (token is null)
        {
            return ServiceTokenResult.Fail(ServiceTokenError.NotFound, $"No service token {id}");
        }
        string? salt = webhook is null ? null : NewWebhookSalt();
        // Revoked before, or meanwhile
        if (token.RevokedAt is not null || !tokens.SetWebhook(id, webhook?.AbsoluteUri, salt))
        {
            return ServiceTokenResult.Fail(ServiceTokenError.AlreadyRevoked, $"{token.Name} is revoked");
        }

        token.WebhookUrl = webhook?.AbsoluteUri;
        token.WebhookSalt = salt;
        log.Info(webhook is null
            ? $"Cleared the webhook of service token {token.Id} '{token.Name}' (admin {adminAccountId})"
            : $"Set the webhook of service token {token.Id} '{token.Name}' to {ServiceWebhooks.LogTarget(webhook)} "
              + $"(admin {adminAccountId})");
        return ServiceTokenResult.Of(Info(token, UtcNow), webhookSecret: WebhookSecret(token));
    }

    /// <summary>
    /// Where the token's webhooks go and the key to sign them with, if the token is active and has a webhook; null
    /// otherwise, and while the service API is off.
    /// </summary>
    public ServiceTokenWebhook? FindWebhook(string tokenId)
    {
        if (_serviceApiKey.Length == 0)
        {
            return null;
        }
        ServiceTokenDao.ServiceToken? token = tokens.Find(tokenId);
        if (token?.WebhookUrl is null
            || token.WebhookSalt is null
            || token.GetStatus(UtcNow) != ServiceTokenStatus.Active)
        {
            return null;
        }
        // Checked again: the database is outside the lobby
        if (!ServiceWebhooks.ValidateUrl(token.WebhookUrl, out Uri? url, out _))
        {
            log.Warn($"Service token {token.Id} '{token.Name}' has a webhook URL that is not allowed: sending nothing");
            return null;
        }
        return new ServiceTokenWebhook(url, ServiceWebhooks.DeriveKey(_serviceApiKey, token.WebhookSalt));
    }

    public ServiceTokenResult Revoke(string id, long adminAccountId)
    {
        ServiceTokenDao.ServiceToken? token = tokens.Find(id);
        if (token is null)
        {
            return ServiceTokenResult.Fail(ServiceTokenError.NotFound, $"No service token {id}");
        }

        DateTime now = UtcNow;
        if (!tokens.Revoke(id, now, adminAccountId))
        {
            return ServiceTokenResult.Fail(ServiceTokenError.AlreadyRevoked, $"{token.Name} is revoked already");
        }

        token.RevokedAt = now;
        token.RevokedByAccountId = adminAccountId;
        log.Info($"Revoked service token {token.Id} '{token.Name}'");
        return ServiceTokenResult.Of(Info(token, now));
    }

    /// <summary>
    /// Renews the token <paramref name="jwt"/> is of: gives it a new secret, which invalidates every JWT issued before,
    /// this one included, and makes it last its lifetime from now. Answers the token's new JWT.
    /// </summary>
    public ServiceTokenResult Renew(string jwt)
    {
        DateTime now = UtcNow;
        ServiceTokenDao.ServiceToken? token = FindActive(jwt, now);
        if (token is null)
        {
            return ServiceTokenResult.Fail(ServiceTokenError.InvalidToken, "The token is not valid");
        }
        if (!token.Renewable)
        {
            return ServiceTokenResult.Fail(ServiceTokenError.NotRenewable, $"{token.Name} is not renewable");
        }

        string secret = NewSecret();
        // Never longer than tokens may last now, if that was lowered since the token was created
        DateTime expiresAt = now.AddDays(Math.Min(token.LifetimeDays, MaxLifetimeDays));
        if (!tokens.Renew(token.Id, token.Secret, secret, now, expiresAt))
        {
            return ServiceTokenResult.Fail(ServiceTokenError.Superseded,
                $"{token.Name} was renewed or revoked while this request renewed it");
        }

        token.Secret = secret;
        token.RenewedAt = now;
        token.ExpiresAt = expiresAt;
        log.Info($"Renewed service token {token.Id} '{token.Name}': expires {token.ExpiresAt:O}");
        return ServiceTokenResult.Of(Info(token, now), EvosAuth.GenerateServiceToken(token, _serviceApiKey, now));
    }

    /// <summary>The token <paramref name="jwt"/> is of, if the JWT is valid and the token active; null otherwise.</summary>
    public ServiceTokenInfo? Authenticate(string jwt)
    {
        DateTime now = UtcNow;
        ServiceTokenDao.ServiceToken? token = FindActive(jwt, now);
        return token is null ? null : Info(token, now);
    }

    private ServiceTokenDao.ServiceToken? FindActive(string jwt, DateTime now)
    {
        string? id = EvosAuth.ReadServiceTokenId(jwt);
        ServiceTokenDao.ServiceToken? token = id is null ? null : tokens.Find(id);
        if (token is null)
        {
            log.Debug("Refused a service token: not a JWT of one");
            return null;
        }

        ServiceTokenStatus status = token.GetStatus(now);
        if (status != ServiceTokenStatus.Active)
        {
            log.Debug($"Refused service token {token.Id} '{token.Name}': {status}");
            return null;
        }

        try
        {
            EvosAuth.ValidateServiceToken(jwt, token, _serviceApiKey, now);
        }
        catch (Exception e) when (e is SecurityTokenException or ArgumentException)
        {
            log.Debug($"Refused service token {token.Id} '{token.Name}': {e.Message}");
            return null;
        }
        return token;
    }

    private bool TryParseWebhook(
        string webhookUrl,
        [NotNullWhen(true)] out Uri? webhook,
        [NotNullWhen(false)] out string? error)
    {
        if (_serviceApiKey.Length == 0)
        {
            webhook = null;
            error = "A webhook needs the service API, which is off: ServiceApiKey is not set";
            return false;
        }
        return ServiceWebhooks.ValidateUrl(webhookUrl, out webhook, out error);
    }

    // Null without a webhook
    private string? WebhookSecret(ServiceTokenDao.ServiceToken token) =>
        token.WebhookSalt is null
            ? null
            : ServiceWebhooks.FormatSecret(ServiceWebhooks.DeriveKey(_serviceApiKey, token.WebhookSalt));

    private static ServiceTokenResult Invalid(string message) =>
        ServiceTokenResult.Fail(ServiceTokenError.InvalidRequest, message);

    private static string NewSecret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));

    private static string NewWebhookSalt() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static ServiceTokenInfo Info(ServiceTokenDao.ServiceToken token, DateTime now) => new(
        token.Id,
        token.Name,
        token.Description,
        [..token.Scopes],
        token.Renewable,
        token.LifetimeDays,
        token.WebhookUrl,
        token.CreatedAt,
        token.CreatedByAccountId,
        token.RenewedAt,
        token.ExpiresAt,
        token.RevokedAt,
        token.RevokedByAccountId,
        token.GetStatus(now));
}
