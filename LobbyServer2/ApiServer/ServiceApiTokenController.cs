#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using log4net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace CentralServer.ApiServer;

/// <summary>
/// The service API's routes for the calling token itself (<see cref="ServiceTokenManager"/>): what it is, and renewing
/// it. Any valid token may call them, whatever its scopes. A token's webhook shows as its host only: a stolen JWT does
/// not reveal the receiver's path or query, which may carry a secret.
/// </summary>
public static class ServiceApiTokenController
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ServiceApiTokenController));

    public class ServiceApiTokenModel
    {
        public string id { get; set; } = "";
        public string name { get; set; } = "";
        public string? description { get; set; }
        public List<string> scopes { get; set; } = [];
        public bool renewable { get; set; }
        public int lifetimeDays { get; set; }
        public DateTime createdAt { get; set; }
        public DateTime? renewedAt { get; set; }
        public DateTime expiresAt { get; set; }
        // Where its webhooks go, as host and port; null if it has no webhook
        public string? webhookHost { get; set; }
    }

    public class RenewedTokenResponse
    {
        public ServiceApiTokenModel token { get; set; } = new();
        public string jwt { get; set; } = "";
    }

    public static void MapRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/service/token", GetToken)
            .WithTags("Token")
            .WithSummary("The calling token")
            .WithDescription(
                "Its name, scopes and expiry, whether it can renew itself, and the host its webhooks go to " +
                "(`webhookHost`, with the port unless it is the scheme's own), if an admin has set a webhook.")
            .Produces<ServiceApiTokenModel>();

        app.MapPost("/api/service/token/renew", Renew)
            .WithTags("Token")
            .WithSummary("Renew the calling token")
            .WithDescription(
                "Only a token created renewable can renew itself. It keeps its id, name and scopes, and gets a new " +
                "secret and a new JWT, which this answers once: every JWT of the token issued before, the one this " +
                "request was made with included, stops working at once. The token then lasts its lifetime from now. " +
                "A lost answer leaves the service without a working JWT, until an admin creates it a new token.\n\n" +
                "Refused with 403 (`NotRenewable`) for a token not created renewable, and 409 (`Superseded`) if " +
                "another request renewed or revoked the token meanwhile.")
            .Produces<RenewedTokenResponse>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status403Forbidden)
            .Produces<ServiceApiErrorModel>(StatusCodes.Status409Conflict);
    }

    // The manager comes from the API server's container, which hands out the lobby's services
    public static IResult GetToken(HttpContext context, ServiceTokenManager tokens)
    {
        // The token as it is now: the request was authenticated with it a moment ago
        ServiceTokenInfo? token = BearerToken(context) is { } jwt ? tokens.Authenticate(jwt) : null;
        return token is null
            ? Results.Unauthorized()
            : Results.Ok(ToModel(token));
    }

    public static IResult Renew(HttpContext context, ServiceTokenManager tokens)
    {
        if (BearerToken(context) is not { } jwt)
        {
            return Results.Unauthorized();
        }

        ServiceTokenResult result = tokens.Renew(jwt);
        if (!result.Succeeded)
        {
            log.Info($"SERVICE TOKEN RENEW refused: {result.Error}: {result.Message}");
            return Refused(result.Error, result.Message);
        }
        return Results.Ok(new RenewedTokenResponse { token = ToModel(result.Token!), jwt = result.Jwt! });
    }

    private static string? BearerToken(HttpContext context) =>
        ServiceApiAuthenticationHandler.GetBearerToken(context.Request);

    private static IResult Refused(ServiceTokenError kind, string? message)
    {
        ServiceApiErrorModel body = new() { message = message, error = kind.ToString() };
        return kind switch
        {
            ServiceTokenError.InvalidToken => Results.Json(body, statusCode: StatusCodes.Status401Unauthorized),
            ServiceTokenError.NotRenewable => Results.Json(body, statusCode: StatusCodes.Status403Forbidden),
            ServiceTokenError.Superseded => Results.Conflict(body),
            // Not an ArgumentException, which the API server answers 400
            _ => throw new InvalidOperationException($"No answer for {kind}"),
        };
    }

    private static ServiceApiTokenModel ToModel(ServiceTokenInfo token)
    {
        return new ServiceApiTokenModel
        {
            id = token.Id,
            name = token.Name,
            description = token.Description,
            scopes = token.Scopes.Select(scope => scope.ToString()).ToList(),
            renewable = token.Renewable,
            lifetimeDays = token.LifetimeDays,
            createdAt = token.CreatedAt,
            renewedAt = token.RenewedAt,
            expiresAt = token.ExpiresAt,
            // As the lobby sends webhooks: none to a stored URL that is not allowed
            webhookHost = token.WebhookUrl is { } url && ServiceWebhooks.ValidateUrl(url, out Uri? webhook, out _)
                ? ServiceWebhooks.LogTarget(webhook)
                : null,
        };
    }
}
