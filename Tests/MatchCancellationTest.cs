using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Network.NetworkMessages;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="MatchCancellation"/> on a <see cref="FakeCancellationHost"/> with two players from the queue. The
/// penalty and the priority manager are mocks that record their steps. <see cref="QueuePenaltyIssueTest"/> cancels real
/// games, with the real penalty manager.
/// </summary>
public class MatchCancellationTest : EvosTest
{
    private const long Dodger = 1;
    private const long Innocent = 2;

    private readonly FakeCancellationHost _game = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly Mock<IQueuePenaltyManager> _penalties = new();
    private readonly Mock<IQueuePriorityManager> _priority = new();
    private readonly StubGameReports _reports = new();
    private readonly RecordingClientConnection _dodger;
    private readonly RecordingClientConnection _innocent;

    public MatchCancellationTest(ITestOutputHelper output) : base(output)
    {
        _dodger = _game.AddPlayer(Dodger);
        _innocent = _game.AddPlayer(Innocent);
        _game.GameInfo!.CreateTimestamp = _time.GetUtcNow().Ticks;
        _game.QueueEntryTimes[Dodger] = _time.GetUtcNow().UtcDateTime;
        _game.QueueEntryTimes[Innocent] = _time.GetUtcNow().UtcDateTime;
        _penalties
            .Setup(penalties => penalties.IssueQueuePenalties(It.IsAny<long>(), _game))
            .Callback((long accountId, IMatchFacts _) => _game.Take($"penalty {accountId}"));
        _priority
            .Setup(priority => priority.GrantCredit(It.IsAny<long>(), It.IsAny<DateTime>()))
            .Callback((long accountId, DateTime _) => _game.Take($"priority {accountId}"));
    }

    private MatchCancellation Cancellation(FinalizationPolicy? policy = null) => new(
        _game, policy ?? FinalizationPolicy.Pvp, _game.Sessions, _penalties.Object,
        new QueuePriorityCompensation(_game, _priority.Object, _time), _reports);

    private static bool IsUnassigned(RecordingClientConnection conn) =>
        conn.Sent.OfType<GameAssignmentNotification>().Any(message => message.GameInfo is null);

    [Fact]
    public void Cancel_BecauseOfAPlayer_BlamesThemOnly()
    {
        MatchCancellation cancellation = Cancellation();

        cancellation.Cancel("Player#1", Dodger);

        Assert.True(cancellation.IsCancelled);
        Assert.True(cancellation.Token.IsCancellationRequested);
        Assert.Equal(["penalty 1", "priority 2", "friends", "end"], _game.Steps);
        Assert.Contains("Player#1", Assert.Single(_reports.Dodges));
        Assert.True(IsUnassigned(_innocent));
    }

    // The game server failed: nobody is to blame
    [Fact]
    public void Cancel_BecauseOfNobody_EveryoneGetsTheirPriorityBack()
    {
        Cancellation().Cancel();

        Assert.Equal(["priority 1", "priority 2", "friends", "end"], _game.Steps);
        Assert.Empty(_reports.Dodges);
        Assert.True(IsUnassigned(_dodger));
        Assert.True(IsUnassigned(_innocent));
    }

    [Fact]
    public void Cancel_Again_DoesNothing()
    {
        MatchCancellation cancellation = Cancellation();
        cancellation.Cancel();
        List<string> steps = _game.Steps;

        cancellation.Cancel("Player#1", Dodger);

        Assert.Equal(steps, _game.Steps);
        Assert.Empty(_reports.Dodges);
    }

    // Whatever fails, the match ends and the other steps are taken
    [Theory]
    [InlineData("penalty 1")]
    [InlineData("priority 2")]
    [InlineData("friends")]
    public void Cancel_StepFails_MatchStillEnds(string step)
    {
        _game.Failures[step] = new InvalidOperationException("database is down");

        Cancellation().Cancel("Player#1", Dodger);

        Assert.Equal(["penalty 1", "priority 2", "friends", "end"], _game.Steps);
    }

    [Fact]
    public void Cancel_PlayersConnectionFails_OthersStillDismissed()
    {
        _dodger.OnSend = _ => throw new InvalidOperationException("socket closed");

        Cancellation().Cancel();

        Assert.True(IsUnassigned(_innocent));
        Assert.Equal("end", _game.Steps[^1]);
    }

    // A player who is in another game already must not be taken out of it
    [Fact]
    public void Cancel_PlayerInAnotherGame_NotUnassigned()
    {
        _game.Leave(_dodger);

        Cancellation().Cancel();

        Assert.False(IsUnassigned(_dodger));
        Assert.True(IsUnassigned(_innocent));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Cancel_DodgeNotReported_IfThePolicyOrTheMatchSaysSo(bool policyReports, bool skipPenalties)
    {
        _game.SkipQueuePenalties = skipPenalties;
        bool reported = policyReports && !skipPenalties;

        Cancellation(FinalizationPolicy.Pvp with { ReportDodges = policyReports }).Cancel("Player#1", Dodger);

        Assert.Equal(reported ? 1 : 0, _reports.Dodges.Count);
    }

    // Too late in the match to give the place in the queue back
    [Fact]
    public void Cancel_LateInTheMatch_NoPriority()
    {
        _time.Advance(LobbyConfiguration.GetQueuePriorityMatchAgeWindow() + TimeSpan.FromSeconds(1));

        Cancellation().Cancel();

        Assert.Equal(["friends", "end"], _game.Steps);
    }

    [Fact]
    public void Check_EveryoneConnected_GoesOn()
    {
        MatchCancellation cancellation = Cancellation();

        Assert.True(cancellation.CheckParticipantsConnected());
        Assert.False(cancellation.IsCancelled);
    }

    [Fact]
    public void Check_ServerGone_CancelledWithNobodyToBlame()
    {
        _game.ServerConnected = false;
        MatchCancellation cancellation = Cancellation();

        Assert.False(cancellation.CheckParticipantsConnected());

        Assert.True(cancellation.IsCancelled);
        Assert.Empty(_reports.Dodges);
    }

    [Fact]
    public void Check_PlayerLeft_CancelledBecauseOfThem()
    {
        _game.Leave(_dodger);

        Assert.False(Cancellation().CheckParticipantsConnected());

        Assert.Contains("penalty 1", _game.Steps);
    }

    // The match does not wait for spectators and bots
    [Fact]
    public void Check_SpectatorAndBotGone_GoesOn()
    {
        _game.Leave(_dodger);
        _game.Leave(_innocent);
        _game.GetPlayerInfo(Dodger)!.TeamId = Team.Spectator;
        _game.GetPlayerInfo(Innocent)!.IsNPCBot = true;

        Assert.True(Cancellation().CheckParticipantsConnected());
    }
}
