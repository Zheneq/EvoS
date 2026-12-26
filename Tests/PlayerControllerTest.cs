using System.Security.Claims;
using CentralServer.ApiServer;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for the admin handlers that look players up, make them VIP and issue registration codes, called directly
/// over DAOs of the test's own.
/// </summary>
public class PlayerControllerTest : EvosTest
{
    private readonly DB _db = DB.CreateInMemory();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeSessionRegistry _sessions = new();
    private readonly long[] _players = TestIds.Next(2);
    private readonly ClaimsPrincipal _admin = new(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, "admin#1"), new Claim(ClaimTypes.NameIdentifier, "1")]));

    public PlayerControllerTest(ITestOutputHelper output) : base(output)
    {
        foreach ((long accountId, string name) in _players.Zip(["findme", "findmetoo"]))
        {
            _db.AccountDao.CreateAccount(TestAccountHelper.MakeAccount(accountId, name, 1500, 0, "elo"));
            _db.LoginDao.Save(new LoginDao.LoginEntry { AccountId = accountId, Username = name, Salt = "", Hash = "" });
        }
    }

    private long[] Find(string query)
    {
        IResult result = PlayerController.FindUser(query, _db.LoginDao, _db.AccountDao, _sessions);
        return result is JsonHttpResult<PlayerController.SearchResults> found
            ? found.Value.players.Select(player => player.accountId).Order().ToArray()
            : [];
    }

    // The whole name finds that player only, a part of it everyone whose name has it; the tag is ignored
    [Fact]
    public void FindUser_ByNameOrPartOfIt()
    {
        Assert.Equal([_players[0]], Find("FindMe"));
        Assert.Equal([_players[1]], Find("findmetoo#123"));
        Assert.Equal(_players, Find("find"));
        Assert.Empty(Find("nobody"));
    }

    [Fact]
    public void GetUsers_LeavesOutTheUnknown()
    {
        IResult result = PlayerController.GetUsers(
            new PlayerController.BatchUserRequest { accountIds = [_players[0], TestIds.Next()] }, _db.AccountDao, _sessions);

        var found = Assert.IsType<JsonHttpResult<PlayerController.SearchResults>>(result).Value;
        Assert.Equal(_players[0], Assert.Single(found.players).accountId);
    }

    [Fact]
    public void IssueRegistrationCode_StoredWithTheTime_RefusedForATakenName()
    {
        IResult issued = Issue("newplayer");

        string code = Assert.IsType<Ok<RegistrationController.RegistrationCodeResponseModel>>(issued).Value!.code;
        RegistrationCodeDao.RegistrationCodeEntry entry = _db.RegistrationCodeDao.Find(code);
        Assert.Equal(("newplayer", 1L, _time.GetUtcNow().UtcDateTime), (entry.IssuedTo, entry.IssuedBy, entry.IssuedAt));
        Assert.IsType<Conflict<ApiServer.ErrorResponseModel>>(Issue("findme"));
    }

    private IResult Issue(string name) => RegistrationController.IssueRegistrationCode(
        new RegistrationController.RegistrationCodeRequestModel { issueFor = name },
        _admin, _db.LoginDao, _db.RegistrationCodeDao, _time);

    [Fact]
    public void SetVip_GrantedAndRevoked()
    {
        Assert.IsType<Ok>(SetVip(_players[0], true));
        Assert.True(_db.AccountDao.GetAccount(_players[0]).AccountComponent.IsVip());

        Assert.IsType<Ok>(SetVip(_players[0], false));
        Assert.False(_db.AccountDao.GetAccount(_players[0]).AccountComponent.IsVip());

        Assert.IsType<NotFound>(SetVip(TestIds.Next(), true));
    }

    private IResult SetVip(long accountId, bool isVip) => PlayerController.SetVip(
        new PlayerController.VipInfo { accountId = accountId, isVip = isVip }, _admin, _db.AccountDao);
}
