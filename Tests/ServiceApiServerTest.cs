using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CentralServer;
using CentralServer.ApiServer;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using log4net;
using log4net.Appender;
using log4net.Repository.Hierarchy;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Tests.Lib;
using Xunit.Abstractions;
using static CentralServer.ApiServer.ServiceApiTokenController;

namespace Tests;

/// <summary>
/// The service API server as it runs, on a port of its own on the loopback, over a lobby with in-memory DAOs: who gets
/// through to what. Besides its own routes, it has a route of the test's own for each scope, and one that says nothing
/// about who may call it.
/// </summary>
public class ServiceApiServerTest : EvosTest, IAsyncLifetime
{
    private const long AdminId = 1;

    private readonly ServiceProvider _lobby;
    private readonly WebApplication _server;
    private HttpClient _http = null!;

    public ServiceApiServerTest(ITestOutputHelper output) : base(output)
    {
        _lobby = new ServiceCollection().AddLobbyServices(DB.CreateInMemory()).BuildServiceProvider();
        LobbyServices.Activate(_lobby);
        _server = new ServiceApiServer().Build(_lobby);
        foreach (ServiceScope scope in Enum.GetValues<ServiceScope>())
        {
            _server.MapGet($"/test/{scope}", () => scope.ToString()).RequireScope(scope);
        }
        _server.MapGet("/test/unmarked", () => "unmarked");
        _server.Urls.Add("http://127.0.0.1:0");
    }

    public async Task InitializeAsync()
    {
        await _server.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_server.Urls.Single()) };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _server.DisposeAsync();
        await _lobby.DisposeAsync();
    }

    private ServiceTokenManager Tokens => _lobby.GetRequiredService<ServiceTokenManager>();

    private string NewToken(bool renewable = false, params ServiceScope[] scopes) =>
        Tokens.Create("site", null, scopes.Length > 0 ? scopes : [ServiceScope.Players], renewable, 7, null, AdminId).Jwt!;

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, string? jwt)
    {
        HttpRequestMessage request = new(method, path);
        if (jwt is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        }
        return _http.SendAsync(request);
    }

    private Task<HttpResponseMessage> Get(string path, string? jwt) => Send(HttpMethod.Get, path, jwt);

    private Task<HttpResponseMessage> Post(string path, string? jwt) => Send(HttpMethod.Post, path, jwt);

    // Each test adds an appender of its own to log4net's root, which configuring log4net again would detach
    [Fact]
    public async Task Building_LeavesLog4NetsAppendersAlone()
    {
        Logger root = ((Hierarchy)LogManager.GetRepository()).Root;
        MemoryAppender probe = new();
        root.AddAppender(probe);
        try
        {
            await using WebApplication server = new ServiceApiServer().Build(_lobby);

            Assert.Contains(probe, root.Appenders.Cast<IAppender>());
        }
        finally
        {
            root.RemoveAppender(probe);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a jwt")]
    public async Task NoValidToken_Unauthorized(string? jwt)
    {
        foreach (string path in new[] { "/api/service/token", "/test/Players", "/test/unmarked" })
        {
            HttpResponseMessage response = await Get(path, jwt);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("Bearer", response.Headers.WwwAuthenticate.Single().Scheme);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post("/api/service/token/renew", jwt)).StatusCode);
    }

    [Fact]
    public async Task RevokedToken_Unauthorized()
    {
        string jwt = NewToken();
        Assert.Equal(HttpStatusCode.OK, (await Get("/test/Players", jwt)).StatusCode);

        Tokens.Revoke(Tokens.GetTokens().Single().Id, AdminId);

        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/test/Players", jwt)).StatusCode);
    }

    [Fact]
    public async Task ScopedRoute_OnlyForATokenWithTheScope()
    {
        string players = NewToken(scopes: [ServiceScope.Players]);
        string both = NewToken(scopes: [ServiceScope.Players, ServiceScope.LobbyStatus]);

        Assert.Equal(HttpStatusCode.OK, (await Get("/test/Players", players)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get("/test/LobbyStatus", players)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Get("/test/Players", both)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Get("/test/LobbyStatus", both)).StatusCode);
    }

    [Fact]
    public async Task LobbyRoutes_TakeTheirScopes()
    {
        string status = NewToken(scopes: [ServiceScope.LobbyStatus]);
        string players = NewToken(scopes: [ServiceScope.Players]);
        long noSuchPlayer = TestIds.Next();

        Assert.Equal(HttpStatusCode.OK, (await Get("/api/service/lobby/status", status)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get("/api/service/lobby/status", players)).StatusCode);

        foreach (string path in new[] { $"/api/service/player/{noSuchPlayer}", "/api/service/player?handle=nobody" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await Get(path, players)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Get(path, status)).StatusCode);
        }

        HttpResponseMessage batch = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/service/player/batch")
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", players) },
            Content = JsonContent.Create(new ServiceApiLobbyController.PlayerBatchRequest { accountIds = [noSuchPlayer] }),
        });
        Assert.Equal(HttpStatusCode.OK, batch.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post("/api/service/player/batch", status)).StatusCode);
    }

    // A route that says nothing still takes a token
    [Fact]
    public async Task UnmarkedRoute_AnyToken()
    {
        Assert.Equal(HttpStatusCode.OK, (await Get("/test/unmarked", NewToken())).StatusCode);
    }

    [Fact]
    public async Task GetToken_TheCallingToken()
    {
        Tokens.Create("other", null, [ServiceScope.LobbyStatus], false, 7, null, AdminId);
        string jwt = NewToken(renewable: true, ServiceScope.Players, ServiceScope.LobbyStatus);

        HttpResponseMessage response = await Get("/api/service/token", jwt);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        ServiceApiTokenModel token = (await response.Content.ReadFromJsonAsync<ServiceApiTokenModel>())!;
        Assert.Equal("site", token.name);
        Assert.Equal(["LobbyStatus", "Players"], token.scopes);
        Assert.True(token.renewable);
        Assert.Equal(7, token.lifetimeDays);
    }

    [Fact]
    public async Task Renew_ANewJwtAndTheOldOneRefused()
    {
        string jwt = NewToken(renewable: true);

        HttpResponseMessage response = await Post("/api/service/token/renew", jwt);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        RenewedTokenResponse renewed = (await response.Content.ReadFromJsonAsync<RenewedTokenResponse>())!;
        Assert.NotNull(renewed.token.renewedAt);
        Assert.Equal(HttpStatusCode.OK, (await Get("/test/Players", renewed.jwt)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/test/Players", jwt)).StatusCode);
    }

    [Fact]
    public async Task Renew_NotRenewable_Forbidden()
    {
        string jwt = NewToken(renewable: false);

        HttpResponseMessage response = await Post("/api/service/token/renew", jwt);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        ServiceApiErrorModel error = (await response.Content.ReadFromJsonAsync<ServiceApiErrorModel>())!;
        Assert.Equal(nameof(ServiceTokenError.NotRenewable), error.error);
        Assert.Equal(HttpStatusCode.OK, (await Get("/test/Players", jwt)).StatusCode);
    }

    [Fact]
    public async Task Docs_ForAnyone()
    {
        HttpResponseMessage document = await Get("/openapi/v1.json", null);
        HttpResponseMessage reference = await Get("/scalar/v1", null);

        Assert.Equal(HttpStatusCode.OK, document.StatusCode);
        string json = await document.Content.ReadAsStringAsync();
        Assert.Contains("/api/service/token/renew", json);
        Assert.Contains("\"bearer\"", json);
        Assert.Equal(HttpStatusCode.OK, reference.StatusCode);
    }
}
