using CentralServer;
using CentralServer.ApiServer;
using EvoS.Framework.DataAccess;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// The handlers of the admin and the user API can be called: each service one takes is in the lobby's container.
/// Otherwise the server would start and then fail its requests, all of them.
/// </summary>
public class ApiServerRoutesTest(ITestOutputHelper output) : EvosTest(output)
{
    [Fact]
    public Task AdminApi() => BuildsEveryRoute(new AdminApiServer());

    [Fact]
    public Task UserApi() => BuildsEveryRoute(new UserApiServer());

    private static async Task BuildsEveryRoute(ApiServer server)
    {
        await using ServiceProvider lobby = new ServiceCollection()
            .AddLobbyServices(DB.CreateInMemory())
            .BuildServiceProvider();
        LobbyServices.Activate(lobby);
        await using WebApplication app = server.Build(lobby);

        // Building an endpoint resolves where each of its handler's parameters comes from
        IEnumerable<Endpoint> endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints);

        Assert.NotEmpty(endpoints);
    }
}
