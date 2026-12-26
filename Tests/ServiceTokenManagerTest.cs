using CentralServer.ApiServer;
using EvoS.DirectoryServer;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="ServiceTokenManager"/>, each on an instance of its own over an in-memory token store and a fake
/// clock, which the JWTs are checked against too, with a service API key of the tests' own for webhook secrets.
/// </summary>
public class ServiceTokenManagerTest : EvosTest
{
    private const long AdminId = 7;
    private const string ServiceApiKey = "the service API key of these tests, as long as a real one";
    private const string WebhookUrl = "https://hooks.example.com/evos?key=receiver-secret";

    private readonly ServiceTokenDao _dao = DB.CreateInMemory().ServiceTokenDao;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly ServiceTokenManager _tokens;

    public ServiceTokenManagerTest(ITestOutputHelper output) : base(output)
    {
        _tokens = new ServiceTokenManager(_dao, _time, ServiceApiKey);
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private ServiceTokenResult Create(bool renewable = false, int? lifetimeDays = 7, string? webhookUrl = null) =>
        _tokens.Create(
            "tournament site", "brackets", [ServiceScope.Players], renewable, lifetimeDays, webhookUrl, AdminId);

    // The same store, with the service API off: no ServiceApiKey
    private ServiceTokenManager ServiceApiOff() => new(_dao, _time, "");

    // The key a webhook secret stands for
    private static byte[] KeyOf(string? secret)
    {
        Assert.NotNull(secret);
        Assert.StartsWith(ServiceWebhooks.SecretPrefix, secret);
        return Convert.FromBase64String(secret[ServiceWebhooks.SecretPrefix.Length..]);
    }

    // The same token as it was then: a record compares its list of scopes by reference
    private static void AssertSame(ServiceTokenInfo expected, ServiceTokenInfo? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.Scopes, actual.Scopes);
        IReadOnlyList<ServiceScope> none = [];
        Assert.Equal(expected with { Scopes = none }, actual with { Scopes = none });
    }

    [Fact]
    public void Create_IssuesAJwtThatAuthenticates()
    {
        ServiceTokenResult created = _tokens.Create(
            " tournament site ", " brackets ", [ServiceScope.Players, ServiceScope.LobbyStatus, ServiceScope.Players],
            renewable: true, lifetimeDays: 7, webhookUrl: null, AdminId);

        Assert.True(created.Succeeded);
        ServiceTokenInfo token = created.Token!;
        Assert.Equal("tournament site", token.Name);
        Assert.Equal("brackets", token.Description);
        Assert.Equal([ServiceScope.LobbyStatus, ServiceScope.Players], token.Scopes);
        Assert.True(token.Renewable);
        Assert.Equal(7, token.LifetimeDays);
        Assert.Null(token.WebhookUrl);
        Assert.Null(created.WebhookSecret);
        Assert.Equal(Now, token.CreatedAt);
        Assert.Equal(AdminId, token.CreatedByAccountId);
        Assert.Equal(Now.AddDays(7), token.ExpiresAt);
        Assert.Equal(ServiceTokenStatus.Active, token.Status);

        AssertSame(token, _tokens.Authenticate(created.Jwt!));
    }

    [Fact]
    public void Create_WithoutALifetime_LastsTheLongestAllowed()
    {
        ServiceTokenResult created = Create(lifetimeDays: null);

        Assert.Equal(ServiceTokenManager.MaxLifetimeDays, created.Token!.LifetimeDays);
        Assert.Equal(Now.AddDays(ServiceTokenManager.MaxLifetimeDays), created.Token.ExpiresAt);
    }

    public static TheoryData<string?, ServiceScope[]?, int?> BadRequests => new()
    {
        { null, [ServiceScope.Players], 7 },
        { " ", [ServiceScope.Players], 7 },
        { "site", null, 7 },
        { "site", [], 7 },
        { "site", [(ServiceScope)99], 7 },
        { "site", [ServiceScope.Players], 0 },
        { "site", [ServiceScope.Players], ServiceTokenManager.MaxLifetimeDays + 1 },
        { "site", [ServiceScope.Players], int.MaxValue },
    };

    [Theory]
    [MemberData(nameof(BadRequests))]
    public void Create_BadRequest_IsRefusedAndStoresNothing(string? name, ServiceScope[]? scopes, int? lifetimeDays)
    {
        ServiceTokenResult created = _tokens.Create(name, null, scopes, false, lifetimeDays, null, AdminId);

        Assert.Equal(ServiceTokenError.InvalidRequest, created.Error);
        Assert.NotNull(created.Message);
        Assert.Null(created.Jwt);
        Assert.Empty(_tokens.GetTokens());
    }

    // Its JWT would work nowhere, then or once a key is set
    [Theory]
    [InlineData(null)]
    [InlineData(WebhookUrl)]
    public void Create_WhileTheServiceApiIsOff_IsRefusedAndStoresNothing(string? webhookUrl)
    {
        ServiceTokenManager tokens = ServiceApiOff();

        ServiceTokenResult created = tokens.Create("site", null, [ServiceScope.Players], false, 7, webhookUrl, AdminId);

        Assert.Equal(ServiceTokenError.InvalidRequest, created.Error);
        Assert.Contains("ServiceApiKey", created.Message);
        Assert.Null(created.Jwt);
        Assert.Empty(tokens.GetTokens());
    }

    [Fact]
    public void GetTokens_ListsNewestFirstWithTheirStatus()
    {
        ServiceTokenResult revoked = Create();
        _tokens.Revoke(revoked.Token!.Id, AdminId);
        _time.Advance(TimeSpan.FromDays(1));
        ServiceTokenResult expired = Create(lifetimeDays: 1);
        _time.Advance(TimeSpan.FromHours(1));
        ServiceTokenResult active = Create();
        _time.Advance(TimeSpan.FromDays(1));

        Assert.Equal(
            [
                (active.Token!.Id, ServiceTokenStatus.Active),
                (expired.Token!.Id, ServiceTokenStatus.Expired),
                (revoked.Token.Id, ServiceTokenStatus.Revoked),
            ],
            _tokens.GetTokens().Select(t => (t.Id, t.Status)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a jwt")]
    [InlineData("a.b.c")]
    public void Authenticate_NotAJwt_IsRefused(string jwt)
    {
        Create();

        Assert.Null(_tokens.Authenticate(jwt));
    }

    [Fact]
    public void Authenticate_TokenNotStored_IsRefused()
    {
        ServiceTokenManager other = new ServiceTokenManager(DB.CreateInMemory().ServiceTokenDao, _time, ServiceApiKey);
        ServiceTokenResult elsewhere = other.Create("elsewhere", null, [ServiceScope.Players], false, 7, null, AdminId);

        Assert.Null(_tokens.Authenticate(elsewhere.Jwt!));
    }

    [Fact]
    public void Authenticate_SignedWithAnotherSecret_IsRefused()
    {
        ServiceTokenResult created = Create();
        ServiceTokenDao.ServiceToken token = _dao.Find(created.Token!.Id);
        token.Secret = "another secret, as long as a real one would be, so that the key is long enough for HS512";
        string forged = EvosAuth.GenerateServiceToken(token, ServiceApiKey, Now);

        Assert.Null(_tokens.Authenticate(forged));
        Assert.NotNull(_tokens.Authenticate(created.Jwt!));
    }

    // Changing ServiceApiKey invalidates every JWT: they are signed with the manager's key
    [Fact]
    public void Authenticate_WithAnotherServiceApiKey_IsRefused()
    {
        ServiceTokenResult created = Create();
        ServiceTokenManager rotated = new ServiceTokenManager(_dao, _time, ServiceApiKey + " rotated");

        Assert.Null(rotated.Authenticate(created.Jwt!));
        Assert.NotNull(_tokens.Authenticate(created.Jwt!));
    }

    [Fact]
    public void Authenticate_ExpiredToken_IsRefused()
    {
        ServiceTokenResult created = Create(lifetimeDays: 7);

        _time.Advance(TimeSpan.FromDays(7) - TimeSpan.FromSeconds(1));
        Assert.NotNull(_tokens.Authenticate(created.Jwt!));

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(_tokens.Authenticate(created.Jwt!));
    }

    [Fact]
    public void Revoke_RefusesTheTokenAtOnce()
    {
        ServiceTokenResult created = Create();
        _time.Advance(TimeSpan.FromMinutes(5));

        ServiceTokenResult revoked = _tokens.Revoke(created.Token!.Id, AdminId + 1);

        Assert.True(revoked.Succeeded);
        Assert.Equal(ServiceTokenStatus.Revoked, revoked.Token!.Status);
        Assert.Equal(Now, revoked.Token.RevokedAt);
        Assert.Equal(AdminId + 1, revoked.Token.RevokedByAccountId);
        Assert.Null(_tokens.Authenticate(created.Jwt!));
    }

    [Fact]
    public void Revoke_Twice_IsRefused()
    {
        ServiceTokenResult created = Create();
        _tokens.Revoke(created.Token!.Id, AdminId);
        DateTime revokedAt = Now;
        _time.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(ServiceTokenError.AlreadyRevoked, _tokens.Revoke(created.Token.Id, AdminId + 1).Error);
        Assert.Equal(revokedAt, _dao.Find(created.Token.Id).RevokedAt);
        Assert.Equal(AdminId, _dao.Find(created.Token.Id).RevokedByAccountId);
    }

    [Fact]
    public void Revoke_NoSuchToken_IsRefused()
    {
        Assert.Equal(ServiceTokenError.NotFound, _tokens.Revoke("no such token", AdminId).Error);
    }

    [Fact]
    public void Renew_ReplacesTheSecretAndLastsTheTokensLifetimeFromNow()
    {
        ServiceTokenResult created = Create(renewable: true, lifetimeDays: 7);
        _time.Advance(TimeSpan.FromDays(5));

        ServiceTokenResult renewed = _tokens.Renew(created.Jwt!);

        Assert.True(renewed.Succeeded);
        ServiceTokenInfo token = renewed.Token!;
        Assert.Equal(created.Token!.Id, token.Id);
        Assert.Equal(created.Token.Scopes, token.Scopes);
        Assert.Equal(created.Token.CreatedAt, token.CreatedAt);
        Assert.Equal(Now, token.RenewedAt);
        Assert.Equal(Now.AddDays(7), token.ExpiresAt);
        Assert.Null(_tokens.Authenticate(created.Jwt!));
        AssertSame(token, _tokens.Authenticate(renewed.Jwt!));

        _time.Advance(TimeSpan.FromDays(6));
        Assert.NotNull(_tokens.Authenticate(renewed.Jwt!));
    }

    [Fact]
    public void Renew_NeverLastsLongerThanTokensMayNow()
    {
        DateTime createdAt = Now;
        _dao.Insert(new ServiceTokenDao.ServiceToken
        {
            Id = "from-a-longer-max",
            Name = "old",
            Secret = new string('s', 88),
            Scopes = [ServiceScope.Players],
            Renewable = true,
            LifetimeDays = ServiceTokenManager.MaxLifetimeDays + 100,
            CreatedAt = createdAt,
            CreatedByAccountId = AdminId,
            ExpiresAt = createdAt.AddDays(ServiceTokenManager.MaxLifetimeDays + 100),
        });
        string jwt = EvosAuth.GenerateServiceToken(_dao.Find("from-a-longer-max"), ServiceApiKey, Now);

        ServiceTokenResult renewed = _tokens.Renew(jwt);

        Assert.Equal(Now.AddDays(ServiceTokenManager.MaxLifetimeDays), renewed.Token!.ExpiresAt);
    }

    [Fact]
    public void Renew_NotRenewable_IsRefusedAndTheTokenStays()
    {
        ServiceTokenResult created = Create(renewable: false);

        Assert.Equal(ServiceTokenError.NotRenewable, _tokens.Renew(created.Jwt!).Error);
        Assert.NotNull(_tokens.Authenticate(created.Jwt!));
    }

    [Fact]
    public void Renew_WithAJwtRenewedBefore_IsRefused()
    {
        ServiceTokenResult created = Create(renewable: true);
        ServiceTokenResult renewed = _tokens.Renew(created.Jwt!);

        Assert.Equal(ServiceTokenError.InvalidToken, _tokens.Renew(created.Jwt!).Error);
        Assert.NotNull(_tokens.Authenticate(renewed.Jwt!));
    }

    [Fact]
    public void Renew_RevokedOrExpiredToken_IsRefused()
    {
        ServiceTokenResult revoked = Create(renewable: true);
        _tokens.Revoke(revoked.Token!.Id, AdminId);
        ServiceTokenResult expired = Create(renewable: true, lifetimeDays: 1);
        _time.Advance(TimeSpan.FromDays(1));

        Assert.Equal(ServiceTokenError.InvalidToken, _tokens.Renew(revoked.Jwt!).Error);
        Assert.Equal(ServiceTokenError.InvalidToken, _tokens.Renew(expired.Jwt!).Error);
    }

    [Fact]
    public void Renew_RenewedByAnotherRequestMeanwhile_IsRefusedAndTheOtherRenewalStands()
    {
        InterleavingDao dao = new InterleavingDao(_dao);
        ServiceTokenManager tokens = new ServiceTokenManager(dao, _time, ServiceApiKey);
        ServiceTokenResult created = tokens.Create("site", null, [ServiceScope.Players], true, 7, null, AdminId);
        ServiceTokenResult? other = null;
        dao.BeforeRenew = () =>
        {
            dao.BeforeRenew = null;
            other = tokens.Renew(created.Jwt!);
        };

        ServiceTokenResult renewed = tokens.Renew(created.Jwt!);

        Assert.Equal(ServiceTokenError.Superseded, renewed.Error);
        Assert.True(other!.Succeeded);
        Assert.NotNull(tokens.Authenticate(other.Jwt!));
    }

    [Fact]
    public void Renew_RevokedByAnotherRequestMeanwhile_IsRefused()
    {
        InterleavingDao dao = new InterleavingDao(_dao);
        ServiceTokenManager tokens = new ServiceTokenManager(dao, _time, ServiceApiKey);
        ServiceTokenResult created = tokens.Create("site", null, [ServiceScope.Players], true, 7, null, AdminId);
        dao.BeforeRenew = () => tokens.Revoke(created.Token!.Id, AdminId);

        Assert.Equal(ServiceTokenError.Superseded, tokens.Renew(created.Jwt!).Error);
        Assert.Equal(ServiceTokenStatus.Revoked, tokens.GetTokens().Single().Status);
    }

    [Fact]
    public void Create_WithAWebhook_AnswersItsSecret()
    {
        ServiceTokenResult created = Create(webhookUrl: " HTTPS://Hooks.Example.COM:443/evos?key=receiver-secret ");

        Assert.True(created.Succeeded);
        Assert.Equal(WebhookUrl, created.Token!.WebhookUrl);
        Assert.Equal(WebhookUrl, _tokens.GetTokens().Single().WebhookUrl);
        ServiceTokenWebhook? webhook = _tokens.FindWebhook(created.Token.Id);
        Assert.NotNull(webhook);
        Assert.Equal(WebhookUrl, webhook.Url.AbsoluteUri);
        Assert.Equal(KeyOf(created.WebhookSecret), webhook.Key);
        Assert.NotNull(_tokens.Authenticate(created.Jwt!));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Create_WithoutAWebhook_HasNone(string? webhookUrl)
    {
        ServiceTokenResult created = Create(webhookUrl: webhookUrl);

        Assert.True(created.Succeeded);
        Assert.Null(created.Token!.WebhookUrl);
        Assert.Null(created.WebhookSecret);
        Assert.Null(_tokens.FindWebhook(created.Token.Id));
    }

    [Theory]
    [InlineData("http://hooks.example.com/evos")]
    [InlineData("https://user:password@hooks.example.com/evos")]
    [InlineData("not a url")]
    public void Create_WithAWebhookUrlNotAllowed_IsRefusedAndStoresNothing(string webhookUrl)
    {
        ServiceTokenResult created = Create(webhookUrl: webhookUrl);

        Assert.Equal(ServiceTokenError.InvalidRequest, created.Error);
        Assert.NotNull(created.Message);
        Assert.Null(created.Jwt);
        Assert.Empty(_tokens.GetTokens());
    }

    // A webhook signed for one token's receiver does not verify at another's
    [Fact]
    public void Create_TwoTokensWithTheSameWebhook_HaveSecretsOfTheirOwn()
    {
        ServiceTokenResult first = Create(webhookUrl: WebhookUrl);
        ServiceTokenResult second = Create(webhookUrl: WebhookUrl);

        Assert.NotEqual(KeyOf(first.WebhookSecret), KeyOf(second.WebhookSecret));
    }

    [Fact]
    public void SetWebhook_SetsItWithASecret()
    {
        ServiceTokenResult created = Create();
        _time.Advance(TimeSpan.FromMinutes(5));

        ServiceTokenResult set = _tokens.SetWebhook(created.Token!.Id, WebhookUrl, AdminId);

        Assert.True(set.Succeeded);
        Assert.Equal(WebhookUrl, set.Token!.WebhookUrl);
        Assert.Null(set.Jwt);
        Assert.Equal(KeyOf(set.WebhookSecret), _tokens.FindWebhook(created.Token.Id)!.Key);
        Assert.Equal(WebhookUrl, _tokens.GetTokens().Single().WebhookUrl);
        Assert.NotNull(_tokens.Authenticate(created.Jwt!));
    }

    [Theory]
    [InlineData(WebhookUrl)]
    [InlineData("https://other.example.com/evos")]
    public void SetWebhook_Again_GivesANewSecret(string webhookUrl)
    {
        ServiceTokenResult created = Create(webhookUrl: WebhookUrl);

        ServiceTokenResult set = _tokens.SetWebhook(created.Token!.Id, webhookUrl, AdminId);

        Assert.True(set.Succeeded);
        Assert.NotEqual(KeyOf(created.WebhookSecret), KeyOf(set.WebhookSecret));
        ServiceTokenWebhook webhook = _tokens.FindWebhook(created.Token.Id)!;
        Assert.Equal(webhookUrl, webhook.Url.AbsoluteUri);
        Assert.Equal(KeyOf(set.WebhookSecret), webhook.Key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void SetWebhook_Nothing_ClearsIt(string? webhookUrl)
    {
        ServiceTokenResult created = Create(webhookUrl: WebhookUrl);

        ServiceTokenResult cleared = _tokens.SetWebhook(created.Token!.Id, webhookUrl, AdminId);

        Assert.True(cleared.Succeeded);
        Assert.Null(cleared.Token!.WebhookUrl);
        Assert.Null(cleared.WebhookSecret);
        Assert.Null(_tokens.FindWebhook(created.Token.Id));
        Assert.Null(_dao.Find(created.Token.Id).WebhookSalt);
        Assert.True(_tokens.SetWebhook(created.Token.Id, webhookUrl, AdminId).Succeeded);
    }

    [Fact]
    public void SetWebhook_WhileTheServiceApiIsOff_OnlyClears()
    {
        ServiceTokenResult created = Create(webhookUrl: WebhookUrl);
        ServiceTokenManager tokens = ServiceApiOff();

        Assert.Equal(ServiceTokenError.InvalidRequest, tokens.SetWebhook(created.Token!.Id, WebhookUrl, AdminId).Error);
        Assert.Equal(WebhookUrl, _dao.Find(created.Token.Id).WebhookUrl);

        Assert.True(tokens.SetWebhook(created.Token.Id, null, AdminId).Succeeded);
        Assert.Null(_dao.Find(created.Token.Id).WebhookUrl);
    }

    [Fact]
    public void SetWebhook_UrlNotAllowed_IsRefusedAndTheWebhookStays()
    {
        ServiceTokenResult created = Create(webhookUrl: WebhookUrl);

        ServiceTokenResult set = _tokens.SetWebhook(created.Token!.Id, "http://hooks.example.com/evos", AdminId);

        Assert.Equal(ServiceTokenError.InvalidRequest, set.Error);
        Assert.NotNull(set.Message);
        Assert.Null(set.WebhookSecret);
        Assert.Equal(KeyOf(created.WebhookSecret), _tokens.FindWebhook(created.Token.Id)!.Key);
    }

    [Fact]
    public void SetWebhook_NoSuchToken_IsRefused()
    {
        Assert.Equal(ServiceTokenError.NotFound, _tokens.SetWebhook("no such token", WebhookUrl, AdminId).Error);
    }

    [Theory]
    [InlineData(WebhookUrl)]
    [InlineData(null)]
    public void SetWebhook_RevokedToken_IsRefused(string? webhookUrl)
    {
        ServiceTokenResult created = Create(webhookUrl: "https://hooks.example.com/before");
        _tokens.Revoke(created.Token!.Id, AdminId);

        ServiceTokenResult set = _tokens.SetWebhook(created.Token.Id, webhookUrl, AdminId);

        Assert.Equal(ServiceTokenError.AlreadyRevoked, set.Error);
        Assert.Null(set.WebhookSecret);
        Assert.Equal("https://hooks.example.com/before", _dao.Find(created.Token.Id).WebhookUrl);
    }

    [Fact]
    public void SetWebhook_RevokedByAnotherRequestMeanwhile_IsRefused()
    {
        InterleavingDao dao = new InterleavingDao(_dao);
        ServiceTokenManager tokens = new ServiceTokenManager(dao, _time, ServiceApiKey);
        ServiceTokenResult created = tokens.Create("site", null, [ServiceScope.Players], false, 7, null, AdminId);
        dao.BeforeSetWebhook = () => tokens.Revoke(created.Token!.Id, AdminId);

        ServiceTokenResult set = tokens.SetWebhook(created.Token!.Id, WebhookUrl, AdminId);

        Assert.Equal(ServiceTokenError.AlreadyRevoked, set.Error);
        Assert.Null(set.WebhookSecret);
        Assert.Null(_dao.Find(created.Token.Id).WebhookUrl);
    }

    // A renewal replaces the secret the JWT is signed with, not the webhook's
    [Fact]
    public void Renew_KeepsTheWebhookSecret()
    {
        ServiceTokenResult created = Create(renewable: true, webhookUrl: WebhookUrl);

        ServiceTokenResult renewed = _tokens.Renew(created.Jwt!);

        Assert.True(renewed.Succeeded);
        Assert.Null(renewed.WebhookSecret);
        Assert.Equal(WebhookUrl, renewed.Token!.WebhookUrl);
        Assert.Equal(KeyOf(created.WebhookSecret), _tokens.FindWebhook(created.Token!.Id)!.Key);
    }

    [Fact]
    public void FindWebhook_OnlyForAnActiveToken()
    {
        ServiceTokenResult revoked = Create(webhookUrl: WebhookUrl);
        _tokens.Revoke(revoked.Token!.Id, AdminId);
        ServiceTokenResult expired = Create(lifetimeDays: 1, webhookUrl: WebhookUrl);
        ServiceTokenResult active = Create(lifetimeDays: 2, webhookUrl: WebhookUrl);
        _time.Advance(TimeSpan.FromDays(1));

        Assert.Null(_tokens.FindWebhook(revoked.Token.Id));
        Assert.Null(_tokens.FindWebhook(expired.Token!.Id));
        Assert.NotNull(_tokens.FindWebhook(active.Token!.Id));
        Assert.Null(_tokens.FindWebhook("no such token"));
    }

    [Fact]
    public void FindWebhook_WhileTheServiceApiIsOff_IsNull()
    {
        ServiceTokenResult created = Create(webhookUrl: WebhookUrl);

        Assert.Null(ServiceApiOff().FindWebhook(created.Token!.Id));
    }

    // Changing ServiceApiKey changes every token's webhook secret, as it invalidates every JWT
    [Fact]
    public void FindWebhook_WithAnotherServiceApiKey_HasAnotherKey()
    {
        ServiceTokenResult created = Create(webhookUrl: WebhookUrl);
        ServiceTokenManager rotated = new ServiceTokenManager(_dao, _time, ServiceApiKey + " rotated");

        Assert.NotEqual(KeyOf(created.WebhookSecret), rotated.FindWebhook(created.Token!.Id)!.Key);
    }

    [Fact]
    public void FindWebhook_StoredUrlNotAllowed_IsNull()
    {
        ServiceTokenResult created = Create();
        _dao.SetWebhook(created.Token!.Id, "http://hooks.example.com/evos", "salt");

        Assert.Null(_tokens.FindWebhook(created.Token.Id));
    }

    // The path and query may carry a secret of the receiver's
    [Fact]
    public void Logs_TheWebhooksHostOnly()
    {
        using LogCapture logs = new LogCapture();

        ServiceTokenResult created = Create(webhookUrl: "https://hooks.example.com:8443/secret-path?key=receiver-secret");
        _tokens.SetWebhook(created.Token!.Id, "https://other.example.com/other-path?key=other-secret", AdminId);
        _dao.SetWebhook(created.Token.Id, "http://hooks.example.com/stored-path?key=stored-secret", "salt");
        _tokens.FindWebhook(created.Token.Id);

        List<string> messages = logs.Mentioning(created.Token.Id).Select(e => e.RenderedMessage!).ToList();
        Assert.Equal(3, messages.Count);
        Assert.Contains("hooks.example.com:8443", messages[0]);
        Assert.Contains("other.example.com", messages[1]);
        Assert.All(messages, message =>
        {
            Assert.DoesNotContain("path", message);
            Assert.DoesNotContain("secret", message);
            Assert.DoesNotContain(ServiceWebhooks.SecretPrefix, message);
        });
    }

    // Runs another request's work between a renewal's or a webhook change's check of the token and its write
    private sealed class InterleavingDao(ServiceTokenDao inner) : ServiceTokenDao
    {
        public Action? BeforeRenew;
        public Action? BeforeSetWebhook;

        public ServiceTokenDao.ServiceToken Find(string id) => inner.Find(id);

        public List<ServiceTokenDao.ServiceToken> FindAll() => inner.FindAll();

        public void Insert(ServiceTokenDao.ServiceToken token) => inner.Insert(token);

        public bool Revoke(string id, DateTime revokedAt, long revokedByAccountId) =>
            inner.Revoke(id, revokedAt, revokedByAccountId);

        public bool Renew(string id, string currentSecret, string newSecret, DateTime renewedAt, DateTime expiresAt)
        {
            BeforeRenew?.Invoke();
            return inner.Renew(id, currentSecret, newSecret, renewedAt, expiresAt);
        }

        public bool SetWebhook(string id, string url, string salt)
        {
            BeforeSetWebhook?.Invoke();
            return inner.SetWebhook(id, url, salt);
        }
    }
}
