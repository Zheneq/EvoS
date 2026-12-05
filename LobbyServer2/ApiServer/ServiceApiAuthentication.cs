#nullable enable
using System;
using System.Linq;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CentralServer.ApiServer;

/// <summary>
/// Authenticates a service API request by its service token (<see cref="ServiceTokenManager"/>), a bearer JWT. The
/// request's user is the token: its id, its name and a claim for each of its scopes. A request without a valid token is
/// anonymous, which only the routes that allow anyone answer (<see cref="ServiceApiAuthorization"/>).
/// </summary>
public sealed class ServiceApiAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ServiceTokenManager tokens)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ServiceToken";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? jwt = GetBearerToken(Request);
        if (jwt is null)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        ServiceTokenInfo? token = tokens.Authenticate(jwt);
        if (token is null)
        {
            return Task.FromResult(AuthenticateResult.Fail("Not a valid service token"));
        }

        ClaimsIdentity identity = new(
        [
            new Claim(ClaimTypes.NameIdentifier, token.Id),
            new Claim(ClaimTypes.Name, token.Name),
            ..token.Scopes.Select(scope => new Claim(ServiceApiAuthorization.ScopeClaim, scope.ToString())),
        ], SchemeName);
        AuthenticationTicket ticket = new(new ClaimsPrincipal(identity), SchemeName);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Bearer";
        return base.HandleChallengeAsync(properties);
    }

    /// <summary>The token of an <c>Authorization: Bearer</c> header; null if there is none.</summary>
    public static string? GetBearerToken(HttpRequest request)
    {
        const string prefix = "Bearer ";
        string? header = request.Headers.Authorization.FirstOrDefault();
        return header is not null && header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? header[prefix.Length..].Trim()
            : null;
    }
}

/// <summary>
/// The service API's authorization: a route takes a valid service token unless it allows anyone, and a route of a
/// feature takes a token with that feature's scope (<see cref="RequireScope{TBuilder}"/>).
/// </summary>
public static class ServiceApiAuthorization
{
    public const string ScopeClaim = "scope";

    public static string PolicyName(ServiceScope scope) => $"scope:{scope}";

    public static void AddServiceApiAuthorization(this IServiceCollection services)
    {
        AuthorizationBuilder authorization = services.AddAuthorizationBuilder()
            // For a route that says nothing: a token, of any scope
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        foreach (ServiceScope scope in Enum.GetValues<ServiceScope>())
        {
            authorization.AddPolicy(PolicyName(scope), policy => policy.RequireClaim(ScopeClaim, scope.ToString()));
        }
    }

    /// <summary>The route takes a service token with <paramref name="scope"/>.</summary>
    public static TBuilder RequireScope<TBuilder>(this TBuilder builder, ServiceScope scope)
        where TBuilder : IEndpointConventionBuilder
    {
        return builder.RequireAuthorization(PolicyName(scope));
    }
}
