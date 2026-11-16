using CentralServer.LobbyServer.Group;
using EvoS.Framework;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="GroupManager"/>, each on a manager of its own with a <see cref="FakeSessionRegistry"/>, a
/// <see cref="RecordingClientNotifier"/>, a fake clock and an in-memory account store of its own
/// (<see cref="DB.CreateInMemory"/>), so that they share no state with other tests.
/// System messages name players by handle, which <see cref="GroupMessages"/> still looks up in the global DB, so the
/// tests check the messages' terms, not their arguments.
/// </summary>
public class GroupManagerTest : EvosTest
{
    private const long A = 1;
    private const long B = 2;
    private const long C = 3;

    // The expiration time the requests are created with, and the padding after it during which a request can still be
    // answered
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Padding = TimeSpan.FromSeconds(10);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingClientNotifier _notifier = new();
    private readonly AccountDao _accounts = DB.CreateInMemory().AccountDao;
    private readonly IGroupRegistry _groups;

    public GroupManagerTest(ITestOutputHelper output) : base(output)
    {
        _groups = new GroupManager(_sessions, _notifier, _accounts, _time);
    }

    // GetGroupInfo needs the account's last character
    private void MakeAccount(long accountId)
    {
        PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"group{accountId}", 1500, 0, "elo");
        account.AccountComponent.LastCharacter = CharacterType.Archer;
        account.CharacterData = new Dictionary<CharacterType, PersistedCharacterData>
        {
            { CharacterType.Archer, new PersistedCharacterData(CharacterType.Archer) }
        };
        _accounts.CreateAccount(account);
    }

    // A group led by the first player, the others joining in order. Forgets the notifications this sends.
    private GroupInfo MakeGroup(params long[] members)
    {
        _groups.CreateGroup(members[0]);
        long groupId = _groups.GetGroupID(members[0]);
        foreach (long member in members.Skip(1))
        {
            _groups.JoinGroup(groupId, member);
        }
        _notifier.ClearRecorded();
        return _groups.GetGroup(groupId);
    }

    // The terms of the system messages the player received, in order
    private List<string> SystemMessages(long accountId)
    {
        return _notifier.SystemMessages
            .Where(m => m.AccountId == accountId)
            .Select(m => m.Message.Term)
            .ToList();
    }

    // The ids of the groups OnMembersChanged is raised for during the action, in order
    private List<long> RecordMembersChanged(Action action)
    {
        List<long> changed = [];
        _groups.OnMembersChanged += group => changed.Add(group.GroupId);
        action();
        return changed;
    }

    // ---- Sessions ----

    [Fact]
    public void SessionStart_CreatesOneSoloGroup()
    {
        _sessions.StartSession(A);

        GroupInfo group = Assert.Single(_groups.GetGroups());
        Assert.Equal(new[] { A }, group.Members);
        Assert.True(group.IsLeader(A));
        Assert.Equal(group.GroupId, _groups.GetGroupID(A));
    }

    [Fact]
    public void SessionStart_InAGroup_LeavesIt()
    {
        GroupInfo group = MakeGroup(A, B);

        _sessions.StartSession(B);

        Assert.Equal(new[] { A }, group.Members);
        GroupInfo newGroup = _groups.GetPlayerGroup(B);
        Assert.NotEqual(group.GroupId, newGroup.GroupId);
        Assert.True(newGroup.IsSolo());
        Assert.Equal(new[] { "MemberLeftGroup", "GroupDisbanded" }, SystemMessages(A));
    }

    [Fact]
    public void GetPlayerGroup_OnlinePlayerWithoutGroup_CreatesOne()
    {
        // Online without starting a session, which would give them a group
        _sessions.Attach(new RecordingClientConnection { AccountId = A });

        GroupInfo group = _groups.GetPlayerGroup(A);

        Assert.NotNull(group);
        Assert.Equal(new[] { A }, group.Members);
        Assert.Equal(group.GroupId, _groups.GetGroupID(A));
    }

    [Fact]
    public void GetPlayerGroup_OfflinePlayerWithoutGroup_Null()
    {
        Assert.Null(_groups.GetPlayerGroup(A));
        Assert.Empty(_groups.GetGroups());
    }

    // ---- Membership ----

    [Fact]
    public void CreateGroup_InAGroup_LeavesIt()
    {
        GroupInfo group = MakeGroup(A, B, C);

        _groups.CreateGroup(C);

        Assert.Equal(new[] { A, B }, group.Members);
        GroupInfo newGroup = _groups.GetPlayerGroup(C);
        Assert.NotEqual(group.GroupId, newGroup.GroupId);
        Assert.Equal(new[] { C }, newGroup.Members);
        Assert.True(newGroup.IsLeader(C));
    }

    [Fact]
    public void Join_AddsMember_NotifiesOthers()
    {
        GroupInfo group = MakeGroup(A, B);
        long soloGroupId = MakeGroup(C).GroupId;

        _groups.JoinGroup(group.GroupId, C);

        Assert.Equal(new[] { A, B, C }, group.Members);
        Assert.True(group.IsLeader(A));
        Assert.Equal(group.GroupId, _groups.GetGroupID(C));
        Assert.Null(_groups.GetGroup(soloGroupId));
        Assert.Equal(new[] { "MemberJoinedGroup" }, SystemMessages(A));
        Assert.Equal(new[] { "MemberJoinedGroup" }, SystemMessages(B));
        Assert.Empty(SystemMessages(C));
    }

    [Fact]
    public void Join_FullGroup_JoinerGetsSoloGroup()
    {
        long[] members = Enumerable.Range(1, LobbyConfiguration.GetMaxGroupSize()).Select(i => (long)i).ToArray();
        long joiner = members.Length + 1;
        MakeGroup(joiner);
        GroupInfo group = MakeGroup(members);

        _groups.JoinGroup(group.GroupId, joiner);

        Assert.Equal(members, group.Members);
        GroupInfo joinerGroup = _groups.GetPlayerGroup(joiner);
        Assert.NotEqual(group.GroupId, joinerGroup.GroupId);
        Assert.Equal(new[] { joiner }, joinerGroup.Members);
        Assert.All(members, member => Assert.Equal(new[] { "MemberFailedToJoin" }, SystemMessages(member)));
        var (_, message) = Assert.Single(_notifier.SystemMessages, m => m.AccountId == joiner);
        Assert.Same(GroupMessages.FailedToJoinGroupIsFull, message);
    }

    // The group was disbanded after the player was invited to it
    [Fact]
    public void Join_DisbandedGroup_JoinerGetsSoloGroup()
    {
        long soloGroupId = MakeGroup(A).GroupId;
        long disbandedGroupId = MakeGroup(B).GroupId;
        _groups.CreateGroup(B);
        _notifier.ClearRecorded();

        _groups.JoinGroup(disbandedGroupId, A);

        Assert.Null(_groups.GetGroup(disbandedGroupId));
        GroupInfo group = _groups.GetPlayerGroup(A);
        Assert.NotEqual(soloGroupId, group.GroupId);
        Assert.Equal(new[] { A }, group.Members);
        var (accountId, message) = Assert.Single(_notifier.SystemMessages);
        Assert.Equal(A, accountId);
        Assert.Same(GroupMessages.FailedToJoinUnknownError, message);
    }

    [Fact]
    public void SessionEnd_LeavesGroup_NotifiesOthers()
    {
        GroupInfo group = MakeGroup(A, B, C);
        _groups.SetRequestedSubTypeMask(C, GameType.PvP, 6);

        _sessions.EndSession(C);

        Assert.Equal(new[] { A, B }, group.Members);
        Assert.Equal(-1, _groups.GetGroupID(C));
        Assert.Equal(new[] { "MemberLeftGroup" }, SystemMessages(A));
        Assert.Equal(new[] { "MemberLeftGroup" }, SystemMessages(B));
        Assert.Empty(SystemMessages(C));
        // The group's clients show it without them. The leaver's refresh (which reaches no one, they are offline)
        // must not look their group up: they have none.
        Assert.Equal(new[] { C }, _notifier.GroupSends);
        Assert.Equal(new[] { (A, true) }, _notifier.GroupRefreshes);
        // Nothing of the session is kept
        Assert.Equal(1, _groups.GetRequestedSubTypeMask(C, GameType.PvP));
    }

    [Fact]
    public void SessionEnd_Twice_SecondDoesNothing()
    {
        GroupInfo group = MakeGroup(A, B);
        _sessions.EndSession(B);
        _notifier.ClearRecorded();

        List<long> changed = RecordMembersChanged(() => _sessions.EndSession(B));

        Assert.Empty(changed);
        Assert.Equal(new[] { A }, group.Members);
        Assert.Empty(_notifier.SystemMessages);
        Assert.Empty(_notifier.GroupSends);
    }

    // What a leave request does
    [Fact]
    public void Leave_Leader_NextMemberLeads()
    {
        GroupInfo group = MakeGroup(A, B, C);

        _groups.CreateGroup(A);

        Assert.Equal(new[] { B, C }, group.Members);
        Assert.True(group.IsLeader(B));
        Assert.Equal(new[] { "MemberLeftGroup", "NewLeader" }, SystemMessages(B));
        Assert.Equal(new[] { "MemberLeftGroup", "NewLeader" }, SystemMessages(C));
    }

    [Fact]
    public void Leave_OneMemberLeft_Disbands()
    {
        GroupInfo group = MakeGroup(A, B);

        _groups.CreateGroup(A);

        Assert.Equal(new[] { B }, group.Members);
        Assert.True(group.IsLeader(B));
        Assert.Equal(new[] { "MemberLeftGroup", "GroupDisbanded" }, SystemMessages(B));
    }

    [Fact]
    public void Kick_MovesMemberToSoloGroup_NotifiesOthers()
    {
        GroupInfo group = MakeGroup(A, B, C);
        _groups.SetGameType(A, GameType.Coop);

        Assert.True(_groups.KickMember(group.GroupId, C));

        Assert.Equal(new[] { A, B }, group.Members);
        GroupInfo soloGroup = _groups.GetPlayerGroup(C);
        Assert.NotEqual(group.GroupId, soloGroup.GroupId);
        Assert.Equal(new[] { C }, soloGroup.Members);
        Assert.Equal(GameType.Coop, soloGroup.SelectedGameType);
        Assert.Equal(new[] { "MemberKickedFromGroup" }, SystemMessages(A));
        Assert.Equal(new[] { "MemberKickedFromGroup" }, SystemMessages(B));
        Assert.Empty(SystemMessages(C));
    }

    [Fact]
    public void Kick_OneMemberLeft_Disbands()
    {
        GroupInfo group = MakeGroup(A, B);

        Assert.True(_groups.KickMember(group.GroupId, B));

        Assert.Equal(new[] { A }, group.Members);
        Assert.Equal(new[] { B }, _groups.GetPlayerGroup(B).Members);
        Assert.Equal(new[] { "MemberKickedFromGroup", "GroupDisbanded" }, SystemMessages(A));
    }

    // They left the group between the leader's request and the kick
    [Fact]
    public void Kick_NoLongerInThatGroup_False()
    {
        GroupInfo group = MakeGroup(A, B);
        GroupInfo otherGroup = MakeGroup(C);

        Assert.False(_groups.KickMember(group.GroupId, C));

        Assert.Equal(new[] { A, B }, group.Members);
        Assert.Same(otherGroup, _groups.GetPlayerGroup(C));
        Assert.Empty(_notifier.SystemMessages);
        Assert.Empty(RecordMembersChanged(() => _groups.KickMember(group.GroupId, C)));
    }

    [Fact]
    public void Promote_MakesMemberLeader()
    {
        GroupInfo group = MakeGroup(A, B);

        Assert.True(_groups.PromoteMember(group, B));

        Assert.True(group.IsLeader(B));
        Assert.Equal(new[] { "NewLeader" }, SystemMessages(A));
        Assert.Equal(new[] { "NewLeader" }, SystemMessages(B));
    }

    [Fact]
    public void Promote_NotAMember_False()
    {
        GroupInfo group = MakeGroup(A, B);

        Assert.False(_groups.PromoteMember(group, C));

        Assert.True(group.IsLeader(A));
        Assert.Empty(_notifier.SystemMessages);
    }

    // ---- OnMembersChanged ----

    [Fact]
    public void MembersChanged_Join_RaisedOnceForLeftGroupAndOnceForJoinedGroup()
    {
        GroupInfo group = MakeGroup(A);
        GroupInfo soloGroup = MakeGroup(B);

        List<long> changed = RecordMembersChanged(() => _groups.JoinGroup(group.GroupId, B));

        Assert.Equal(new[] { soloGroup.GroupId, group.GroupId }, changed);
    }

    [Fact]
    public void MembersChanged_SessionEnd_RaisedOnce()
    {
        GroupInfo group = MakeGroup(A, B);

        List<long> changed = RecordMembersChanged(() => _sessions.EndSession(B));

        Assert.Equal(new[] { group.GroupId }, changed);
    }

    [Fact]
    public void MembersChanged_SessionEndThatEmptiesGroup_RaisedOnce()
    {
        GroupInfo group = MakeGroup(A);

        List<long> changed = RecordMembersChanged(() => _sessions.EndSession(A));

        Assert.Equal(new[] { group.GroupId }, changed);
        Assert.Null(_groups.GetGroup(group.GroupId));
    }

    [Fact]
    public void MembersChanged_Promote_RaisedOnce()
    {
        GroupInfo group = MakeGroup(A, B);

        List<long> changed = RecordMembersChanged(() => Assert.True(_groups.PromoteMember(group, B)));

        Assert.Equal(new[] { group.GroupId }, changed);
    }

    // ---- Group requests ----

    // Just past the padding of the requests created until now
    private void ExpireRequests()
    {
        _time.Advance(Timeout + Padding + TimeSpan.FromTicks(1));
    }

    [Fact]
    public void GroupRequest_PoppedOnce()
    {
        GroupInfo group = MakeGroup(A);
        long requestId = _groups.CreateGroupRequest(
            A, B, group.GroupId, GroupConfirmationRequest.JoinType.InviteToFormGroup, Timeout);

        GroupRequestInfo request = _groups.PopGroupRequest(requestId);

        Assert.NotNull(request);
        Assert.Equal(requestId, request.RequestId);
        Assert.Equal(A, request.RequesterAccountId);
        Assert.Equal(B, request.RequesteeAccountId);
        Assert.Equal(group.GroupId, request.GroupId);
        Assert.True(request.IsInvitation);
        Assert.Null(_groups.PopGroupRequest(requestId));
    }

    [Fact]
    public void GroupRequest_NonExistingGroup_Throws()
    {
        Assert.Throws<ArgumentException>(() => _groups.CreateGroupRequest(
            A, B, 1_000, GroupConfirmationRequest.JoinType.InviteToFormGroup, Timeout));
    }

    [Fact]
    public void GroupRequest_EndOfPadding_Popped()
    {
        GroupInfo group = MakeGroup(A);
        long requestId = _groups.CreateGroupRequest(
            A, B, group.GroupId, GroupConfirmationRequest.JoinType.InviteToFormGroup, Timeout);
        _time.Advance(Timeout + Padding);

        Assert.NotNull(_groups.PopGroupRequest(requestId));
    }

    [Fact]
    public void GroupRequest_Expired_NotPopped()
    {
        GroupInfo group = MakeGroup(A);
        long requestId = _groups.CreateGroupRequest(
            A, B, group.GroupId, GroupConfirmationRequest.JoinType.InviteToFormGroup, Timeout);
        ExpireRequests();

        Assert.Null(_groups.PopGroupRequest(requestId));
    }

    [Fact]
    public void PingGroupRequests_EndOfPadding_Kept()
    {
        GroupInfo group = MakeGroup(A);
        long requestId = _groups.CreateGroupRequest(
            A, B, group.GroupId, GroupConfirmationRequest.JoinType.InviteToFormGroup, Timeout);
        _time.Advance(Timeout + Padding);

        _groups.PingGroupRequests();

        Assert.Empty(_notifier.SystemMessages);
        Assert.NotNull(_groups.PopGroupRequest(requestId));
    }

    [Fact]
    public void PingGroupRequests_ExpiredInvitation_TellsInviterOnce()
    {
        GroupInfo group = MakeGroup(A);
        _groups.CreateGroupRequest(A, B, group.GroupId, GroupConfirmationRequest.JoinType.InviteToFormGroup, Timeout);
        ExpireRequests();

        _groups.PingGroupRequests();
        _groups.PingGroupRequests();

        var (accountId, message) = Assert.Single(_notifier.SystemMessages);
        Assert.Equal(A, accountId);
        Assert.Equal("JoinGroupOfferExpired", message.Term);
    }

    // The hosted service that runs PingGroupRequests every few seconds
    [Fact]
    public async Task ExpiryService_ExpiredInvitation_TellsInviter()
    {
        GroupInfo group = MakeGroup(A);
        _groups.CreateGroupRequest(A, B, group.GroupId, GroupConfirmationRequest.JoinType.InviteToFormGroup, Timeout);
        ExpireRequests();

        await new GroupRequestExpiryService(_groups, _time).RunOnceAsync();

        var (accountId, message) = Assert.Single(_notifier.SystemMessages);
        Assert.Equal(A, accountId);
        Assert.Equal("JoinGroupOfferExpired", message.Term);
    }

    [Fact]
    public void PingGroupRequests_ExpiredRequestToOfflineLeader_TellsRequesterLeaderLoggedOff()
    {
        GroupInfo group = MakeGroup(A);
        _groups.CreateGroupRequest(B, A, group.GroupId, GroupConfirmationRequest.JoinType.RequestToJoinGroup, Timeout);
        ExpireRequests();

        _groups.PingGroupRequests();

        var (accountId, message) = Assert.Single(_notifier.SystemMessages);
        Assert.Equal(B, accountId);
        Assert.Same(GroupMessages.LeaderLoggedOff, message);
    }

    [Fact]
    public void PingGroupRequests_ExpiredRequestToOnlineLeader_TellsRequesterInviteExpired()
    {
        GroupInfo group = MakeGroup(A);
        _sessions.Attach(new RecordingClientConnection { AccountId = A });
        _groups.CreateGroupRequest(B, A, group.GroupId, GroupConfirmationRequest.JoinType.RequestToJoinGroup, Timeout);
        ExpireRequests();

        _groups.PingGroupRequests();

        var (accountId, message) = Assert.Single(_notifier.SystemMessages);
        Assert.Equal(B, accountId);
        Assert.Equal("FailedToJoinGroupError", message.Term);
    }

    // ---- GetGroupInfo ----

    [Fact]
    public void GetGroupInfo_Solo()
    {
        MakeAccount(A);
        MakeGroup(A);
        _groups.SetGameType(A, GameType.Coop);

        LobbyPlayerGroupInfo info = _groups.GetGroupInfo(A);

        Assert.False(info.InAGroup);
        Assert.Equal(GameType.Coop, info.SelectedQueueType);
        Assert.Equal(1, info.SubTypeMask);
        Assert.Equal("group1#1", info.MemberDisplayName);
        Assert.Empty(info.Members);
    }

    [Fact]
    public void GetGroupInfo_Member_ListsMembers()
    {
        MakeAccount(A);
        MakeAccount(B);
        _sessions.StartSession(A);
        _sessions.StartSession(B).InGame = true;
        MakeGroup(A, B);
        _groups.SetReady(B, true);

        LobbyPlayerGroupInfo info = _groups.GetGroupInfo(B);

        Assert.True(info.InAGroup);
        Assert.False(info.IsLeader);
        Assert.Equal(GroupInfo.DefaultGameType, info.SelectedQueueType);
        Assert.Equal(new[] { A, B }, info.Members.Select(m => m.AccountID));
        UpdateGroupMemberData leader = info.Members[0];
        Assert.Equal("group1#1", leader.MemberHandle);
        Assert.True(leader.IsLeader);
        Assert.False(leader.IsReady);
        Assert.False(leader.IsInGame);
        UpdateGroupMemberData member = info.Members[1];
        Assert.Equal("group2#2", member.MemberHandle);
        Assert.False(member.IsLeader);
        Assert.True(member.IsReady);
        Assert.True(member.IsInGame);
    }

    [Fact]
    public void GetGroupInfo_NoGroup()
    {
        MakeAccount(A);

        LobbyPlayerGroupInfo info = _groups.GetGroupInfo(A);

        Assert.False(info.InAGroup);
        Assert.Equal(GameType.None, info.SelectedQueueType);
        Assert.Equal(0, info.SubTypeMask);
        Assert.Equal("group1#1", info.MemberDisplayName);
        Assert.Empty(info.Members);
    }

    // ---- Broadcasts ----

    [Fact]
    public void Broadcast_SkipsGivenMember()
    {
        GroupInfo group = MakeGroup(A, B, C);
        var message = new MatchmakingQueueAssignmentNotification { MatchmakingQueueInfo = null };

        _groups.Broadcast(group, message, skipAccountId: B);

        Assert.Equal(new[] { A, C }, _notifier.Sent.Select(s => s.AccountId));
        Assert.All(_notifier.Sent, s => Assert.Same(message, s.Message));
    }

    [Fact]
    public void BroadcastSystemMessage_SkipsGivenMember()
    {
        GroupInfo group = MakeGroup(A, B, C);

        _groups.BroadcastSystemMessage(group, GroupMessages.GroupDisbanded, skipAccountId: C);

        Assert.Equal(new[] { A, B }, _notifier.SystemMessages.Select(s => s.AccountId));
        Assert.All(_notifier.SystemMessages, s => Assert.Same(GroupMessages.GroupDisbanded, s.Message));
    }
}
