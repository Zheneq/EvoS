using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="MatchmakingManager"/>, each on a manager of its own: a real <see cref="GroupManager"/> over a
/// <see cref="FakeSessionRegistry"/> on which every player is online unless a test says otherwise, a mocked queue
/// penalty manager, a <see cref="FakeServerPool"/>, a <see cref="RecordingClientNotifier"/> and a fake clock, so that
/// they share no state with other tests. The queues load the repository's sub types (Config/GameSubTypes).
/// When the group and penalty events are raised is tested in <see cref="GroupManagerTest"/> and
/// <see cref="QueuePenaltyClockTest"/>.
/// </summary>
public class MatchmakingManagerTest : EvosTest
{
    private const long A = 1;
    private const long B = 2;

    // PvP
    private const string Deathmatch = "Deathmatch@SubTypes";
    private const string RankedCustom = "RankedCustom@SubTypes";
    private const string AllFourCharacters = "AllFourCharacters@SubTypes"; // not allowed for groups

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingClientNotifier _notifier = new();
    private readonly Mock<IQueuePenaltyManager> _penalties = new();
    private readonly IGroupRegistry _groups;
    private readonly IMatchmakingManager _matchmaking;

    public MatchmakingManagerTest(ITestOutputHelper output) : base(output)
    {
        AccountDao accounts = Mock.Of<AccountDao>();
        _groups = new GroupManager(_sessions, _notifier, accounts, _time);
        _matchmaking = new MatchmakingManager(_sessions, _groups, _penalties.Object, new QueuePriorityManager(_time),
            Mock.Of<IGameRegistry>(), new FakeServerPool(), _notifier, accounts, Mock.Of<MatchHistoryDao>(), _time);
    }

    // A group of online players led by the first one, the others joining in order. Forgets the notifications this
    // sends.
    private GroupInfo MakeGroup(params long[] members)
    {
        foreach (long member in members)
        {
            _sessions.StartSession(member);
        }
        long groupId = _groups.GetGroupID(members[0]);
        foreach (long member in members.Skip(1))
        {
            _groups.JoinGroup(groupId, member);
        }
        _notifier.ClearRecorded();
        return _groups.GetGroup(groupId);
    }

    private ushort PvPMask(params string[] subTypes)
    {
        List<GameSubType> pvpSubTypes = _matchmaking.GetQueue(GameType.PvP).MatchmakingQueueInfo.GameConfig.SubTypes;
        return (ushort)subTypes.Aggregate(0, (mask, subType) =>
        {
            int index = pvpSubTypes.FindIndex(st => st.LocalizedName == subType);
            Assert.True(index >= 0, $"{subType} is not in the PvP queue");
            return mask | (1 << index);
        });
    }

    private List<T> SentTo<T>(long accountId)
    {
        return _notifier.Sent
            .Where(sent => sent.AccountId == accountId)
            .Select(sent => sent.Message)
            .OfType<T>()
            .ToList();
    }

    // ---- AddGroupToQueue ----

    [Fact]
    public void AddGroupToQueue_MemberBlocked_NotQueuedAndLeaderToldWhy()
    {
        GroupInfo group = MakeGroup(A, B);
        LocalizationPayload blocked = LocalizationPayload.Create("QueueDodgerPenaltyAppliedToGroupmate", "Matchmaking");
        _penalties.Setup(penalties => penalties.CheckQueuePenalties(B, GameType.PvP, A)).Returns(blocked);

        Assert.False(_matchmaking.AddGroupToQueue(GameType.PvP, group));

        Assert.False(_matchmaking.IsQueued(group));
        Assert.Equal(new[] { (A, blocked) }, _notifier.SystemMessages);
        Assert.Equal(new[] { (A, true) }, _notifier.GroupRefreshes);
        Assert.Empty(_notifier.Sent);
    }

    // The sub types are the leader's selection, filtered for the group
    [Fact]
    public void AddGroupToQueue_TellsMembersTheyAreQueuedForGroupsSubTypes()
    {
        GroupInfo group = MakeGroup(A, B);
        _groups.SetRequestedSubTypeMask(A, GameType.PvP, PvPMask(Deathmatch, RankedCustom, AllFourCharacters));

        Assert.True(_matchmaking.AddGroupToQueue(GameType.PvP, group));

        Assert.True(_matchmaking.IsQueued(group));
        foreach (long member in new[] { A, B })
        {
            MatchmakingQueueAssignmentNotification assignment =
                Assert.Single(SentTo<MatchmakingQueueAssignmentNotification>(member));
            Assert.Equal(GameType.PvP, assignment.MatchmakingQueueInfo.GameType);

            MatchmakingQueueToPlayersNotification queued =
                Assert.Single(SentTo<MatchmakingQueueToPlayersNotification>(member));
            Assert.Equal(member, queued.AccountId);
            Assert.Equal(MatchmakingQueueToPlayersNotification.MatchmakingQueueMessage.QueueConfirmed, queued.MessageToSend);
            Assert.Equal(GameType.PvP, queued.GameType);
            Assert.Equal(PvPMask(Deathmatch, RankedCustom), queued.SubTypeMask);
        }
        Assert.Equal(new[] { A, B }, _notifier.FriendListUpdates.Order());
    }

    // ---- RemoveGroupFromQueue ----

    [Fact]
    public void RemoveGroupFromQueue_TellsMembersTheyLeft()
    {
        GroupInfo group = MakeGroup(A, B);
        Assert.True(_matchmaking.AddGroupToQueue(GameType.PvP, group));
        _notifier.ClearRecorded();

        Assert.True(_matchmaking.RemoveGroupFromQueue(group));

        Assert.False(_matchmaking.IsQueued(group));
        foreach (long member in new[] { A, B })
        {
            MatchmakingQueueAssignmentNotification assignment =
                Assert.Single(SentTo<MatchmakingQueueAssignmentNotification>(member));
            Assert.Null(assignment.MatchmakingQueueInfo);
        }
        Assert.Equal(new[] { (A, false) }, _notifier.GroupRefreshes);
        Assert.Equal(new[] { A, B }, _notifier.FriendListUpdates.Order());
    }

    [Fact]
    public void RemoveGroupFromQueue_NotQueued_TellsNobody()
    {
        GroupInfo group = MakeGroup(A, B);

        Assert.False(_matchmaking.RemoveGroupFromQueue(group));

        Assert.Empty(_notifier.Sent);
        Assert.Empty(_notifier.GroupRefreshes);
        Assert.Empty(_notifier.FriendListUpdates);
    }

    // ---- Leaving the queue when the group changes ----

    [Fact]
    public void QueuedGroup_PlayerJoins_LeavesQueue()
    {
        GroupInfo group = MakeGroup(A);
        MakeGroup(B);
        Assert.True(_matchmaking.AddGroupToQueue(GameType.PvP, group));

        _groups.JoinGroup(group.GroupId, B);

        Assert.False(_matchmaking.IsQueued(group));
    }

    [Fact]
    public void QueuedGroup_MemberLeaves_LeavesQueue()
    {
        GroupInfo group = MakeGroup(A, B);
        Assert.True(_matchmaking.AddGroupToQueue(GameType.PvP, group));

        _groups.CreateGroup(B);

        Assert.False(_matchmaking.IsQueued(group));
    }

    [Fact]
    public void QueuedGroup_LeaderPromotesMember_LeavesQueueAndResetsReadyState()
    {
        GroupInfo group = MakeGroup(A, B);
        Assert.True(_matchmaking.AddGroupToQueue(GameType.PvP, group));
        _notifier.ClearRecorded();

        Assert.True(_groups.PromoteMember(group, B));

        Assert.False(_matchmaking.IsQueued(group));
        Assert.Contains((B, true), _notifier.GroupRefreshes);
    }

    [Fact]
    public void QueuedGroup_MemberBlocked_LeavesQueue()
    {
        GroupInfo group = MakeGroup(A, B);
        Assert.True(_matchmaking.AddGroupToQueue(GameType.PvP, group));

        _penalties.Raise(penalties => penalties.QueueBlockApplied += null, B);

        Assert.False(_matchmaking.IsQueued(group));
    }

    // ---- Sub type selection ----

    // A group of two selecting a sub type that is not allowed for groups
    [Fact]
    public void UpdateSelectedSubTypes_MaskChanges_ResetsReadyState()
    {
        GroupInfo group = MakeGroup(A, B);
        Assert.NotEqual(PvPMask(RankedCustom), group.SubTypeMask);
        _groups.SetRequestedSubTypeMask(A, GameType.PvP, PvPMask(RankedCustom, AllFourCharacters));

        _matchmaking.UpdateSelectedSubTypes(group);

        Assert.Equal(PvPMask(RankedCustom), group.SubTypeMask);
        Assert.Equal(new[] { (A, true) }, _notifier.GroupRefreshes);
    }

    [Fact]
    public void UpdateSelectedSubTypes_MaskChangesWithoutReset_NoRefresh()
    {
        GroupInfo group = MakeGroup(A, B);
        Assert.NotEqual(PvPMask(RankedCustom), group.SubTypeMask);
        _groups.SetRequestedSubTypeMask(A, GameType.PvP, PvPMask(RankedCustom, AllFourCharacters));

        _matchmaking.UpdateSelectedSubTypes(group, resetReadyStateIfUpdated: false);

        Assert.Equal(PvPMask(RankedCustom), group.SubTypeMask);
        Assert.Empty(_notifier.GroupRefreshes);
    }

    [Fact]
    public void UpdateSelectedSubTypes_MaskUnchanged_NoRefresh()
    {
        GroupInfo group = MakeGroup(A, B);
        _groups.SetRequestedSubTypeMask(A, GameType.PvP, PvPMask(RankedCustom, AllFourCharacters));
        _matchmaking.UpdateSelectedSubTypes(group);
        _notifier.ClearRecorded();

        _matchmaking.UpdateSelectedSubTypes(group);

        Assert.Equal(PvPMask(RankedCustom), group.SubTypeMask);
        Assert.Empty(_notifier.GroupRefreshes);
    }

    // A group whose leader has no session: the mask is left as it is
    [Fact]
    public void UpdateSelectedSubTypes_LeaderOffline_NothingChanges()
    {
        _groups.CreateGroup(A);
        GroupInfo group = _groups.GetPlayerGroup(A);
        ushort mask = group.SubTypeMask;
        Assert.NotEqual(PvPMask(RankedCustom), mask);
        _groups.SetRequestedSubTypeMask(A, GameType.PvP, PvPMask(RankedCustom));
        _notifier.ClearRecorded();

        _matchmaking.UpdateSelectedSubTypes(group);

        Assert.Equal(mask, group.SubTypeMask);
        Assert.Empty(_notifier.GroupRefreshes);
    }
}
