using CentralServer.LobbyServer.Gamemode;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="MatchFinalizer"/> on a <see cref="FakeFinalizationHost"/>, which records the steps of the end
/// of the game in order, the players' messages among them. The waits are on a fake clock that only a test advances;
/// the match history and the Elo update are mocks that record their steps, the reports a stand-in. The summaries name
/// no players, so the history is given no entries. <see cref="GameEndedTest"/> runs the finalizer in a real game, with
/// the real Elo update, penalty manager and match history.
/// </summary>
public class MatchFinalizerTest : EvosTest
{
    private const string Results = nameof(MatchResultsNotification);

    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(1);

    // Accolades need more of a summary than these tests give
    private static readonly FinalizationPolicy Pvp = FinalizationPolicy.Pvp with { ProcessAccolades = false };

    private static readonly FinalizationPolicy NoGGWindow = Pvp with { HasGGWindow = false };

    private readonly FakeFinalizationHost _game = new();
    private readonly EndTime _time = new();
    private readonly Mock<MatchHistoryDao> _history = new();
    private readonly Mock<IMatchmakingManager> _matchmaking = new();
    private readonly StubGameReports _reports = new();

    public MatchFinalizerTest(ITestOutputHelper output) : base(output)
    {
        _game.AddClient(1);
        _game.AddClient(2);
        _history
            .Setup(history => history.Save(It.IsAny<ICollection<MatchHistoryDao.MatchEntry>>()))
            .Callback(() => _game.Step("history"));
        SetUpEloUpdate().Callback(() => _game.Step("elo"));
        _reports.OnSend = () => _game.Step("reports");
    }

    // Fake time that counts the waits the end of the game starts: the GG window (if the game has one and a summary),
    // then the shutdown wait. When the count goes up, the end of the game is waiting.
    private sealed class EndTime() : FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero))
    {
        private int _waits;

        public int Waits => Volatile.Read(ref _waits);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ITimer timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref _waits);
            return timer;
        }
    }

    public enum ReportOutcome
    {
        NeverFinishes,
        Fails,
        Throws,
    }

    private MatchFinalizer Finalizer(FinalizationPolicy? policy = null) =>
        new(_game, policy ?? Pvp, _history.Object, _matchmaking.Object, _reports, _time);

    private Moq.Language.Flow.ISetup<IMatchmakingManager> SetUpEloUpdate() =>
        _matchmaking.Setup(matchmaking => matchmaking.OnGameEnded(
            It.IsAny<LobbyGameInfo>(),
            It.IsAny<LobbyGameSummary>(),
            It.IsAny<GameSubType>(),
            It.IsAny<List<MatchPlayerData>>(),
            It.IsAny<SubTypeSnapshot>()));

    private static LobbyGameSummary Summary(GameResult result) => new() { GameResult = result };

    private static void WaitFor(Func<bool> condition, Func<string> describe)
    {
        Assert.True(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(5)), describe());
    }

    // The end of the game carries on after a wait on another thread
    private void WaitForSteps(int count) =>
        WaitFor(() => _game.Steps.Count >= count, () => $"Steps so far: {string.Join(", ", _game.Steps)}");

    // Waits until the end of the game has started its nth wait
    private void WaitForWait(int number) =>
        WaitFor(() => _time.Waits >= number, () => $"Waits so far: {_time.Waits}");

    // Lets the shutdown wait, the game's nth, pass up to its last tick, and then the tick
    private void PassShutdownWait(int number)
    {
        WaitForWait(number);
        _time.Advance(LobbyConfiguration.GetServerShutdownTime() - Tick);
        Assert.DoesNotContain("terminate", _game.Steps);
        _time.Advance(Tick);
        WaitFor(() => _game.Steps.Contains("terminate"), () => $"Steps so far: {string.Join(", ", _game.Steps)}");
    }

    // With no GG window the results go out at once, before the history save and the Elo update. The reports start after
    // the pardons and nothing waits for them. After the shutdown wait the players get the stopped game and the game
    // server is shut down.
    [Fact]
    public void End_NoGGWindow_ResultsFirst()
    {
        Finalizer(NoGGWindow).End(Summary(GameResult.TeamAWon));

        Assert.Equal([Results, Results, "history", "elo", "event", "pardon", "reports"], _game.Steps);

        PassShutdownWait(1);

        Assert.Equal(
            [Results, Results, "history", "elo", "event", "pardon", "reports", "game info", "terminate"],
            _game.Steps);
    }

    // The results wait for the GG window, counted from the end, not for the history save or the Elo update. The shutdown
    // wait starts after them.
    [Fact]
    public void End_GGWindow_ResultsWhenItCloses()
    {
        Finalizer().End(Summary(GameResult.TeamAWon));

        Assert.Equal(["history", "elo", "event", "pardon", "reports"], _game.Steps);

        WaitForWait(1);
        _time.Advance(LobbyConfiguration.GetServerGGTime() - Tick);
        Assert.DoesNotContain(Results, _game.Steps);
        _time.Advance(Tick);
        WaitForSteps(7);

        Assert.Equal(["history", "elo", "event", "pardon", "reports", Results, Results], _game.Steps);

        PassShutdownWait(2);

        Assert.Equal(
            ["history", "elo", "event", "pardon", "reports", Results, Results, "game info", "terminate"],
            _game.Steps);
    }

    // When the event is raised, the game has its summary and result, and it is not Stopped yet
    [Fact]
    public void End_EventRaisedWithTheSummary_BeforeStopped()
    {
        LobbyGameSummary summary = Summary(GameResult.TeamAWon);
        List<(LobbyGameSummary? Summary, GameResult Result, GameStatus Status)> seen = [];
        _game.OnGameFinished = () => seen.Add((_game.GameSummary, _game.GameInfo!.GameResult, _game.GameInfo.GameStatus));

        Finalizer().End(summary);

        Assert.Equal([(summary, GameResult.TeamAWon, GameStatus.Started)], seen);
        Assert.Equal(GameStatus.Stopped, _game.GameInfo!.GameStatus);
    }

    // A player who leaves soon after the end is blocked until 8 s after it (QueuePenaltyManager), however long the
    // history save and the Elo update take
    [Fact]
    public void End_StopTimeCountedFromTheEnd()
    {
        DateTime end = _time.GetUtcNow().UtcDateTime;
        SetUpEloUpdate().Callback(() => _time.Advance(TimeSpan.FromSeconds(3)));

        Finalizer().End(Summary(GameResult.TeamAWon));

        Assert.Equal(end.AddSeconds(8), _game.StopTime);
    }

    // A game that ends with no winner gives the players who were not to blame their queue priority back
    [Theory]
    [InlineData(GameResult.TieGame, true)]
    [InlineData(GameResult.NoResult, true)]
    [InlineData(GameResult.TeamAWon, false)]
    public void End_QueuePriorityOnlyWithNoWinner(GameResult result, bool granted)
    {
        Finalizer().End(Summary(result));

        Assert.Equal(granted, _game.Steps.Contains("queue priority"));
    }

    // A summary with no result is not saved to the match history; the Elo update still gets it
    [Fact]
    public void End_NoResult_NotSavedToTheHistory()
    {
        Finalizer().End(Summary(GameResult.NoResult));

        Assert.Equal(["queue priority", "elo", "event", "pardon", "reports"], _game.Steps);
    }

    [Fact]
    public void End_SkipEloUpdate_NoEloUpdate()
    {
        _game.SkipEloUpdate = true;

        Finalizer().End(Summary(GameResult.TeamAWon));

        Assert.Equal(["history", "event", "pardon", "reports"], _game.Steps);
    }

    // The Elo update takes its config from the sub types the game's match was made with
    [Fact]
    public void End_EloUpdateGetsTheGamesSnapshot()
    {
        _game.SubTypeSnapshot = TestSubTypeFiles.Catalog().Get(GameType.PvP);

        Finalizer().End(Summary(GameResult.TeamAWon));

        _matchmaking.Verify(matchmaking => matchmaking.OnGameEnded(
            _game.GameInfo, It.IsAny<LobbyGameSummary>(), _game.GameSubType, It.IsAny<List<MatchPlayerData>>(),
            _game.SubTypeSnapshot));
    }

    // The game server is lost: the game ends as a tie with no summary, which is not saved to the history nor reported.
    // The players get no results, and the game ends without the shutdown wait.
    [Fact]
    public void End_ServerLost_EndsWithNoSummary()
    {
        LobbyGameInfo gameInfo = _game.GameInfo!;

        Finalizer().End(null);

        Assert.Equal(GameResult.TieGame, gameInfo.GameResult);
        Assert.Equal(GameStatus.Stopped, gameInfo.GameStatus);
        Assert.Null(_game.GameSummary);
        Assert.Equal(["queue priority", "elo", "event", "pardon", "game info", "terminate"], _game.Steps);
        _matchmaking.Verify(matchmaking => matchmaking.OnGameEnded(
            gameInfo, null, _game.GameSubType, It.IsAny<List<MatchPlayerData>>(), It.IsAny<SubTypeSnapshot>()));
    }

    // The game server can be lost before the game started assembling, when the game has no game info
    [Fact]
    public void End_NoGameInfo_StillEnds()
    {
        _game.GameInfo = null;

        Finalizer().End(null);

        Assert.Equal(["elo", "event", "pardon", "game info", "terminate"], _game.Steps);
    }

    // A match history that can't be saved to is logged, and the end goes on
    [Fact]
    public void End_HistorySaveFails_RestOfTheEndStillRuns()
    {
        _history
            .Setup(history => history.Save(It.IsAny<ICollection<MatchHistoryDao.MatchEntry>>()))
            .Throws(new InvalidOperationException("match history is down"));

        Finalizer(NoGGWindow).End(Summary(GameResult.TeamAWon));
        PassShutdownWait(1);

        Assert.Equal([Results, Results, "elo", "event", "pardon", "reports", "game info", "terminate"], _game.Steps);
        Assert.Equal(GameStatus.Stopped, _game.GameInfo!.GameStatus);
    }

    [Fact]
    public void End_EloUpdateFails_RestOfTheEndStillRuns()
    {
        SetUpEloUpdate().Throws(new InvalidOperationException("Elo update failed"));

        Finalizer(NoGGWindow).End(Summary(GameResult.TeamAWon));
        PassShutdownWait(1);

        Assert.Equal(
            [Results, Results, "history", "event", "pardon", "reports", "game info", "terminate"],
            _game.Steps);
    }

    // As when a pardon's subscriber (the Discord audit) throws
    [Fact]
    public void End_PardonFails_GameStillTerminated()
    {
        _game.Failures["pardon"] = new InvalidOperationException("pardon audit failed");

        Finalizer(NoGGWindow).End(Summary(GameResult.TeamAWon));
        PassShutdownWait(1);

        Assert.Equal(
            [Results, Results, "history", "elo", "event", "pardon", "reports", "game info", "terminate"],
            _game.Steps);
    }

    // As when granting the credit looks an account up in a database that is down: the summary, the event, the pardons and
    // the rest of the end still follow
    [Fact]
    public void End_QueuePriorityFails_RestOfTheEndStillRuns()
    {
        LobbyGameSummary summary = Summary(GameResult.TieGame);
        _game.Failures["queue priority"] = new InvalidOperationException("database is down");

        Finalizer(NoGGWindow).End(summary);
        PassShutdownWait(1);

        Assert.Same(summary, _game.GameSummary);
        Assert.Equal(GameStatus.Stopped, _game.GameInfo!.GameStatus);
        Assert.Equal(
            ["queue priority", Results, Results, "history", "elo", "event", "pardon", "reports", "game info", "terminate"],
            _game.Steps);
    }

    // The game is terminated even if the players can't be sent the stopped game
    [Fact]
    public void End_GameInfoFails_GameStillTerminated()
    {
        _game.Failures["game info"] = new InvalidOperationException("socket closed");

        Finalizer().End(null);

        Assert.Equal(["queue priority", "elo", "event", "pardon", "game info", "terminate"], _game.Steps);
    }

    // A player's connection that throws on the results is logged, and the game still ends
    [Fact]
    public void End_ResultsFail_GameStillTerminated()
    {
        _game.Clients[0].OnSend = _ => throw new InvalidOperationException("socket closed");

        Finalizer(NoGGWindow).End(Summary(GameResult.TeamAWon));
        PassShutdownWait(1);

        Assert.Equal(["history", "elo", "event", "pardon", "reports", "game info", "terminate"], _game.Steps);
    }

    // The reports are not waited for: a stats API that never answers, or a report that fails or throws, does not keep
    // the game from ending
    [Theory]
    [InlineData(ReportOutcome.NeverFinishes)]
    [InlineData(ReportOutcome.Fails)]
    [InlineData(ReportOutcome.Throws)]
    public void End_ReportsNotWaitedFor(ReportOutcome outcome)
    {
        _reports.Result = outcome switch
        {
            ReportOutcome.NeverFinishes => () => new TaskCompletionSource().Task,
            ReportOutcome.Fails => () => Task.FromException(new InvalidOperationException("report failed")),
            _ => () => throw new InvalidOperationException("report failed"),
        };

        Finalizer(NoGGWindow).End(Summary(GameResult.TeamAWon));
        PassShutdownWait(1);

        Assert.Equal(
            [Results, Results, "history", "elo", "event", "pardon", "reports", "game info", "terminate"],
            _game.Steps);
    }

    // A tie has a result, so accolades are processed for it if the policy says so (there are none to give for a tie)
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void End_AccoladesOnlyIfThePolicyProcessesThem(bool processAccolades)
    {
        LobbyGameSummary summary = Summary(GameResult.TieGame);

        Finalizer(Pvp with { ProcessAccolades = processAccolades }).End(summary);

        Assert.Equal(processAccolades, summary.BadgeAndParticipantsInfo is not null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void End_StatsSentOnlyIfThePolicySendsThem(bool sendStats)
    {
        Finalizer(Pvp with { SendStats = sendStats }).End(Summary(GameResult.TeamAWon));

        Assert.Equal([sendStats], _reports.SendStats);
    }

    [Fact]
    public void EndCancelled_EventThenTerminated()
    {
        Finalizer().EndCancelled();

        Assert.Equal(["event", "terminate"], _game.Steps);
    }

    // The lobby shuts down while the game runs: it ends now, with no result, its leavers are pardoned, and the players
    // get the stopped game and are unassigned from it
    [Fact]
    public void StopForShutdown_Running_EndsWithNoResult()
    {
        GameStatus statusAtEvent = default;
        _game.OnGameFinished = () => statusAtEvent = _game.GameInfo!.GameStatus;

        Finalizer().StopForShutdown();

        Assert.Equal(GameStatus.Started, statusAtEvent);
        Assert.Equal(GameStatus.Stopped, _game.GameInfo!.GameStatus);
        Assert.Equal(["event", "pardon", "game info", "terminate"], _game.Steps);
        Assert.All(_game.Clients, conn => Assert.Equal(1, conn.GameUnassignmentCalls));
    }

    // A game whose end was reported, still finishing: its leavers were pardoned at the end
    [Fact]
    public void StopForShutdown_AfterTheEnd_NoSecondPardon()
    {
        _game.GameInfo!.GameStatus = GameStatus.Stopped;

        Finalizer().StopForShutdown();

        Assert.Equal(["event", "game info", "terminate"], _game.Steps);
        Assert.All(_game.Clients, conn => Assert.Equal(1, conn.GameUnassignmentCalls));
    }

    [Fact]
    public void StopForShutdown_NoGameInfo_Terminated()
    {
        _game.GameInfo = null;

        Finalizer().StopForShutdown();

        Assert.Equal(["event", "terminate"], _game.Steps);
        Assert.All(_game.Clients, conn => Assert.Equal(0, conn.GameUnassignmentCalls));
    }
}
