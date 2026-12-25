using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.SoloGames;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="GameFactory"/>, with a registry and services of the test's own and a server pool that hands out
/// a server connection with no socket.
/// </summary>
public class GameFactoryTest : EvosTest
{
    private readonly DB _db = DB.CreateInMemory();
    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingClientNotifier _notifier = new();
    private readonly Mock<IServerPool> _servers = new();
    private readonly IGameRegistry _games;
    private readonly IGameFactory _factory;

    public GameFactoryTest(ITestOutputHelper output) : base(output)
    {
        _games = new GameManager(_servers.Object);
        _factory = new GameFactory(
            _servers.Object, _sessions, _notifier, _games, Mock.Of<IQueuePenaltyManager>(),
            Mock.Of<IQueuePriorityManager>(), _db.AccountDao, _db.MatchHistoryDao, new StubGameReports(),
            TimeProvider.System);
    }

    private BridgeServerProtocol Server() =>
        new(_servers.Object, _sessions, Mock.Of<IGameServerKeys>()) { ProcessCode = $"test-{Guid.NewGuid()}" };

    [Fact]
    public void PvpGame_OnAFreeServer_Registered()
    {
        BridgeServerProtocol server = Server();
        _servers.Setup(servers => servers.GetServer(false)).Returns(server);

        PvpGame game = _factory.CreatePvpGame();

        Assert.Same(server, game.Server);
        Assert.Same(game, Assert.Single(_games.GetGames()));
    }

    [Fact]
    public void PvpGame_NoFreeServer_Null()
    {
        Assert.Null(_factory.CreatePvpGame());
        Assert.Empty(_games.GetGames());
    }

    // The server still has a game: the new one is given up
    [Fact]
    public void PvpGame_ServerOfAnotherGame_Null()
    {
        _servers.Setup(servers => servers.GetServer(false)).Returns(Server());
        PvpGame first = _factory.CreatePvpGame();

        Assert.Null(_factory.CreatePvpGame());

        Assert.Same(first, Assert.Single(_games.GetGames()));
    }

    // The player is told of the game, through the services the factory was given
    [Fact]
    public void SoloGame_AssignsThePlayer()
    {
        long accountId = TestIds.Next();
        RecordingClientConnection conn = _sessions.StartSession(accountId);
        Game? joined = null;
        conn.JoinGameHook = game => joined = game;
        BridgeServerProtocol server = Server();

        SoloGame game = _factory.CreateSoloGame(
            accountId, server, GameType.Practice, Maps.VR_Practice, SoloSubTypes.Practice,
            new LobbyServerPlayerInfo { AccountId = accountId, PlayerId = 1, TeamId = Team.TeamA });

        Assert.Empty(_games.GetGames());
        Assert.Equal((server.ProcessCode, GameType.Practice), (game.ProcessCode, game.GameInfo.GameConfig.GameType));

        game.Start();

        Assert.Same(game, joined);
        (long to, var message) = Assert.Single(_notifier.Sent, sent => sent.Message is GameAssignmentNotification);
        Assert.Equal(accountId, to);
        Assert.Equal(server.ProcessCode, ((GameAssignmentNotification)message).GameInfo.GameServerProcessCode);
    }
}
