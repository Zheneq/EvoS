#nullable enable
using System.Collections.Generic;
using System.Threading.Tasks;
using EvoS.DirectoryServer;
using EvoS.Framework;
using log4net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi.Models;
using Scalar.AspNetCore;

namespace CentralServer.ApiServer;

/// <summary>
/// The API for external software, such as a tournament's, on <c>ServiceApiPort</c>; off unless <c>ServiceApiKey</c> is
/// set. A request is authenticated by a service token (<see cref="ServiceApiAuthenticationHandler"/>), and a feature's
/// routes take a token with its scope (<see cref="ServiceApiAuthorization"/>). Each feature maps its own routes. The
/// OpenAPI document (<c>/openapi/v1.json</c>), whose description has the webhook contract, and its reference page
/// (<c>/scalar/v1</c>) are open to anyone: they show the routes, not data.
/// </summary>
public class ServiceApiServer() : ApiServer(
    LogManager.GetLogger(typeof(ServiceApiServer)),
    EvosConfiguration.GetServiceApiKey(),
    EvosConfiguration.GetServiceApiPort(),
    EvosAuth.Context.SERVICE_API)
{
    // The top of the OpenAPI document's description, before the webhook contract. The fault it tells of is in doc 12,
    // B9: drop that paragraph once the document has teamB's items.
    private const string Introduction =
        "The lobby's API for external software, such as a tournament's. Each request but these docs takes a service " +
        "token, as a bearer JWT, and a feature's routes one with its scope. A refusal a route describes has a body " +
        "with its kind (`error`) and why (`message`).\n\n" +
        "A known fault of this document: `teamB` shows as a list of anything (`\"items\": {}`) in an event, as the " +
        "event routes take and answer it, and in a game of `GET /api/service/lobby/status`. Its items are the same " +
        "as `teamA`'s beside it. The library that writes the document leaves out the items of the second list of " +
        "the same type in an object.";

    protected override void ConfigureAuthentication(IServiceCollection services)
    {
        services.AddAuthentication(ServiceApiAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, ServiceApiAuthenticationHandler>(
                ServiceApiAuthenticationHandler.SchemeName, null);
    }

    protected override void ConfigureBuilder(WebApplicationBuilder builder)
    {
        builder.Services.AddServiceApiAuthorization();
        builder.Services.AddOpenApi("v1", options => options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info = new OpenApiInfo
            {
                Title = "EvoS Service API",
                Version = "v1",
                Description = Introduction + "\n\n" + ServiceApiWebhookController.Description,
            };
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes["Bearer"] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT",
                Description = "A service token, which an admin creates on the admin panel's Service Tokens page. " +
                              "Each route but these docs takes one, and a feature's routes one with its scope."
            };
            document.SecurityRequirements =
            [
                new OpenApiSecurityRequirement
                {
                    {
                        new OpenApiSecurityScheme
                        {
                            Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
                        },
                        new List<string>()
                    }
                }
            ];
            return Task.CompletedTask;
        }));
    }

    // Authenticated by the scheme ConfigureAuthentication adds
    protected override void ConfigureAuth(WebApplication app)
    {
    }

    protected override void ConfigureApp(WebApplication app)
    {
        app.MapOpenApi().AllowAnonymous();
        app.MapScalarApiReference(options => options
                .WithTitle("EvoS Service API")
                .WithDefaultFonts(false)) // do not use external Scalar's CDN
            .AllowAnonymous();

        ServiceApiTokenController.MapRoutes(app);
        ServiceApiLobbyController.MapRoutes(app);
        ServiceApiEventController.MapRoutes(app);
        ServiceApiPromptController.MapRoutes(app);
        ServiceApiMapPickBanController.MapRoutes(app);
        ServiceApiTournamentController.MapRoutes(app);
        ServiceApiWebhookController.MapRoutes(app);

        app.UseAuthorization();
    }
}

/// <summary>A refusal on the service API: ApiServer.ErrorResponseModel, with the kind of refusal.</summary>
public class ServiceApiErrorModel
{
    public string? message { get; set; }
    public string error { get; set; } = "";
}
