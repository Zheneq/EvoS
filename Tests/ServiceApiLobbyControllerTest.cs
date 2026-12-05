using CentralServer.ApiServer;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Tests.Lib;
using Xunit.Abstractions;
using static CentralServer.ApiServer.ServiceApiLobbyController;

namespace Tests;

/// <summary>
/// Tests for the service API's player lookups, called directly with in-memory DAOs and a
/// <see cref="FakeSessionRegistry"/>: two players, one of them online. Which tokens get to them is
/// <see cref="ServiceApiServerTest"/>'s.
/// </summary>
public class ServiceApiLobbyControllerTest : EvosTest
{
    private readonly long _online = TestIds.Next();
    private readonly long _offline = TestIds.Next();
    private readonly LoginDao _logins;
    private readonly AccountDao _accounts;
    private readonly FakeSessionRegistry _sessions = new();

    public ServiceApiLobbyControllerTest(ITestOutputHelper output) : base(output)
    {
        DB db = DB.CreateInMemory();
        _logins = db.LoginDao;
        _accounts = db.AccountDao;
        foreach (long accountId in new[] { _online, _offline })
        {
            string username = $"lookup{accountId}";
            _accounts.CreateAccount(TestAccountHelper.MakeAccount(accountId, username, 1500, 0, ""));
            _logins.Save(new LoginDao.LoginEntry { AccountId = accountId, Username = username, Salt = "", Hash = "" });
        }
        _sessions.StartSession(_online);
    }

    private static string Handle(long accountId) => $"lookup{accountId}#{accountId}";

    private static StatusController.Player Answered(IResult result) =>
        Assert.IsType<Ok<StatusController.Player>>(result).Value;

    private static void Refused<TResult>(IResult result, string error)
        where TResult : IValueHttpResult<ServiceApiErrorModel>
    {
        Assert.Equal(error, Assert.IsType<TResult>(result).Value!.error);
    }

    [Fact]
    public void GetPlayer_AsThePublicStatusShowsThem()
    {
        StatusController.Player online = Answered(GetPlayer(_online, _accounts, _sessions));
        StatusController.Player offline = Answered(GetPlayer(_offline, _accounts, _sessions));

        Assert.Equal(_online, online.accountId);
        Assert.Equal(Handle(_online), online.handle);
        Assert.NotEqual("Offline", online.status);
        Assert.Equal("Offline", offline.status);
    }

    [Fact]
    public void GetPlayer_NoSuchPlayer_NotFound()
    {
        Refused<NotFound<ServiceApiErrorModel>>(GetPlayer(TestIds.Next(), _accounts, _sessions), "NotFound");
    }

    // By the user name, whatever its case and whatever number follows it
    [Theory]
    [InlineData("lookup{0}#{0}")]
    [InlineData("lookup{0}")]
    [InlineData("LOOKUP{0}#{0}")]
    [InlineData("lookup{0}#1")]
    public void GetPlayerByHandle_ByTheUserName(string handle)
    {
        IResult result = GetPlayerByHandle(string.Format(handle, _offline), _logins, _accounts, _sessions);

        Assert.Equal(_offline, Answered(result).accountId);
    }

    [Theory]
    [InlineData("nosuchplayer#123")]
    [InlineData("")]
    [InlineData("#{0}")]
    public void GetPlayerByHandle_NoSuchPlayer_NotFound(string handle)
    {
        IResult result = GetPlayerByHandle(string.Format(handle, _offline), _logins, _accounts, _sessions);

        Refused<NotFound<ServiceApiErrorModel>>(result, "NotFound");
    }

    [Fact]
    public void GetPlayers_InTheOrderAskedEachOnceWithoutUnknownIds()
    {
        IResult result = GetPlayers(
            new PlayerBatchRequest { accountIds = [_offline, TestIds.Next(), _online, _offline] }, _accounts, _sessions);

        PlayersResponse response = Assert.IsType<Ok<PlayersResponse>>(result).Value!;
        Assert.Equal([_offline, _online], response.players.Select(p => p.accountId));
    }

    [Fact]
    public void GetPlayers_NoneKnown_Empty()
    {
        IResult result = GetPlayers(new PlayerBatchRequest { accountIds = [TestIds.Next()] }, _accounts, _sessions);

        Assert.Empty(Assert.IsType<Ok<PlayersResponse>>(result).Value!.players);
    }

    [Fact]
    public void GetPlayers_UpToTheMostABatchTakes()
    {
        List<long> accountIds = [_online, ..TestIds.Next(MaxBatchSize - 1)];

        IResult result = GetPlayers(new PlayerBatchRequest { accountIds = accountIds }, _accounts, _sessions);

        Assert.Equal([_online], Assert.IsType<Ok<PlayersResponse>>(result).Value!.players.Select(p => p.accountId));
    }

    public static TheoryData<List<long>?> BadBatches => new()
    {
        null,
        new List<long>(),
        TestIds.Next(MaxBatchSize + 1).ToList(),
    };

    [Theory]
    [MemberData(nameof(BadBatches))]
    public void GetPlayers_NoIdsOrTooMany_BadRequest(List<long>? accountIds)
    {
        IResult result = GetPlayers(new PlayerBatchRequest { accountIds = accountIds }, _accounts, _sessions);

        Refused<BadRequest<ServiceApiErrorModel>>(result, "InvalidRequest");
    }
}
