using CentralServer;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.Constants.Enums;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;
using PendingShutdownType = CentralServer.CentralServer.PendingShutdownType;

namespace Tests;

/// <summary>
/// Tests for <see cref="LobbyShutdown"/>, each on an instance of its own over a <see cref="FakeSessionRegistry"/>, a
/// Moq game registry (the test lists its games and raises <see cref="IGameRegistry.OnGameUnregistered"/>) and a Moq
/// matchmaking manager, with host callbacks that record the steps of a stop. A test can hold back the stop that
/// <see cref="LobbyShutdown"/> queues for the thread pool, and run it when it chooses.
/// Joined to [Collection("ClientNotifierSeam")] because it switches the process-wide
/// <see cref="CustomGameManager.Enabled"/>, which the classes there that create custom games read.
/// </summary>
[Collection("ClientNotifierSeam")]
public class LobbyShutdownTest : EvosTest, IDisposable
{
    private static readonly string[] OneStop =
        ["directory server", "games", "app, after 1 shutdown notification(s)"];

    private readonly FakeSessionRegistry _sessions = new();
    private readonly Mock<IGameRegistry> _games = new();
    private readonly Mock<IMatchmakingManager> _matchmaking = new();
    private readonly List<Game> _listedGames = [];
    private readonly List<string> _stops = [];
    private readonly List<Action> _queuedWork = [];
    private readonly TaskCompletionSource _appStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly LobbyShutdown _shutdown;

    public LobbyShutdownTest(ITestOutputHelper output) : base(output)
    {
        _games.Setup(games => games.GetGames()).Returns(() => _listedGames.ToList());
        _games.Setup(games => games.StopAllGames()).Callback(() => _stops.Add("games"));
        _matchmaking.SetupProperty(matchmaking => matchmaking.Enabled, true);
        _shutdown = new LobbyShutdown(_sessions, _games.Object, _matchmaking.Object);
        _shutdown.SetHost(
            () => _stops.Add("directory server"),
            () =>
            {
                _stops.Add($"app, after {_sessions.ServerShutdownNotifications} shutdown notification(s)");
                _appStopped.TrySetResult();
            });
    }

    public new void Dispose()
    {
        CustomGameManager.Enabled = true;
        base.Dispose();
    }

    [Fact]
    public void WaitForGamesToEnd_PausesMatchmakingAndCustomGames_UntilCalledOff()
    {
        _listedGames.Add(GameIn(GameStatus.Started));

        _shutdown.Request(PendingShutdownType.WaitForGamesToEnd);
        Assert.False(_matchmaking.Object.Enabled);
        Assert.False(CustomGameManager.Enabled);

        _shutdown.Request(PendingShutdownType.None);
        Assert.True(_matchmaking.Object.Enabled);
        Assert.True(CustomGameManager.Enabled);
        Assert.Empty(_stops);
    }

    // Calling off another kind of shutdown does not resume a queue an admin paused
    [Fact]
    public void None_AfterWaitForPlayersToLeave_LeavesMatchmakingAlone()
    {
        _matchmaking.Object.Enabled = false;
        _sessions.StartSession(TestIds.Next());

        _shutdown.Request(PendingShutdownType.WaitForPlayersToLeave);
        _shutdown.Request(PendingShutdownType.None);

        Assert.False(_matchmaking.Object.Enabled);
        Assert.Empty(_stops);
    }

    [Fact]
    public void Now_StopsTheDirectoryServerTheGamesTheSessionsAndTheApp()
    {
        _shutdown.Request(PendingShutdownType.Now);

        Assert.Equal(OneStop, _stops);
        Assert.Equal(PendingShutdownType.Now, _shutdown.Pending);
    }

    // A step that fails is logged, and the stop goes on: nothing would retry it, the state being Now
    [Fact]
    public void Now_WhenStoppingTheGamesThrows_StillNotifiesAndStopsTheApp()
    {
        var failure = new InvalidOperationException("games");
        _games.Setup(games => games.StopAllGames()).Throws(failure);
        using LogCapture logs = new();

        _shutdown.Request(PendingShutdownType.Now);

        Assert.Equal(["directory server", "app, after 1 shutdown notification(s)"], _stops);
        Assert.Equal(PendingShutdownType.Now, _shutdown.Pending);
        Assert.Single(logs.Errors(), e => e.ExceptionObject == failure);
    }

    [Fact]
    public void Now_WhenStoppingTheDirectoryServerThrows_StillStopsTheRest()
    {
        var failure = new InvalidOperationException("directory server");
        _shutdown.SetHost(
            () => throw failure,
            () => _stops.Add($"app, after {_sessions.ServerShutdownNotifications} shutdown notification(s)"));
        using LogCapture logs = new();

        _shutdown.Request(PendingShutdownType.Now);

        Assert.Equal(["games", "app, after 1 shutdown notification(s)"], _stops);
        Assert.Single(logs.Errors(), e => e.ExceptionObject == failure);
    }

    // The session ends under the session lock, so the stop runs on the thread pool
    [Fact]
    public void WaitForPlayersToLeave_StopsWhenTheLastSessionEnds()
    {
        long[] players = TestIds.Next(2);
        _sessions.StartSession(players[0]);
        _sessions.StartSession(players[1]);
        _shutdown.Request(PendingShutdownType.WaitForPlayersToLeave);

        _sessions.EndSession(players[0]);
        Assert.Empty(_stops);

        _sessions.EndSession(players[1]);
        Assert.True(_appStopped.Task.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(OneStop, _stops);
    }

    // The stop queued when the last session ended finds the shutdown called off by the time it runs
    [Fact]
    public void WaitForPlayersToLeave_CalledOffBeforeTheStopRuns_DoesNotStop()
    {
        HoldQueuedWork();
        long player = TestIds.Next();
        _sessions.StartSession(player);
        _shutdown.Request(PendingShutdownType.WaitForPlayersToLeave);
        _sessions.EndSession(player);

        _shutdown.Request(PendingShutdownType.None);
        RunQueuedWork();

        Assert.Empty(_stops);
        Assert.Equal(PendingShutdownType.None, _shutdown.Pending);
    }

    // The stop queued when the last session ended finds a player online by the time it runs, and the server stops
    // when that player leaves
    [Fact]
    public void WaitForPlayersToLeave_PlayerBackBeforeTheStopRuns_DoesNotStop()
    {
        HoldQueuedWork();
        long[] players = TestIds.Next(2);
        _sessions.StartSession(players[0]);
        _shutdown.Request(PendingShutdownType.WaitForPlayersToLeave);
        _sessions.EndSession(players[0]);

        _sessions.StartSession(players[1]);
        RunQueuedWork();
        Assert.Empty(_stops);
        Assert.Equal(PendingShutdownType.WaitForPlayersToLeave, _shutdown.Pending);

        _sessions.EndSession(players[1]);
        RunQueuedWork();
        Assert.Equal(OneStop, _stops);
    }

    [Fact]
    public void WaitForGamesToEnd_StopsWhenTheLastRunningGameEnds()
    {
        Game first = GameIn(GameStatus.Started);
        Game second = GameIn(GameStatus.Started);
        _listedGames.AddRange([first, second]);
        _shutdown.Request(PendingShutdownType.WaitForGamesToEnd);

        _listedGames.Remove(first);
        _games.Raise(games => games.OnGameUnregistered += null);
        Assert.Empty(_stops);

        _listedGames.Remove(second);
        _games.Raise(games => games.OnGameUnregistered += null);
        Assert.Equal(OneStop, _stops);
    }

    // A custom game still in its lobby, or one already stopped, does not hold the server up
    [Fact]
    public void WaitForGamesToEnd_GamesNotRunning_DoNotCount()
    {
        Game running = GameIn(GameStatus.Started);
        _listedGames.AddRange([running, GameIn(GameStatus.Assembling), GameIn(GameStatus.Stopped)]);
        _shutdown.Request(PendingShutdownType.WaitForGamesToEnd);
        Assert.Empty(_stops);

        _listedGames.Remove(running);
        _games.Raise(games => games.OnGameUnregistered += null);

        Assert.Equal(OneStop, _stops);
    }

    // An operator asking to wait for what is already true means "stop"
    [Fact]
    public void WaitForPlayersToLeave_NobodyOnline_StopsAtOnce()
    {
        _shutdown.Request(PendingShutdownType.WaitForPlayersToLeave);

        Assert.Equal(OneStop, _stops);
        Assert.Equal(PendingShutdownType.Now, _shutdown.Pending);
    }

    [Fact]
    public void WaitForGamesToEnd_NoGameRunning_StopsAtOnce()
    {
        bool? pausedWhenChecked = null;
        _games.Setup(games => games.GetGames()).Returns(() =>
        {
            pausedWhenChecked ??= !_matchmaking.Object.Enabled && !CustomGameManager.Enabled;
            return _listedGames.ToList();
        });

        _shutdown.Request(PendingShutdownType.WaitForGamesToEnd);

        Assert.Equal(OneStop, _stops);
        Assert.Equal(PendingShutdownType.Now, _shutdown.Pending);
        Assert.True(pausedWhenChecked);
    }

    [Fact]
    public void WaitForGamesToEnd_OnlyGamesNotRunning_StopsAtOnce()
    {
        _listedGames.AddRange([GameIn(GameStatus.Assembling), GameIn(GameStatus.Stopped)]);

        _shutdown.Request(PendingShutdownType.WaitForGamesToEnd);

        Assert.Equal(OneStop, _stops);
    }

    // Stopping the games unregisters them, which must not start the stop again
    [Fact]
    public void Now_FromWaitForGamesToEnd_StopsOnce()
    {
        _listedGames.Add(GameIn(GameStatus.Started));
        _games.Setup(games => games.StopAllGames()).Callback(() =>
        {
            _stops.Add("games");
            if (_listedGames.Count > 0)
            {
                _listedGames.Clear();
                _games.Raise(games => games.OnGameUnregistered += null);
            }
        });
        _shutdown.Request(PendingShutdownType.WaitForGamesToEnd);

        _shutdown.Request(PendingShutdownType.Now);

        Assert.Equal(OneStop, _stops);
    }

    // Keeps what the shutdown queues for the thread pool until RunQueuedWork
    private void HoldQueuedWork() =>
        _shutdown.RunLater = action =>
        {
            _queuedWork.Add(action);
            return Task.CompletedTask;
        };

    private void RunQueuedWork()
    {
        Action[] queued = [.. _queuedWork];
        _queuedWork.Clear();
        foreach (Action action in queued)
        {
            action();
        }
    }

    private static Game GameIn(GameStatus status) => new StatusGame(status);

    private sealed class StatusGame : PvpGame
    {
        public StatusGame(GameStatus status) : base(null)
        {
            GameInfo = TestGames.PvpGameInfo(status);
        }
    }
}
