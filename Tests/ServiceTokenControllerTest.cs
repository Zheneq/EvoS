using System.Security.Claims;
using CentralServer.ApiServer;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using static CentralServer.ApiServer.ServiceTokenController;

namespace Tests;

/// <summary>
/// Tests for the admin API's service token handlers, called directly with a <see cref="ServiceTokenManager"/> of the
/// test's own. What the manager does is <see cref="ServiceTokenManagerTest"/>'s; these test what the API takes and
/// answers.
/// </summary>
public class ServiceTokenControllerTest
{
    private static readonly long AdminId = TestIds.Next();
    private static readonly long OtherAdminId = TestIds.Next();

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly AccountDao _accounts;
    private readonly ServiceTokenManager _tokens;

    public ServiceTokenControllerTest()
    {
        DB db = DB.CreateInMemory();
        _accounts = db.AccountDao;
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(AdminId, "admin", 1500, 0, ""));
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(OtherAdminId, "other", 1500, 0, ""));
        _tokens = new ServiceTokenManager(db.ServiceTokenDao, _time);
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

    private static T Answered<T>(IResult result) => Assert.IsType<Ok<T>>(result).Value!;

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
        Assert.Equal(["LobbyStatus", "Players"], response.scopes);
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
    }
}
