using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CentralServer;
using CentralServer.ApiServer;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using log4net;
using log4net.Appender;
using log4net.Repository.Hierarchy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tests.Lib;
using Xunit.Abstractions;
using static CentralServer.ApiServer.ServiceApiTokenController;

namespace Tests;

/// <summary>
/// The service API server as it runs, on a port of its own on the loopback, over a lobby with in-memory DAOs: who gets
/// through to what. Besides its own routes, it has a route of the test's own for each scope, one that says nothing
/// about who may call it, and receivers of webhooks, which the lobby sends to over HTTP.
/// </summary>
public class ServiceApiServerTest : EvosTest, IAsyncLifetime
{
    private const long AdminId = 1;
    // The tests' settings.yaml has none, and without one no token can have a webhook
    private const string ServiceApiKey = "the service API key of these tests, long enough";

    private readonly ServiceProvider _lobby;
    private readonly WebApplication _server;
    private readonly ConcurrentQueue<ReceivedWebhook> _received = new();
    private HttpClient _http = null!;

    public ServiceApiServerTest(ITestOutputHelper output) : base(output)
    {
        _lobby = new ServiceCollection()
            .AddLobbyServices(DB.CreateInMemory())
            .Replace(ServiceDescriptor.Singleton(lobby => new ServiceTokenManager(
                lobby.GetRequiredService<ServiceTokenDao>(), lobby.GetRequiredService<TimeProvider>(), ServiceApiKey)))
            .BuildServiceProvider();
        LobbyServices.Activate(_lobby);
        _server = new ServiceApiServer().Build(_lobby);
        foreach (ServiceScope scope in Enum.GetValues<ServiceScope>())
        {
            _server.MapGet($"/test/{scope}", () => scope.ToString()).RequireScope(scope);
        }
        _server.MapGet("/test/unmarked", () => "unmarked");
        _server.MapPost("/test/hook/{receiver}", async (string receiver, HttpRequest request) =>
        {
            using MemoryStream body = new();
            await request.Body.CopyToAsync(body);
            _received.Enqueue(new ReceivedWebhook(
                receiver,
                request.Headers["webhook-id"].ToString(),
                request.Headers["webhook-timestamp"].ToString(),
                request.Headers["webhook-signature"].ToString(),
                body.ToArray()));
        }).AllowAnonymous();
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

    private WebhookSender Webhooks => _lobby.GetRequiredService<WebhookSender>();

    private string NewToken(bool renewable = false, params ServiceScope[] scopes) =>
        Tokens.Create("site", null, scopes.Length > 0 ? scopes : [ServiceScope.Players], renewable, 7, null, AdminId).Jwt!;

    // A token whose webhooks go to this server's receiver of that name: its JWT, its id and its webhook secret
    private (string Jwt, string Id, string Secret) NewTokenWithWebhook(string receiver)
    {
        string url = new Uri(_http.BaseAddress!, $"/test/hook/{receiver}").AbsoluteUri;
        ServiceTokenResult created = Tokens.Create(receiver, null, [ServiceScope.Players], false, 7, url, AdminId);
        return (created.Jwt!, created.Token!.Id, created.WebhookSecret!);
    }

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

    // Answers the ping's id
    private async Task<string> SendPing(string jwt)
    {
        HttpResponseMessage response = await Post("/api/service/webhook/ping", jwt);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ServiceApiWebhookController.WebhookPingResponse>())!.deliveryId;
    }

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
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post("/api/service/webhook/ping", jwt)).StatusCode);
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
        Assert.Null(token.webhookHost);
    }

    // A stolen JWT reveals no more of the receiver than its host: its path and query may carry a secret
    [Fact]
    public async Task GetToken_TheWebhooksHost_NotItsUrl()
    {
        string jwt = Tokens.Create("site", null, [ServiceScope.Players], false, 7,
            "https://hooks.example.com:8443/evos/secret-path?key=query-secret", AdminId).Jwt!;

        HttpResponseMessage response = await Get("/api/service/token", jwt);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string json = await response.Content.ReadAsStringAsync();
        Assert.Equal("hooks.example.com:8443", JsonDocument.Parse(json).RootElement.GetProperty("webhookHost").GetString());
        Assert.DoesNotContain("secret-path", json);
        Assert.DoesNotContain("query-secret", json);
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

    // The whole way: queued for the calling token, and sent to its receiver over HTTP, signed with its webhook secret
    [Fact]
    public async Task Ping_TheCallersReceiverGetsIt()
    {
        (string jwt, string id, string secret) = NewTokenWithWebhook("caller");
        NewTokenWithWebhook("other");

        string deliveryId = await SendPing(jwt);
        await Webhooks.DeliverDueAsync();

        ReceivedWebhook received = Assert.Single(_received);
        Assert.Equal("caller", received.Receiver);
        Assert.Equal(deliveryId, received.Id);
        // As a receiver verifies it
        byte[] key = Convert.FromBase64String(secret[ServiceWebhooks.SecretPrefix.Length..]);
        byte[] signed = [..Encoding.UTF8.GetBytes($"{received.Id}.{received.Timestamp}."), ..received.Body];
        Assert.Equal("v1," + Convert.ToBase64String(HMACSHA256.HashData(key, signed)), received.Signature);
        JsonElement body = JsonDocument.Parse(received.Body).RootElement;
        Assert.Equal("ping", body.GetProperty("type").GetString());
        Assert.Equal(id, body.GetProperty("data").GetProperty("tokenId").GetString());
        Assert.Equal("caller", body.GetProperty("data").GetProperty("tokenName").GetString());
    }

    [Fact]
    public async Task Ping_AgainWhilePending_TheSamePing()
    {
        string jwt = NewTokenWithWebhook("caller").Jwt;
        string other = NewTokenWithWebhook("other").Jwt;

        string first = await SendPing(jwt);
        Assert.Equal(first, await SendPing(jwt));
        Assert.NotEqual(first, await SendPing(other));

        await Webhooks.DeliverDueAsync();
        Assert.Equal(2, _received.Count);
        Assert.NotEqual(first, await SendPing(jwt));
    }

    [Fact]
    public async Task Ping_TokenWithoutAWebhook_Conflict()
    {
        (string cleared, string id, _) = NewTokenWithWebhook("cleared");
        Tokens.SetWebhook(id, null, AdminId);

        foreach (string jwt in new[] { NewToken(), cleared })
        {
            HttpResponseMessage response = await Post("/api/service/webhook/ping", jwt);

            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("NoWebhook", (await response.Content.ReadFromJsonAsync<ServiceApiErrorModel>())!.error);
        }
        await Webhooks.DeliverDueAsync();
        Assert.Empty(_received);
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
        Assert.Contains("/api/service/webhook/ping", json);
        // The webhook contract, in the document's description
        Assert.Contains("webhook-signature", json);
        Assert.Equal(HttpStatusCode.OK, reference.StatusCode);
    }

    private sealed record ReceivedWebhook(string Receiver, string Id, string Timestamp, string Signature, byte[] Body);
}
