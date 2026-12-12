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
    private (string Jwt, string Id, string Secret) NewTokenWithWebhook(string receiver, params ServiceScope[] scopes)
    {
        string url = new Uri(_http.BaseAddress!, $"/test/hook/{receiver}").AbsoluteUri;
        ServiceTokenResult created = Tokens.Create(
            receiver, null, scopes.Length > 0 ? scopes : [ServiceScope.Players], false, 7, url, AdminId);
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

    private Task<HttpResponseMessage> Post(string path, string jwt, object body) =>
        Send(HttpMethod.Post, path, jwt, body);

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, string jwt, object body) =>
        _http.SendAsync(new HttpRequestMessage(method, path)
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", jwt) },
            Content = JsonContent.Create(body),
        });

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

    [Fact]
    public async Task EventRoutes_TakeTheEventsScope()
    {
        string events = NewToken(scopes: [ServiceScope.Events]);
        string players = NewToken(scopes: [ServiceScope.Players]);
        string unknown = $"/api/service/event/{Guid.NewGuid()}";

        foreach (string path in new[] { "/api/service/event", "/api/service/event/subTypes" })
        {
            Assert.Equal(HttpStatusCode.OK, (await Get(path, events)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Get(path, players)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await Get(unknown, events)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get(unknown, players)).StatusCode);
        foreach (string action in new[] { "activate", "start", "complete", "cancel" })
        {
            // Without a body, which a start may leave out
            HttpResponseMessage response = await Post($"{unknown}/{action}", events);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("NotFound", (await response.Content.ReadFromJsonAsync<ServiceApiErrorModel>())!.error);
            Assert.Equal(HttpStatusCode.Forbidden, (await Post($"{unknown}/{action}", players)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/api/service/event", events, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post("/api/service/event", players, new { })).StatusCode);
    }

    // An event of one player a team, created by the token over HTTP: its answer
    private async Task<HttpResponseMessage> CreateEvent(string jwt)
    {
        AccountDao accounts = _lobby.GetRequiredService<AccountDao>();
        long a = TestIds.Next();
        long b = TestIds.Next();
        accounts.CreateAccount(TestAccountHelper.MakeAccount(a, $"eventa{a}", 1500, 0, ""));
        accounts.CreateAccount(TestAccountHelper.MakeAccount(b, $"eventb{b}", 1500, 0, ""));

        return await Post("/api/service/event", jwt, new
        {
            name = "over the wire",
            subType = "AllFourCharacters@SubTypes",
            teamA = new[] { new { accountId = a } },
            teamB = new[] { new { accountId = b } },
        });
    }

    // Over the wire: the event is the creating token's, and no other token's
    [Fact]
    public async Task CreateEvent_TheCallingTokensOnly()
    {
        string jwt = Tokens.Create("site", null, [ServiceScope.Events], false, 7, null, AdminId).Jwt!;
        string other = Tokens.Create("other", null, [ServiceScope.Events], false, 7, null, AdminId).Jwt!;

        HttpResponseMessage created = await CreateEvent(jwt);

        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        JsonElement ev = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("Pending", ev.GetProperty("state").GetString());
        Assert.Equal("site", ev.GetProperty("owner").GetProperty("name").GetString());
        string path = $"/api/service/event/{ev.GetProperty("id").GetString()}";
        Assert.Equal(HttpStatusCode.OK, (await Get(path, jwt)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Get(path, other)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Post($"{path}/cancel", other)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Post($"{path}/cancel", jwt)).StatusCode);
    }

    // A team with a null player is a wrong request, not a failure of the lobby's
    [Fact]
    public async Task CreateEvent_NullPlayer_BadRequest()
    {
        string jwt = NewToken(scopes: [ServiceScope.Events]);

        HttpResponseMessage response = await Post("/api/service/event", jwt, new
        {
            name = "over the wire",
            subType = "AllFourCharacters@SubTypes",
            teamA = new object?[] { null },
            teamB = new object?[] { null },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        ServiceApiErrorModel error = (await response.Content.ReadFromJsonAsync<ServiceApiErrorModel>())!;
        Assert.Equal("InvalidRequest", error.error);
        Assert.Equal("A team has a player that is null", error.message);
    }

    [Fact]
    public async Task PromptRoutes_TakeThePromptsScope()
    {
        string prompts = NewToken(scopes: [ServiceScope.Prompts]);
        string players = NewToken(scopes: [ServiceScope.Players]);
        string unknown = $"/api/service/prompt/{Guid.NewGuid()}";

        Assert.Equal(HttpStatusCode.OK, (await Get("/api/service/prompt", prompts)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get("/api/service/prompt", players)).StatusCode);
        (HttpMethod, string)[] routes = [(HttpMethod.Get, unknown), (HttpMethod.Post, $"{unknown}/cancel")];
        foreach ((HttpMethod method, string path) in routes)
        {
            HttpResponseMessage response = await Send(method, path, prompts);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("NotFound", (await response.Content.ReadFromJsonAsync<ServiceApiErrorModel>())!.error);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(method, path, players)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/api/service/prompt", prompts, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post("/api/service/prompt", players, new { })).StatusCode);
    }

    [Fact]
    public async Task MapPickBanRoutes_TakeTheMapPickBanScope()
    {
        string pickBans = NewToken(scopes: [ServiceScope.MapPickBan]);
        string players = NewToken(scopes: [ServiceScope.Players]);
        string unknown = $"/api/service/mapPickBan/{Guid.NewGuid()}";

        foreach (string path in new[] { "/api/service/mapPickBan", "/api/service/mapPickBan/settings" })
        {
            Assert.Equal(HttpStatusCode.OK, (await Get(path, pickBans)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Get(path, players)).StatusCode);
        }
        (HttpMethod, string)[] routes = [(HttpMethod.Get, unknown), (HttpMethod.Post, $"{unknown}/abort")];
        foreach ((HttpMethod method, string path) in routes)
        {
            HttpResponseMessage response = await Send(method, path, pickBans);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("NotFound", (await response.Content.ReadFromJsonAsync<ServiceApiErrorModel>())!.error);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(method, path, players)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/api/service/mapPickBan", pickBans, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post("/api/service/mapPickBan", players, new { })).StatusCode);
    }

    [Fact]
    public async Task TournamentRoutes_TakeTheTournamentScope()
    {
        string tournaments = NewToken(scopes: [ServiceScope.Tournament]);
        string players = NewToken(scopes: [ServiceScope.Players]);
        string unknown = $"/api/service/tournament/{Guid.NewGuid()}";
        var name = new { name = "Spring Cup" };

        Assert.Equal(HttpStatusCode.OK, (await Get("/api/service/tournament", tournaments)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get("/api/service/tournament", players)).StatusCode);
        // The rename with a name, so that only the tournament is wrong
        (Func<string, Task<HttpResponseMessage>> Call, string What)[] routes =
        [
            (jwt => Get(unknown, jwt), "GET"),
            (jwt => Send(HttpMethod.Put, unknown, jwt, name), "PUT"),
            (jwt => Post($"{unknown}/end", jwt), "POST end"),
        ];
        foreach ((Func<string, Task<HttpResponseMessage>> call, string what) in routes)
        {
            HttpResponseMessage response = await call(tournaments);
            Assert.True(HttpStatusCode.NotFound == response.StatusCode, what);
            Assert.Equal("NotFound", (await response.Content.ReadFromJsonAsync<ServiceApiErrorModel>())!.error);
            Assert.True(HttpStatusCode.Forbidden == (await call(players)).StatusCode, what);
        }
        HttpResponseMessage noName = await Post("/api/service/tournament", tournaments, new { });
        Assert.Equal(HttpStatusCode.BadRequest, noName.StatusCode);
        Assert.Equal("InvalidRequest", (await noName.Content.ReadFromJsonAsync<ServiceApiErrorModel>())!.error);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post("/api/service/tournament", players, name)).StatusCode);
    }

    // A prompt for a new player, created by the token over HTTP: its answer
    private async Task<HttpResponseMessage> CreatePrompt(string jwt)
    {
        long accountId = TestIds.Next();
        _lobby.GetRequiredService<AccountDao>()
            .CreateAccount(TestAccountHelper.MakeAccount(accountId, $"prompted{accountId}", 1500, 0, ""));

        return await Post("/api/service/prompt", jwt, new { accountId, text = "Over the wire?" });
    }

    // Over the wire: the prompt is the creating token's, and no other token's
    [Fact]
    public async Task CreatePrompt_TheCallingTokensOnly()
    {
        string jwt = Tokens.Create("site", null, [ServiceScope.Prompts], false, 7, null, AdminId).Jwt!;
        string other = Tokens.Create("other", null, [ServiceScope.Prompts], false, 7, null, AdminId).Jwt!;

        HttpResponseMessage created = await CreatePrompt(jwt);

        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        JsonElement prompt = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("Pending", prompt.GetProperty("state").GetString());
        Assert.Equal("site", prompt.GetProperty("owner").GetProperty("name").GetString());
        string id = prompt.GetProperty("id").GetString()!;
        // The id in capitals is the same prompt's
        Assert.Equal(HttpStatusCode.OK, (await Get($"/api/service/prompt/{id.ToUpperInvariant()}", jwt)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Get($"/api/service/prompt/{id}", other)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Post($"/api/service/prompt/{id}/cancel", other)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Post($"/api/service/prompt/{id}/cancel", jwt)).StatusCode);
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

    // The whole way, from the lobby's own container: an event's end reaches its token's receiver, and no other
    [Fact]
    public async Task EventCancelled_TheOwnersReceiverGetsIt()
    {
        (string jwt, _, string secret) = NewTokenWithWebhook("owner", ServiceScope.Events);
        NewTokenWithWebhook("other", ServiceScope.Events);
        JsonElement ev = JsonDocument.Parse(await (await CreateEvent(jwt)).Content.ReadAsStringAsync()).RootElement;
        string id = ev.GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.OK, (await Post($"/api/service/event/{id}/cancel", jwt)).StatusCode);
        await Webhooks.DeliverDueAsync();

        ReceivedWebhook received = Assert.Single(_received);
        Assert.Equal("owner", received.Receiver);
        byte[] key = Convert.FromBase64String(secret[ServiceWebhooks.SecretPrefix.Length..]);
        byte[] signed = [..Encoding.UTF8.GetBytes($"{received.Id}.{received.Timestamp}."), ..received.Body];
        Assert.Equal("v1," + Convert.ToBase64String(HMACSHA256.HashData(key, signed)), received.Signature);
        JsonElement body = JsonDocument.Parse(received.Body).RootElement;
        Assert.Equal(MatchEventWebhooks.FinishedType, body.GetProperty("type").GetString());
        JsonElement sent = body.GetProperty("data").GetProperty("event");
        Assert.Equal(id, sent.GetProperty("id").GetString());
        Assert.Equal("Cancelled", sent.GetProperty("state").GetString());
    }

    // The whole way, from the lobby's own container: a prompt's end reaches its token's receiver, and no other
    [Fact]
    public async Task PromptCancelled_TheOwnersReceiverGetsIt()
    {
        (string jwt, _, _) = NewTokenWithWebhook("owner", ServiceScope.Prompts);
        NewTokenWithWebhook("other", ServiceScope.Prompts);
        JsonElement prompt = JsonDocument.Parse(await (await CreatePrompt(jwt)).Content.ReadAsStringAsync()).RootElement;
        string id = prompt.GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.OK, (await Post($"/api/service/prompt/{id}/cancel", jwt)).StatusCode);
        await Webhooks.DeliverDueAsync();

        ReceivedWebhook received = Assert.Single(_received);
        Assert.Equal("owner", received.Receiver);
        JsonElement body = JsonDocument.Parse(received.Body).RootElement;
        Assert.Equal(ConfirmationPromptWebhooks.FinishedType, body.GetProperty("type").GetString());
        JsonElement sent = body.GetProperty("data").GetProperty("prompt");
        Assert.Equal(id, sent.GetProperty("id").GetString());
        Assert.Equal("Cancelled", sent.GetProperty("state").GetString());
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
        Assert.Contains("/api/service/event/{id}/start", json);
        // The contract of webhooks and calls, in the document's description
        Assert.Contains("webhook-signature", json);
        Assert.Contains(MatchEventWebhooks.MatchEndedType, json);
        Assert.Contains(TournamentWebhooks.EndedType, json);
        Assert.Contains("### Calls", json);
        Assert.Contains(TournamentCalls.AddPlayersType, json);
        Assert.Equal(HttpStatusCode.OK, reference.StatusCode);
    }

    private sealed record ReceivedWebhook(string Receiver, string Id, string Timestamp, string Signature, byte[] Body);
}
