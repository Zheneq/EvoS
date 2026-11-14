using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// Tests for <see cref="QueuePriorityManager"/>, each on a manager of its own with a fake clock.
/// </summary>
public class QueuePriorityManagerTest
{
    private const long A = 1;
    private const long B = 2;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly IQueuePriorityManager _priority;

    public QueuePriorityManagerTest()
    {
        _priority = new QueuePriorityManager(_time);
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    [Fact]
    public void AllMembersCredited_ReturnsLatestOriginalQueueTime()
    {
        DateTime early = Now.AddMinutes(-10);
        DateTime late = Now.AddMinutes(-3);
        _priority.GrantCredit(A, early);
        _priority.GrantCredit(B, late);

        bool ok = _priority.TryGetGroupQueueTime([A, B], out DateTime queueTime);

        Assert.True(ok);
        Assert.Equal(late, queueTime); // latest (most conservative) of the members' times
    }

    [Fact]
    public void MissingMember_ReturnsFalse()
    {
        _priority.GrantCredit(A, Now.AddMinutes(-5));

        Assert.False(_priority.TryGetGroupQueueTime([A, B], out _));
    }

    [Fact]
    public void Credit_ExpiresAfterRequeueWindow()
    {
        _priority.GrantCredit(A, Now.AddMinutes(-5));

        _time.Advance(LobbyConfiguration.GetQueuePriorityRequeueWindow() - TimeSpan.FromTicks(1));
        Assert.True(_priority.TryGetGroupQueueTime([A], out _));

        _time.Advance(TimeSpan.FromTicks(1));
        Assert.False(_priority.TryGetGroupQueueTime([A], out _));
    }

    [Fact]
    public void ExpiredCredit_ReturnsFalse()
    {
        _priority.GrantCredit(A, Now.AddMinutes(-5), expiresAt: Now.AddMinutes(-1));

        Assert.False(_priority.TryGetGroupQueueTime([A], out _));
    }

    [Fact]
    public void Consume_ClearsCredit()
    {
        _priority.GrantCredit(A, Now.AddMinutes(-5));
        Assert.True(_priority.TryGetGroupQueueTime([A], out _));

        _priority.Consume([A]);

        Assert.False(_priority.TryGetGroupQueueTime([A], out _));
    }

    [Fact]
    public void EmptyMembers_ReturnsFalse()
    {
        Assert.False(_priority.TryGetGroupQueueTime([], out _));
    }
}
