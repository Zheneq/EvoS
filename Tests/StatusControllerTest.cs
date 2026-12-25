using CentralServer.ApiServer;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.TrustWar;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for the status handlers, called directly with services of the test's own: two players online in a
/// <see cref="FakeSessionRegistry"/>, in one group of a real <see cref="GroupManager"/> over it, and no servers, games
/// or queues.
/// </summary>
public class StatusControllerTest : EvosTest
{
    private readonly FakeSessionRegistry _sessions = new();
    private readonly AccountDao _accounts = DB.CreateInMemory().AccountDao;
    private readonly IGroupRegistry _groups;
    private readonly IServerPool _servers = Mock.Of<IServerPool>(pool => pool.GetServers() == new List<BridgeServerProtocol>());
    private readonly IGameRegistry _games = Mock.Of<IGameRegistry>(games => games.GetGames() == new List<Game>());
    private readonly IMatchmakingManager _matchmaking =
        Mock.Of<IMatchmakingManager>(matchmaking => matchmaking.GetQueues() == new List<MatchmakingQueue>());
    private readonly long[] _players = TestIds.Next(2);

    public StatusControllerTest(ITestOutputHelper output) : base(output)
    {
        _groups = new GroupManager(_sessions, new RecordingClientNotifier(), _accounts, TimeProvider.System);
        foreach (long accountId in _players)
        {
            _accounts.CreateAccount(TestAccountHelper.MakeAccount(accountId, $"status{accountId}", 1500, 0, "elo"));
            _sessions.StartSession(accountId);
        }
        _groups.JoinGroup(_groups.GetGroupID(_players[0]), _players[1]);
    }

    [Fact]
    public void GetStatus_ListsOnlinePlayersAndTheirGroup()
    {
        IResult result = StatusController.GetStatus(_servers, _games, _sessions, _groups, _matchmaking, _accounts);

        StatusController.Status status = Assert.IsType<JsonHttpResult<StatusController.Status>>(result).Value;
        Assert.Equal(_players, status.players.Select(p => p.accountId).Order());
        Assert.Equal(_players.Select(id => $"status{id}#{id}"), status.players.OrderBy(p => p.accountId).Select(p => p.handle));
        Assert.All(status.players, player => Assert.NotEqual("Offline", player.status));
        StatusController.Group group = Assert.Single(status.groups);
        Assert.Equal(_players, group.accountIds.Order());
        Assert.Empty(status.queues);
        Assert.Empty(status.servers);
        Assert.Empty(status.games);
    }

    // The public status shows every online player in a group of their own
    [Fact]
    public void GetSimpleStatus_ListsOnlinePlayersEachInAGroup()
    {
        TrustWarManager trustWar = new(
            _accounts, DB.CreateInMemory().MiscDao, _sessions, new RecordingClientNotifier());

        IResult result = StatusController.GetSimpleStatus(
            _servers, _games, _sessions, _matchmaking, trustWar, _accounts);

        StatusController.Status status = Assert.IsType<JsonHttpResult<StatusController.Status>>(result).Value;
        Assert.Equal(_players, status.players.Select(p => p.accountId).Order());
        Assert.All(status.players, player => Assert.NotEqual("Offline", player.status));
        Assert.Equal(_players, status.groups.Select(g => g.groupId).Order());
        Assert.Empty(status.servers);
        Assert.Empty(status.games);
    }
}
