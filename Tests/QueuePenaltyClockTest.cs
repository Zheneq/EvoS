using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.Static;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for how queue blocks and parole run out, each on a <see cref="QueuePenaltyManager"/> of its own with a fake
/// clock, an in-memory account store of its own (<see cref="DB.CreateInMemory"/>) and a
/// <see cref="RecordingClientNotifier"/>, so that they share no state with other tests. The leaver is in no group.
/// </summary>
public class QueuePenaltyClockTest : EvosTest
{
    private const long Leaver = 1;
    private const long Stayer = 2;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly AccountDao _accounts = DB.CreateInMemory().AccountDao;
    private readonly IQueuePenaltyManager _penalties;
    private readonly List<long> _blocksApplied = [];

    public QueuePenaltyClockTest(ITestOutputHelper output) : base(output)
    {
        _accounts.CreateAccount(new PersistedAccountData
        {
            AccountId = Leaver,
            Handle = "TestLeaver#1",
            UserName = "TestLeaver",
            AdminComponent = new AdminComponent(),
        });
        _penalties = new QueuePenaltyManager(_accounts, Mock.Of<IGroupRegistry>(), new RecordingClientNotifier(), _time);
        _penalties.QueueBlockApplied += _blocksApplied.Add;
    }

    // A PvP match the leaver has left. The stayer keeps it from counting as abandoned by everyone.
    private sealed class LeftMatch : TestPvpGame
    {
        public LeftMatch()
        {
            GameInfo = TestGames.PvpGameInfo(GameStatus.Launched);
            TeamInfo = new LobbyServerTeamInfo
            {
                TeamPlayerInfo =
                [
                    new LobbyServerPlayerInfo { AccountId = Leaver, ReplacedWithBots = true },
                    new LobbyServerPlayerInfo { AccountId = Stayer },
                ]
            };
            OnStatusUpdate(null, GameStatus.Started); // the match has started, so leaving it is an offense
        }
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private QueuePenalties Penalties() => _accounts.GetAccount(Leaver).AdminComponent.ActiveQueuePenalties[GameType.PvP];

    private LeftMatch LeaveMatch()
    {
        LeftMatch match = new();
        _penalties.IssueQueuePenalties(Leaver, match);
        return match;
    }

    private bool IsBlocked() => _penalties.CheckQueuePenalties(Leaver, GameType.PvP) is not null;

    // The last second of a block is not enforced (IsQueueBlocked)
    [Fact]
    public void Block_ExpiresAtItsTimeout()
    {
        LeaveMatch();
        DateTime timeout = Penalties().QueueDodgeBlockTimeout;
        Assert.Equal(Now + LobbyConfiguration.GetQueuePenaltyPvPBaseDuration(), timeout);

        _time.SetUtcNow(timeout - TimeSpan.FromSeconds(2));
        Assert.True(IsBlocked());

        _time.SetUtcNow(timeout);
        Assert.False(IsBlocked());

        _time.SetUtcNow(timeout + TimeSpan.FromMinutes(1));
        Assert.False(IsBlocked());
    }

    // The check a match taken from the queue makes (IQueueHost.IsBlockedFromMatch): the block CheckQueuePenalties
    // finds, for its own game type, expiring with it
    [Fact]
    public void IsBlockedFromQueue_ForTheBlockedGameTypeUntilTheTimeout()
    {
        LeaveMatch();
        DateTime timeout = Penalties().QueueDodgeBlockTimeout;

        Assert.True(_penalties.IsBlockedFromQueue(Leaver, GameType.PvP));
        Assert.False(_penalties.IsBlockedFromQueue(Leaver, GameType.Coop));
        Assert.False(_penalties.IsBlockedFromQueue(Stayer, GameType.PvP)); // no account in the store

        _time.SetUtcNow(timeout);
        Assert.False(_penalties.IsBlockedFromQueue(Leaver, GameType.PvP));
    }

    [Fact]
    public void BlockedMessage_ShowsRemainingDuration()
    {
        LeaveMatch();
        _time.Advance(TimeSpan.FromMinutes(2));

        LocalizationPayload message = _penalties.CheckQueuePenalties(Leaver, GameType.PvP);

        Assert.Equal("QueueDodgerPenaltyAppliedToSelf", message.Term);
        LocalizationPayload.Serializer.Deserialize(
            new MemoryStream(Assert.Single(message.ArgumentsAsBinaryData)),
            out object duration);
        Assert.Equal(
            LobbyConfiguration.GetQueuePenaltyPvPBaseDuration() - TimeSpan.FromMinutes(2),
            Assert.IsType<LocalizationArg_TimeSpan>(duration).m_span);
    }

    // The second offense counts as the first one once the first is off parole
    [Theory]
    [InlineData(-1, 2)] // a minute before parole ends
    [InlineData(1, 1)] // a minute after
    public void SecondOffense_EscalatesOnlyOnParole(int minutesFromParoleEnd, int expectedOffenseCount)
    {
        LeaveMatch();
        Assert.Equal(Now + LobbyConfiguration.GetQueuePenaltyParoleWindow(), Penalties().QueueDodgeParoleTimeout);
        _time.Advance(LobbyConfiguration.GetQueuePenaltyParoleWindow() + TimeSpan.FromMinutes(minutesFromParoleEnd));

        LeaveMatch();

        Assert.Equal(expectedOffenseCount, Penalties().QueueDodgeCount);
    }

    // A handler takes locks of its own (matchmaking takes the player's group out of the queue)
    [Fact]
    public void Notified_WithoutTheLockOfTheMatchsPenalties()
    {
        LeftMatch match = new();
        List<(string Event, bool UnderLock)> raised = [];
        void Record(string name) => raised.Add((name, match.LeaverPenalties.Lock.IsHeldByCurrentThread));
        _penalties.QueueBlockApplied += _ => Record("block");
        _penalties.OnPenalty += _ => Record("penalty");
        _penalties.OnPardon += _ => Record("pardon");

        _penalties.IssueQueuePenalties(Leaver, match);
        _penalties.PardonQueuePenalties(match, QueuePenaltyManager.PardonReason.NoResult);

        Assert.Equal([("block", false), ("penalty", false), ("pardon", false)], raised);
    }

    [Fact]
    public void QueueBlockApplied_RaisedForBlockButNotForPardon()
    {
        LeftMatch match = LeaveMatch();
        Assert.Equal([Leaver], _blocksApplied);

        _penalties.PardonQueuePenalties(match, QueuePenaltyManager.PardonReason.NoResult);

        Assert.Equal(0, Penalties().QueueDodgeCount); // pardoned
        Assert.Equal([Leaver], _blocksApplied);
    }

    // The block is lifted and the offenses are forgotten
    [Fact]
    public void Clear_LiftsTheBlock()
    {
        LeaveMatch();
        Assert.True(IsBlocked());

        Assert.True(_penalties.ClearQueuePenalties(Leaver));

        Assert.False(IsBlocked());
        Assert.Equal(0, Penalties().QueueDodgeCount);
        Assert.False(_penalties.ClearQueuePenalties(Stayer)); // has no account
    }
}
