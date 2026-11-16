using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Network.Static;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="GameManager"/>'s metrics, on a registry of its own. The only test class that collects the
/// process-wide games gauge (doc 11).
/// </summary>
public class GameManagerTest(ITestOutputHelper output) : EvosTest(output)
{
    [Fact]
    public void CollectMetrics_CountsRunningGamesPerSubTypeAndInTotal()
    {
        IGameRegistry games = new GameManager(Mock.Of<IServerPool>(), Mock.Of<IQueuePenaltyManager>());
        string subType = $"Test{Guid.NewGuid():N}@SubType";
        Game game = new RunningGame(subType);
        games.RegisterGame(game.ProcessCode, game);

        Exception? error = Record.Exception(((GameManager)games).CollectMetrics);

        Assert.Null(error);
        Assert.Equal(1, GameManager.GameNum.WithLabels(GameType.PvP.ToString(), subType).Value);
        Assert.Equal(1, GameManager.GameNum.WithLabels("Total", "").Value);
    }

    private sealed class RunningGame : PvpGame
    {
        public RunningGame(string subType) : base(null)
        {
            GameInfo = TestGames.PvpGameInfo(GameStatus.Started);
            GameInfo.GameConfig.SubTypes = [new GameSubType { LocalizedName = subType }];
            GameInfo.GameConfig.InstanceSubTypeBit = 1;
        }
    }
}
