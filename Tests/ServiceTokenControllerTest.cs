using System.Security.Claims;
using CentralServer.ApiServer;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;
using static CentralServer.ApiServer.ServiceTokenController;

namespace Tests;

/// <summary>
/// Tests for the admin API's service token handlers, called directly with a <see cref="ServiceTokenManager"/> of the
/// test's own. What the manager does is <see cref="ServiceTokenManagerTest"/>'s; these test what the API takes and
/// answers.
/// </summary>
public class ServiceTokenControllerTest : EvosTest
{
    private static readonly long AdminId = TestIds.Next();
    private static readonly long OtherAdminId = TestIds.Next();
    // Its path and query stand for a receiver's secrets, which no log may carry
    private const string WebhookUrl = "https://hooks.example.com/evos/secret-path?key=query-secret";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly AccountDao _accounts;
    private readonly ServiceTokenManager _tokens;

    public ServiceTokenControllerTest(ITestOutputHelper output) : base(output)
    {
        DB db = DB.CreateInMemory();
        _accounts = db.AccountDao;
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(AdminId, "admin", 1500, 0, ""));
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(OtherAdminId, "other", 1500, 0, ""));
        _tokens = new ServiceTokenManager(db.ServiceTokenDao, _time, "the service API key of these tests, long enough");
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private static ClaimsPrincipal Admin(long accountId, string name) => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.Name, name),
        new Claim(ClaimTypes.NameIdentifier, accountId.ToString()),
    ]));

    private IResult Create(CreateServiceTokenRequest request) =>
        CreateToken(request, Admin(AdminId, "admin"), _tokens, _accounts);

    private CreatedServiceTokenResponse CreateSite() => Answered<CreatedServiceTokenResponse>(Create(
        new CreateServiceTokenRequest { name = "site", scopes = ["Players"], lifetimeDays = 7 }));

    private IResult SetWebhook(string id, string? webhookUrl) =>
        ServiceTokenController.SetWebhook(
            id, new SetWebhookRequest { webhookUrl = webhookUrl }, Admin(AdminId, "admin"), _tokens, _accounts);

    private static T Answered<T>(IResult result) => Assert.IsType<Ok<T>>(result).Value!;

    // The key a webhook secret stands for
    private static byte[] KeyOf(string? secret)
    {
        Assert.NotNull(secret);
        Assert.StartsWith(ServiceWebhooks.SecretPrefix, secret);
        return Convert.FromBase64String(secret[ServiceWebhooks.SecretPrefix.Length..]);
    }

    // The refusal and its kind
    private static ServiceTokenErrorModel Refusal<TResult>(IResult result, ServiceTokenError kind)
        where TResult : IValueHttpResult<ServiceTokenErrorModel>
    {
        ServiceTokenErrorModel body = Assert.IsType<TResult>(result).Value!;
        Assert.Equal(kind.ToString(), body.error);
        return body;
    }

    [Fact]
    public void GetTokens_NoneYet_WhatANewOneMayHave()
    {
        ServiceTokensResponse response = Answered<ServiceTokensResponse>(GetTokens(Admin(AdminId, "admin"), _tokens, _accounts));

        Assert.Empty(response.tokens);
        Assert.Equal(["LobbyStatus", "Players", "Events", "Prompts", "MapPickBan", "Tournament"], response.scopes);
        Assert.Equal(ServiceTokenManager.MaxLifetimeDays, response.maxLifetimeDays);
    }

    [Fact]
    public void CreateToken_TheTokenAndItsJwt()
    {
        IResult result = Create(new CreateServiceTokenRequest
        {
            name = "site", description = "brackets", scopes = ["Players", "LobbyStatus"], renewable = true,
            lifetimeDays = 7,
        });

        CreatedServiceTokenResponse created = Answered<CreatedServiceTokenResponse>(result);
        ServiceTokenModel token = created.token;
        Assert.Equal("site", token.name);
        Assert.Equal("brackets", token.description);
        Assert.Equal(["LobbyStatus", "Players"], token.scopes);
        Assert.True(token.renewable);
        Assert.Equal(7, token.lifetimeDays);
        Assert.Equal(Now, token.createdAt);
        Assert.Equal(AdminId, token.createdByAccountId);
        Assert.Equal($"admin#{AdminId}", token.createdByHandle);
        Assert.Equal(Now.AddDays(7), token.expiresAt);
        Assert.Null(token.renewedAt);
        Assert.Null(token.revokedAt);
        Assert.Equal("Active", token.status);
        Assert.Null(token.webhookUrl);
        Assert.Null(created.webhookSecret);
        Assert.Equal(token.id, _tokens.Authenticate(created.jwt)?.Id);

        ServiceTokenModel listed = Assert.Single(
            Answered<ServiceTokensResponse>(GetTokens(Admin(AdminId, "admin"), _tokens, _accounts)).tokens);
        Assert.Equal(token.id, listed.id);
        Assert.Equal($"admin#{AdminId}", listed.createdByHandle);
    }

    // Only a ServiceScope by its name: not a number, another case, or several at once
    [Theory]
    [InlineData("1")]
    [InlineData("players")]
    [InlineData(" Players")]
    [InlineData("Players,LobbyStatus")]
    [InlineData("NoSuchScope")]
    [InlineData("")]
    public void CreateToken_ScopeNotByItsName_BadRequest(string scope)
    {
        IResult result = Create(new CreateServiceTokenRequest { name = "site", scopes = ["Players", scope] });

        Assert.Contains($"Unknown scope {scope}",
            Refusal<BadRequest<ServiceTokenErrorModel>>(result, ServiceTokenError.InvalidRequest).message);
        Assert.Empty(_tokens.GetTokens());
    }

    [Fact]
    public void CreateToken_ManagerRefuses_BadRequest()
    {
        Refusal<BadRequest<ServiceTokenErrorModel>>(
            Create(new CreateServiceTokenRequest()), ServiceTokenError.InvalidRequest);
        Refusal<BadRequest<ServiceTokenErrorModel>>(
            Create(new CreateServiceTokenRequest
            {
                name = "site", scopes = ["Players"], lifetimeDays = ServiceTokenManager.MaxLifetimeDays + 1,
            }),
            ServiceTokenError.InvalidRequest);
        Assert.Empty(_tokens.GetTokens());
    }

    [Fact]
    public void CreateToken_WithAWebhook_AnswersItsSecret()
    {
        CreatedServiceTokenResponse created = Answered<CreatedServiceTokenResponse>(Create(new CreateServiceTokenRequest
        {
            name = "site", scopes = ["Players"], webhookUrl = " HTTPS://Hooks.Example.COM/evos/secret-path?key=query-secret ",
        }));

        Assert.Equal(WebhookUrl, created.token.webhookUrl);
        Assert.Equal(KeyOf(created.webhookSecret), _tokens.FindWebhook(created.token.id)!.Key);
        ServiceTokenModel listed = Assert.Single(
            Answered<ServiceTokensResponse>(GetTokens(Admin(AdminId, "admin"), _tokens, _accounts)).tokens);
        Assert.Equal(WebhookUrl, listed.webhookUrl);
    }

    [Fact]
    public void CreateToken_WebhookUrlNotAllowed_BadRequest()
    {
        ServiceTokenErrorModel refusal = Refusal<BadRequest<ServiceTokenErrorModel>>(
            Create(new CreateServiceTokenRequest
            {
                name = "site", scopes = ["Players"], webhookUrl = "http://hooks.example.com/evos",
            }),
            ServiceTokenError.InvalidRequest);

        Assert.Contains("https", refusal.message);
        Assert.Empty(_tokens.GetTokens());
    }

    [Fact]
    public void SetWebhook_TheTokenAndItsNewSecret()
    {
        CreatedServiceTokenResponse created = CreateSite();

        WebhookSetResponse set = Answered<WebhookSetResponse>(SetWebhook(created.token.id, WebhookUrl));

        Assert.Equal(created.token.id, set.token.id);
        Assert.Equal(WebhookUrl, set.token.webhookUrl);
        Assert.Equal(KeyOf(set.webhookSecret), _tokens.FindWebhook(created.token.id)!.Key);

        WebhookSetResponse again = Answered<WebhookSetResponse>(SetWebhook(created.token.id, WebhookUrl));
        Assert.NotEqual(set.webhookSecret, again.webhookSecret);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void SetWebhook_NoUrl_ClearsIt(string? webhookUrl)
    {
        CreatedServiceTokenResponse created = CreateSite();
        SetWebhook(created.token.id, WebhookUrl);

        WebhookSetResponse cleared = Answered<WebhookSetResponse>(SetWebhook(created.token.id, webhookUrl));

        Assert.Null(cleared.token.webhookUrl);
        Assert.Null(cleared.webhookSecret);
        Assert.Null(_tokens.FindWebhook(created.token.id));
    }

    [Fact]
    public void SetWebhook_UrlNotAllowed_BadRequest()
    {
        CreatedServiceTokenResponse created = CreateSite();

        Refusal<BadRequest<ServiceTokenErrorModel>>(
            SetWebhook(created.token.id, "https://user:password@hooks.example.com/evos"),
            ServiceTokenError.InvalidRequest);
        Assert.Null(_tokens.FindWebhook(created.token.id));
    }

    [Fact]
    public void SetWebhook_NoSuchToken_NotFound()
    {
        Refusal<NotFound<ServiceTokenErrorModel>>(SetWebhook("no such token", WebhookUrl), ServiceTokenError.NotFound);
    }

    [Fact]
    public void SetWebhook_RevokedToken_Conflict()
    {
        CreatedServiceTokenResponse created = CreateSite();
        RevokeToken(created.token.id, Admin(AdminId, "admin"), _tokens, _accounts);

        Refusal<Conflict<ServiceTokenErrorModel>>(
            SetWebhook(created.token.id, WebhookUrl), ServiceTokenError.AlreadyRevoked);
    }

    // The URL's path and query may hold a secret of the receiver's: the manager logs the host, the API none of it
    [Fact]
    public void Logs_NoWebhookUrl()
    {
        using LogCapture logs = new();

        CreatedServiceTokenResponse created = Answered<CreatedServiceTokenResponse>(Create(
            new CreateServiceTokenRequest { name = "site", scopes = ["Players"], webhookUrl = WebhookUrl }));
        SetWebhook(created.token.id, WebhookUrl.Replace("hooks.", "other."));
        SetWebhook(created.token.id, "http://hooks.example.com/evos/secret-path?key=query-secret");
        SetWebhook(created.token.id, null);

        List<string> messages = logs.Mentioning(created.token.id).Select(e => e.RenderedMessage!).ToList();
        Assert.Equal(7, messages.Count);
        Assert.Contains(messages, message => message.Contains("hooks.example.com"));
        Assert.Contains(messages, message => message.Contains("other.example.com"));
        Assert.All(messages, message =>
        {
            Assert.DoesNotContain("evos", message);
            Assert.DoesNotContain("secret", message);
            Assert.DoesNotContain(ServiceWebhooks.SecretPrefix, message);
        });
    }

    [Fact]
    public void RevokeToken_TheTokenRevoked()
    {
        CreatedServiceTokenResponse created = CreateSite();
        _time.Advance(TimeSpan.FromMinutes(5));

        ServiceTokenModel revoked = Answered<ServiceTokenModel>(
            RevokeToken(created.token.id, Admin(OtherAdminId, "other"), _tokens, _accounts));

        Assert.Equal("Revoked", revoked.status);
        Assert.Equal(Now, revoked.revokedAt);
        Assert.Equal(OtherAdminId, revoked.revokedByAccountId);
        Assert.Equal($"other#{OtherAdminId}", revoked.revokedByHandle);
        Assert.Null(_tokens.Authenticate(created.jwt));
    }

    [Fact]
    public void RevokeToken_Twice_Conflict()
    {
        CreatedServiceTokenResponse created = CreateSite();
        RevokeToken(created.token.id, Admin(AdminId, "admin"), _tokens, _accounts);

        Refusal<Conflict<ServiceTokenErrorModel>>(
            RevokeToken(created.token.id, Admin(AdminId, "admin"), _tokens, _accounts),
            ServiceTokenError.AlreadyRevoked);
    }

    [Fact]
    public void RevokeToken_NoSuchToken_NotFound()
    {
        Refusal<NotFound<ServiceTokenErrorModel>>(
            RevokeToken("no such token", Admin(AdminId, "admin"), _tokens, _accounts),
            ServiceTokenError.NotFound);
    }

    [Fact]
    public void NotAnAdmin_Unauthorized()
    {
        ClaimsPrincipal anonymous = new(new ClaimsIdentity());

        Assert.IsType<UnauthorizedHttpResult>(GetTokens(anonymous, _tokens, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(CreateToken(
            new CreateServiceTokenRequest { name = "site", scopes = ["Players"] }, anonymous, _tokens, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(RevokeToken("any", anonymous, _tokens, _accounts));
        Assert.Empty(_tokens.GetTokens());

        CreatedServiceTokenResponse created = CreateSite();
        Assert.IsType<UnauthorizedHttpResult>(ServiceTokenController.SetWebhook(
            created.token.id, new SetWebhookRequest { webhookUrl = WebhookUrl }, anonymous, _tokens, _accounts));
        Assert.Null(_tokens.FindWebhook(created.token.id));
    }
}
