using CentralServer.ApiServer;
using EvoS.DirectoryServer;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// Tests for <see cref="ServiceTokenManager"/>, each on an instance of its own over an in-memory token store and a fake
/// clock, which the JWTs are checked against too.
/// </summary>
public class ServiceTokenManagerTest
{
    private const long AdminId = 7;

    private readonly ServiceTokenDao _dao = DB.CreateInMemory().ServiceTokenDao;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly ServiceTokenManager _tokens;

    public ServiceTokenManagerTest()
    {
        _tokens = new ServiceTokenManager(_dao, _time);
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private ServiceTokenResult Create(bool renewable = false, int? lifetimeDays = 7) =>
        _tokens.Create("tournament site", "brackets", [ServiceScope.Players], renewable, lifetimeDays, AdminId);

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
            renewable: true, lifetimeDays: 7, AdminId);

        Assert.True(created.Succeeded);
        ServiceTokenInfo token = created.Token!;
        Assert.Equal("tournament site", token.Name);
        Assert.Equal("brackets", token.Description);
        Assert.Equal([ServiceScope.LobbyStatus, ServiceScope.Players], token.Scopes);
        Assert.True(token.Renewable);
        Assert.Equal(7, token.LifetimeDays);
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
        ServiceTokenResult created = _tokens.Create(name, null, scopes, false, lifetimeDays, AdminId);

        Assert.Equal(ServiceTokenError.InvalidRequest, created.Error);
        Assert.NotNull(created.Message);
        Assert.Null(created.Jwt);
        Assert.Empty(_tokens.GetTokens());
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
        ServiceTokenResult elsewhere = new ServiceTokenManager(DB.CreateInMemory().ServiceTokenDao, _time).Create(
            "elsewhere", null, [ServiceScope.Players], false, 7, AdminId);

        Assert.Null(_tokens.Authenticate(elsewhere.Jwt!));
    }

    [Fact]
    public void Authenticate_SignedWithAnotherSecret_IsRefused()
    {
        ServiceTokenResult created = Create();
        ServiceTokenDao.ServiceToken token = _dao.Find(created.Token!.Id);
        token.Secret = "another secret, as long as a real one would be, so that the key is long enough for HS512";
        string forged = EvosAuth.GenerateServiceToken(token, Now);

        Assert.Null(_tokens.Authenticate(forged));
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
        string jwt = EvosAuth.GenerateServiceToken(_dao.Find("from-a-longer-max"), Now);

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
        ServiceTokenManager tokens = new ServiceTokenManager(dao, _time);
        ServiceTokenResult created = tokens.Create("site", null, [ServiceScope.Players], true, 7, AdminId);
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
        ServiceTokenManager tokens = new ServiceTokenManager(dao, _time);
        ServiceTokenResult created = tokens.Create("site", null, [ServiceScope.Players], true, 7, AdminId);
        dao.BeforeRenew = () => tokens.Revoke(created.Token!.Id, AdminId);

        Assert.Equal(ServiceTokenError.Superseded, tokens.Renew(created.Jwt!).Error);
        Assert.Equal(ServiceTokenStatus.Revoked, tokens.GetTokens().Single().Status);
    }

    // Runs another request's work between a renewal's check of the token and its write
    private sealed class InterleavingDao(ServiceTokenDao inner) : ServiceTokenDao
    {
        public Action? BeforeRenew;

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
    }
}
