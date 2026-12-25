using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using EvoS.DirectoryServer;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using log4net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;

namespace CentralServer.ApiServer;

public class ApiAuthMiddleware
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ApiAuthMiddleware));
    
    private readonly RequestDelegate _next;
    private readonly EvosAuth.Context _authContext;

    public ApiAuthMiddleware(RequestDelegate next, EvosAuth.Context authContext)
    {
        _next = next;
        _authContext = authContext;
    }

    public async Task InvokeAsync(HttpContext httpContext, AccountDao accounts)
    {
        Endpoint endpoint = httpContext.GetEndpoint();
        if (endpoint?.Metadata.GetMetadata<IAllowAnonymous>() == null)
        {
            EvosAuth.TokenData tokenData = EvosAuth.GetTokenData(httpContext.User);
            if (!EvosAuth.ValidateTokenData(httpContext, tokenData, _authContext))
            {
                httpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await httpContext.Response.WriteAsync("");
                return;
            }
        }
        
        PopulateRoles(httpContext, accounts);
        await _next(httpContext);
    }
    
    private static void PopulateRoles(HttpContext httpContext, AccountDao accounts)
    {
        try
        {
            if (httpContext.User.Identity != null
                && httpContext.User.Identity.IsAuthenticated
                && long.TryParse(httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier), out long accountId))
            {
                PersistedAccountData account = accounts.GetAccount(accountId);
                if (account != null && account.AccountComponent.IsDev())
                {
                    httpContext.User.AddIdentity(new ClaimsIdentity(new List<Claim>
                    {
                        new Claim(ClaimTypes.Role, "api_readonly"),
                        new Claim(ClaimTypes.Role, "api_admin"),
                    }));
                }
            }
        }
        catch (Exception e)
        {
            log.Error(e);
        }
    }
}