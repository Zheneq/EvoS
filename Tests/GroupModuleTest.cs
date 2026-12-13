using System.Net;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="GroupModule"/> handlers.
/// Joined to [Collection("ClientNotifierSeam")] because <see cref="GroupManager"/> state is
/// process-global and other tests in the collection also mutate it;
/// serializing them avoids cross-talk.
/// </summary>
[Collection("ClientNotifierSeam")]
public class GroupModuleTest : EvosTest
{
    private readonly TestLobby _lobby = new();

    public GroupModuleTest(ITestOutputHelper output) : base(output)
    {
    }

    private (GroupModule module, RecordingClientConnection conn, CapturingRegistry registry)
        MakeModule(long accountId)
    {
        var conn = _lobby.Connect(accountId);
        var module = _lobby.GroupModule(conn);
        var registry = new CapturingRegistry();
        module.Register(registry);
        return (module, conn, registry);
    }

    // Helper: assert that a LocalizationPayload has the expected Term and Context.
    // LocalizationPayload does not override Equals, so we compare fields directly.
    private static void AssertLocalization(LocalizationPayload payload, string expectedTerm, string expectedContext)
    {
        Assert.NotNull(payload);
        Assert.Equal(expectedTerm, payload.Term);
        Assert.Equal(expectedContext, payload.Context);
    }

    // Case 1: GroupPromoteRequest while solo → Success = false, NotInGroupMember
    [Fact]
    public void GroupPromote_WhileSolo_ReturnsNotInGroupMember()
    {
        long accountId = TestIds.Next();
        _lobby.Groups.CreateGroup(accountId);
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new GroupPromoteRequest
        {
            Name = "SomePlayer#0001",
            RequestId = 1
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<GroupPromoteResponse>(conn.Sent[0]);
        Assert.False(response.Success);
        AssertLocalization(response.LocalizedFailure, "NotInGroupMember", "GroupManager");
    }

    // Case 2: GroupKickRequest while solo → Success = false, NotInGroupMember
    [Fact]
    public void GroupKick_WhileSolo_ReturnsNotInGroupMember()
    {
        long accountId = TestIds.Next();
        _lobby.Groups.CreateGroup(accountId);
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new GroupKickRequest
        {
            MemberName = "SomePlayer#0001",
            RequestId = 2
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<GroupKickResponse>(conn.Sent[0]);
        Assert.False(response.Success);
        AssertLocalization(response.LocalizedFailure, "NotInGroupMember", "GroupManager");
    }

    // Case 3: GroupInviteRequest for unknown handle → Success = false, PlayerNotFound, exactly one response
    [Fact]
    public void GroupInvite_UnknownHandle_PlayerNotFoundFailure()
    {
        long accountId = TestIds.Next();
        _lobby.Groups.CreateGroup(accountId);
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new GroupInviteRequest
        {
            FriendHandle = "NoSuchPlayer#9999",
            RequestId = 3
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<GroupInviteResponse>(conn.Sent[0]);
        Assert.False(response.Success);
        AssertLocalization(response.LocalizedFailure, "PlayerNotFound", "Invite");
    }

    // Case 3b: GroupInviteRequest without a handle → Success = false, PlayerNotFound, exactly one response
    [Fact]
    public void GroupInvite_NullHandle_PlayerNotFoundFailure()
    {
        long accountId = TestIds.Next();
        _lobby.Groups.CreateGroup(accountId);
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new GroupInviteRequest
        {
            FriendHandle = null,
            RequestId = 3
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<GroupInviteResponse>(conn.Sent[0]);
        Assert.False(response.Success);
        AssertLocalization(response.LocalizedFailure, "PlayerNotFound", "Invite");
    }

    // Case 4: GroupJoinRequest for unknown handle → PlayerNotFound failure
    [Fact]
    public void GroupJoin_UnknownHandle_PlayerNotFoundFailure()
    {
        long accountId = TestIds.Next();
        _lobby.Groups.CreateGroup(accountId);
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new GroupJoinRequest
        {
            FriendHandle = "NoSuchPlayer#9999",
            RequestId = 4
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<GroupJoinResponse>(conn.Sent[0]);
        Assert.False(response.Success);
        AssertLocalization(response.LocalizedFailure, "PlayerNotFound", "Invite");
    }

    // Case 5: GroupLeaveRequest → player ends up solo, FriendListRefreshes == 1
    [Fact]
    public void GroupLeave_PlayerEndsSolo_FriendListRefreshed()
    {
        long accountId = TestIds.Next();
        _lobby.Groups.CreateGroup(accountId);
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new GroupLeaveRequest { RequestId = 5 });

        Assert.True(_lobby.Groups.GetPlayerGroup(accountId)?.IsSolo() ?? false);
        Assert.Equal(1, conn.FriendListRefreshes);
    }

    // Case 6: GroupConfirmationResponse with unknown confirmation number while in a solo group
    //         → exactly one system message recorded (invite-expired path)
    [Fact]
    public void GroupConfirmation_UnknownConfirmationNumber_OneSystemMessage()
    {
        long accountId = TestIds.Next();
        _lobby.Groups.CreateGroup(accountId);
        var (_, conn, registry) = MakeModule(accountId);

        // Use GroupId = -1 (won't match the player's actual group) so we hit the
        // FailedToJoinGroupInviteExpired branch.
        registry.Dispatch(new GroupConfirmationResponse
        {
            ConfirmationNumber = -9999L,
            GroupId = -1L,
            JoinerAccountId = 0L,
            RequestId = 6
        });

        Assert.Single(conn.SystemMessages);
        Assert.Empty(conn.Sent);
    }

    // ---- Kicks, on a group manager of the test's own ----

    private const long Leader = 1;
    private const long Member = 2;
    private const long Kicked = 3;

    // A group of the leader, the member and the player to kick, all online. Forgets the notifications this sends.
    private static (IGroupRegistry groups, RecordingClientNotifier notifier, FakeSessionRegistry sessions, GroupInfo group)
        MakeOwnGroup()
    {
        FakeSessionRegistry sessions = new();
        RecordingClientNotifier notifier = new();
        IGroupRegistry groups = new GroupManager(sessions, notifier, Mock.Of<AccountDao>(), TimeProvider.System);
        foreach (long accountId in new[] { Leader, Member, Kicked })
        {
            sessions.StartSession(new RecordingClientConnection { AccountId = accountId, Handle = $"player#{accountId}" });
        }
        GroupInfo group = groups.GetPlayerGroup(Leader);
        groups.JoinGroup(group.GroupId, Member);
        groups.JoinGroup(group.GroupId, Kicked);
        notifier.ClearRecorded();
        return (groups, notifier, sessions, group);
    }

    private static GroupKickResponse Kick(IGroupRegistry groups, FakeSessionRegistry sessions, string memberName)
    {
        RecordingClientConnection leaderConn = (RecordingClientConnection)sessions.GetClientConnection(Leader)!;
        CapturingRegistry registry = new();
        new GroupModule(leaderConn, sessions, groups, Mock.Of<IGameRegistry>(),
            new GameTypeAvailabilityManager(new RecordingClientNotifier(), TestSubTypeFiles.Catalog())).Register(registry);

        registry.Dispatch(new GroupKickRequest { MemberName = memberName, RequestId = 7 });

        return Assert.IsType<GroupKickResponse>(Assert.Single(leaderConn.Sent));
    }

    [Fact]
    public void GroupKick_Member_MovedToSoloGroup_OthersToldOnce()
    {
        var (groups, notifier, sessions, group) = MakeOwnGroup();

        GroupKickResponse response = Kick(groups, sessions, $"player#{Kicked}");

        Assert.True(response.Success);
        Assert.Null(response.LocalizedFailure);
        Assert.Equal(new[] { Leader, Member }, group.Members);
        Assert.Equal(new[] { Kicked }, groups.GetPlayerGroup(Kicked).Members);
        // Until 2026-11-15 the handler sent it a second time
        foreach (long accountId in new[] { Leader, Member })
        {
            var (_, message) = Assert.Single(notifier.SystemMessages, m => m.AccountId == accountId);
            Assert.Equal("MemberKickedFromGroup", message.Term);
        }
    }

    // ---- Blocked from managing the group (GameTypeAvailabilityManager), on the test's own group ----

    private const string BlockReason = "a tournament match";
    private const string BlockedMessage = "You cannot manage your group due to a tournament match.";

    private static GameTypeAvailabilityManager BlockGroupManagement(params long[] accountIds)
    {
        GameTypeAvailabilityManager availability = new(new RecordingClientNotifier(), TestSubTypeFiles.Catalog());
        foreach (long accountId in accountIds)
        {
            availability.Block(accountId, "event", BlockReason, DisableFlags.GroupManagement);
        }
        return availability;
    }

    // Dispatches the request from the player's connection; returns the connection
    private static RecordingClientConnection DispatchFrom<T>(long accountId, IGroupRegistry groups,
        FakeSessionRegistry sessions, GameTypeAvailabilityManager availability, T request) where T : WebSocketMessage
    {
        RecordingClientConnection conn = (RecordingClientConnection)sessions.GetClientConnection(accountId)!;
        CapturingRegistry registry = new();
        new GroupModule(conn, sessions, groups, Mock.Of<IGameRegistry>(), availability).Register(registry);
        registry.Dispatch(request);
        return conn;
    }

    [Fact]
    public void GroupPromote_Blocked_FailsAndKeepsLeader()
    {
        var (groups, _, sessions, group) = MakeOwnGroup();

        RecordingClientConnection conn = DispatchFrom(Leader, groups, sessions, BlockGroupManagement(Leader),
            new GroupPromoteRequest { Name = $"player#{Member}", RequestId = 8 });

        GroupPromoteResponse response = Assert.IsType<GroupPromoteResponse>(Assert.Single(conn.Sent));
        Assert.False(response.Success);
        Assert.Null(response.LocalizedFailure);
        Assert.Equal(Leader, group.Leader);
        Assert.Equal([BlockedMessage], conn.TextSystemMessages);
    }

    [Fact]
    public void GroupKick_Blocked_FailsAndKeepsMember()
    {
        var (groups, notifier, sessions, group) = MakeOwnGroup();

        RecordingClientConnection conn = DispatchFrom(Leader, groups, sessions, BlockGroupManagement(Leader),
            new GroupKickRequest { MemberName = $"player#{Kicked}", RequestId = 9 });

        GroupKickResponse response = Assert.IsType<GroupKickResponse>(Assert.Single(conn.Sent));
        Assert.False(response.Success);
        Assert.Null(response.LocalizedFailure);
        Assert.Equal(new[] { Leader, Member, Kicked }, group.Members);
        Assert.Empty(notifier.SystemMessages);
        Assert.Equal([BlockedMessage], conn.TextSystemMessages);
    }

    [Fact]
    public void GroupLeave_Blocked_StaysInGroup()
    {
        var (groups, _, sessions, group) = MakeOwnGroup();

        RecordingClientConnection conn = DispatchFrom(Member, groups, sessions, BlockGroupManagement(Member),
            new GroupLeaveRequest { RequestId = 10 });

        Assert.Equal(new[] { Leader, Member, Kicked }, group.Members);
        Assert.Equal(0, conn.FriendListRefreshes);
        Assert.Equal([BlockedMessage], conn.TextSystemMessages);
    }

    [Fact]
    public void GroupInvite_Blocked_FailsAndSendsNoInvite()
    {
        var (groups, _, sessions, _) = MakeOwnGroup();
        long inviteeId = TestIds.Next();
        DB.Get().LoginDao.Save(new LoginDao.LoginEntry
        {
            AccountId = inviteeId,
            Username = $"invitee{inviteeId}",
            Salt = "",
            Hash = "",
        });
        RecordingClientConnection invitee = sessions.StartSession(inviteeId);

        RecordingClientConnection conn = DispatchFrom(Leader, groups, sessions, BlockGroupManagement(Leader),
            new GroupInviteRequest { FriendHandle = $"invitee{inviteeId}#{inviteeId}", RequestId = 11 });

        GroupInviteResponse response = Assert.IsType<GroupInviteResponse>(Assert.Single(conn.Sent));
        Assert.False(response.Success);
        Assert.Null(response.LocalizedFailure);
        Assert.Empty(invitee.Sent);
        Assert.Equal([BlockedMessage], conn.TextSystemMessages);
    }

    [Fact]
    public void GroupJoin_Blocked_FailsAndSendsNoRequest()
    {
        var (groups, _, sessions, _) = MakeOwnGroup();
        long joinerId = TestIds.Next();
        sessions.StartSession(joinerId);
        RecordingClientConnection leader = (RecordingClientConnection)sessions.GetClientConnection(Leader)!;

        RecordingClientConnection conn = DispatchFrom(joinerId, groups, sessions, BlockGroupManagement(joinerId),
            new GroupJoinRequest { FriendHandle = $"player#{Leader}", RequestId = 12 });

        GroupJoinResponse response = Assert.IsType<GroupJoinResponse>(Assert.Single(conn.Sent));
        Assert.False(response.Success);
        Assert.Null(response.LocalizedFailure);
        Assert.Empty(leader.Sent);
        Assert.Equal([BlockedMessage], conn.TextSystemMessages);
    }

    private static long InviteToGroup(IGroupRegistry groups, GroupInfo group, long inviteeId)
    {
        return groups.CreateGroupRequest(Leader, inviteeId, group.GroupId,
            GroupConfirmationRequest.JoinType.InviteToFormGroup, TimeSpan.FromMinutes(1));
    }

    // The invitation is used up, so it will not expire: the leader, who is waiting on it, is told
    [Fact]
    public void GroupInviteAccepted_Blocked_StaysSoloAndLeaderTold()
    {
        var (groups, _, sessions, group) = MakeOwnGroup();
        long inviteeId = TestIds.Next();
        sessions.StartSession(new RecordingClientConnection { AccountId = inviteeId, Handle = $"player#{inviteeId}" });
        long confirmationNumber = InviteToGroup(groups, group, inviteeId);
        RecordingClientConnection leader = (RecordingClientConnection)sessions.GetClientConnection(Leader)!;

        RecordingClientConnection conn = DispatchFrom(inviteeId, groups, sessions, BlockGroupManagement(inviteeId),
            new GroupConfirmationResponse
            {
                ConfirmationNumber = confirmationNumber,
                GroupId = group.GroupId,
                JoinerAccountId = inviteeId,
                Acceptance = GroupInviteResponseType.PlayerAccepted,
                RequestId = 13
            });

        Assert.Equal(new[] { Leader, Member, Kicked }, group.Members);
        Assert.Equal([inviteeId], groups.GetPlayerGroup(inviteeId).Members);
        Assert.Equal([BlockedMessage], conn.TextSystemMessages);
        Assert.Equal(
            [$"player#{inviteeId} accepted your invitation, but cannot manage their group due to {BlockReason}."],
            leader.TextSystemMessages);
    }

    // As above, for a request to join answered by a blocked leader
    [Fact]
    public void GroupJoinRequestAccepted_Blocked_StaysSoloAndRequesterTold()
    {
        var (groups, _, sessions, group) = MakeOwnGroup();
        long joinerId = TestIds.Next();
        RecordingClientConnection joiner = sessions.StartSession(
            new RecordingClientConnection { AccountId = joinerId, Handle = $"player#{joinerId}" });
        long confirmationNumber = groups.CreateGroupRequest(joinerId, Leader, group.GroupId,
            GroupConfirmationRequest.JoinType.RequestToJoinGroup, TimeSpan.FromMinutes(1));

        RecordingClientConnection conn = DispatchFrom(Leader, groups, sessions, BlockGroupManagement(Leader),
            new GroupConfirmationResponse
            {
                ConfirmationNumber = confirmationNumber,
                GroupId = group.GroupId,
                JoinerAccountId = joinerId,
                Acceptance = GroupInviteResponseType.PlayerAccepted,
                RequestId = 17
            });

        Assert.Equal(new[] { Leader, Member, Kicked }, group.Members);
        Assert.Equal([joinerId], groups.GetPlayerGroup(joinerId).Members);
        Assert.Equal([BlockedMessage], conn.TextSystemMessages);
        Assert.Equal(
            [$"player#{Leader} accepted your request, but cannot manage their group due to {BlockReason}."],
            joiner.TextSystemMessages);
    }

    // The leader was blocked after inviting: accepting would bring the invitee into their group
    [Fact]
    public void GroupInviteAccepted_InviterBlocked_StaysSolo()
    {
        var (groups, _, sessions, group) = MakeOwnGroup();
        long inviteeId = TestIds.Next();
        sessions.StartSession(new RecordingClientConnection { AccountId = inviteeId, Handle = $"player#{inviteeId}" });
        long confirmationNumber = InviteToGroup(groups, group, inviteeId);
        RecordingClientConnection leader = (RecordingClientConnection)sessions.GetClientConnection(Leader)!;

        RecordingClientConnection conn = DispatchFrom(inviteeId, groups, sessions, BlockGroupManagement(Leader),
            new GroupConfirmationResponse
            {
                ConfirmationNumber = confirmationNumber,
                GroupId = group.GroupId,
                JoinerAccountId = inviteeId,
                Acceptance = GroupInviteResponseType.PlayerAccepted,
                RequestId = 15
            });

        Assert.Equal(new[] { Leader, Member, Kicked }, group.Members);
        Assert.Equal([inviteeId], groups.GetPlayerGroup(inviteeId).Members);
        Assert.Equal([$"player#{Leader} cannot manage their group due to {BlockReason}."], conn.TextSystemMessages);
        Assert.Equal(
            [$"player#{inviteeId} accepted your invitation, but you cannot manage your group due to {BlockReason}."],
            leader.TextSystemMessages);
    }

    // The player was blocked after asking to join: accepting would take them out of their group
    [Fact]
    public void GroupJoinRequestAccepted_RequesterBlocked_StaysSolo()
    {
        var (groups, _, sessions, group) = MakeOwnGroup();
        long joinerId = TestIds.Next();
        RecordingClientConnection joiner = sessions.StartSession(
            new RecordingClientConnection { AccountId = joinerId, Handle = $"player#{joinerId}" });
        long confirmationNumber = groups.CreateGroupRequest(joinerId, Leader, group.GroupId,
            GroupConfirmationRequest.JoinType.RequestToJoinGroup, TimeSpan.FromMinutes(1));

        RecordingClientConnection conn = DispatchFrom(Leader, groups, sessions, BlockGroupManagement(joinerId),
            new GroupConfirmationResponse
            {
                ConfirmationNumber = confirmationNumber,
                GroupId = group.GroupId,
                JoinerAccountId = joinerId,
                Acceptance = GroupInviteResponseType.PlayerAccepted,
                RequestId = 16
            });

        Assert.Equal(new[] { Leader, Member, Kicked }, group.Members);
        Assert.Equal([joinerId], groups.GetPlayerGroup(joinerId).Members);
        Assert.Equal([$"player#{joinerId} cannot manage their group due to {BlockReason}."], conn.TextSystemMessages);
        Assert.Equal(
            [$"player#{Leader} accepted your request, but you cannot manage your group due to {BlockReason}."],
            joiner.TextSystemMessages);
    }

    // Turning an invite down changes no group, so it is allowed
    [Fact]
    public void GroupInviteRejected_Blocked_LeaderTold()
    {
        var (groups, notifier, sessions, group) = MakeOwnGroup();
        long inviteeId = TestIds.Next();
        sessions.StartSession(inviteeId);
        long confirmationNumber = InviteToGroup(groups, group, inviteeId);
        notifier.ClearRecorded();

        RecordingClientConnection conn = DispatchFrom(inviteeId, groups, sessions, BlockGroupManagement(inviteeId),
            new GroupConfirmationResponse
            {
                ConfirmationNumber = confirmationNumber,
                GroupId = group.GroupId,
                JoinerAccountId = inviteeId,
                Acceptance = GroupInviteResponseType.PlayerRejected,
                RequestId = 14
            });

        Assert.Contains(notifier.SystemMessages, m => m.AccountId == Leader && m.Message.Term == "RejectedGroupInvite");
        Assert.Empty(conn.TextSystemMessages);
    }

    [Fact]
    public void GroupPromote_OtherBlocks_Promoted()
    {
        var (groups, _, sessions, group) = MakeOwnGroup();
        GameTypeAvailabilityManager availability = new(new RecordingClientNotifier(), TestSubTypeFiles.Catalog());
        availability.Block(Leader, "event", BlockReason, DisableFlags.Games);

        RecordingClientConnection conn = DispatchFrom(Leader, groups, sessions, availability,
            new GroupPromoteRequest { Name = $"player#{Member}", RequestId = 15 });

        Assert.True(Assert.IsType<GroupPromoteResponse>(Assert.Single(conn.Sent)).Success);
        Assert.Equal(Member, group.Leader);
        Assert.Empty(conn.TextSystemMessages);
    }

    [Fact]
    public void GroupKick_PlayerInAnotherGroup_PlayerIsNotInGroup()
    {
        var (groups, notifier, sessions, group) = MakeOwnGroup();
        groups.CreateGroup(Kicked);
        GroupInfo otherGroup = groups.GetPlayerGroup(Kicked);
        notifier.ClearRecorded();

        GroupKickResponse response = Kick(groups, sessions, $"player#{Kicked}");

        Assert.False(response.Success);
        AssertLocalization(response.LocalizedFailure, "PlayerIsNotInGroup", "GroupManager");
        Assert.Equal(new[] { Leader, Member }, group.Members);
        Assert.Same(otherGroup, groups.GetPlayerGroup(Kicked));
        Assert.Empty(notifier.SystemMessages);
    }

    // ---- Another player going offline while the handler runs ----
    // A disconnect takes the player's connection away, then their group (ISessionRegistry.OnSessionEnded), so a
    // handler that found them a moment ago may find either one gone. The registries are mocks, set up in that state.

    private readonly Mock<ISessionRegistry> _sessions = new();
    private readonly Mock<IGroupRegistry> _groups = new();

    // An account the handlers can read from the database
    private static long MakeDbAccount()
    {
        long accountId = TestIds.Next();
        DB.Get().AccountDao.CreateAccount(TestAccountHelper.MakeAccount(accountId, $"player{accountId}", 1500, 0, "elo"));
        return accountId;
    }

    // The members' group as the mock group registry reports it, led by the first one
    private GroupInfo MockGroup(params long[] members)
    {
        GroupInfo group = new GroupInfo(members[0]);
        foreach (long member in members)
        {
            group.AddPlayer(member);
            _groups.Setup(groups => groups.GetPlayerGroup(member)).Returns(group);
        }
        return group;
    }

    private CapturingRegistry MakeModuleOverMocks(RecordingClientConnection conn)
    {
        CapturingRegistry registry = new();
        new GroupModule(conn, _sessions.Object, _groups.Object, Mock.Of<IGameRegistry>(),
            new GameTypeAvailabilityManager(new RecordingClientNotifier(), TestSubTypeFiles.Catalog())).Register(registry);
        return registry;
    }

    // Online in the global session manager, where InviteRules looks invitees up; returns the handle that finds them
    private string LogInInvitee(long accountId)
    {
        DB.Get().LoginDao.Save(new LoginDao.LoginEntry
        {
            AccountId = accountId,
            Username = $"player{accountId}",
            Salt = "",
            Hash = "",
        });
        LobbySessionInfo session = _lobby.Sessions.CreateSession(accountId, null, IPAddress.Loopback, hasLiveGame: false);
        _lobby.Sessions.OnPlayerConnect(_lobby.Connect(accountId), new RegisterGameClientRequest
        {
            SessionInfo = new LobbySessionInfo { AccountId = accountId, SessionToken = session.SessionToken }
        });
        return $"player{accountId}#{accountId}";
    }

    // Online when the invite checks looked, out of their group when the handler looks it up
    [Fact]
    public void GroupInvite_InviteeWentOffline_PlayerNotFound()
    {
        long me = MakeDbAccount();
        long invitee = MakeDbAccount();
        string handle = LogInInvitee(invitee);
        MockGroup(me);
        RecordingClientConnection conn = _lobby.Connect(me);

        MakeModuleOverMocks(conn).Dispatch(new GroupInviteRequest { FriendHandle = handle, RequestId = 1 });

        GroupInviteResponse response = Assert.IsType<GroupInviteResponse>(Assert.Single(conn.Sent));
        Assert.False(response.Success);
        AssertLocalization(response.LocalizedFailure, "PlayerNotFound", "Invite");
    }

    // A member's invite is a suggestion to the leader, whose connection is gone while they are still in the group
    [Fact]
    public void GroupInvite_SuggestionToLeaderWhoWentOffline_LeaderLoggedOff()
    {
        long leader = MakeDbAccount();
        long me = MakeDbAccount();
        long invitee = MakeDbAccount();
        string handle = LogInInvitee(invitee);
        MockGroup(leader, me);
        MockGroup(invitee);
        RecordingClientConnection conn = _lobby.Connect(me);

        MakeModuleOverMocks(conn).Dispatch(new GroupInviteRequest { FriendHandle = handle, RequestId = 1 });

        GroupInviteResponse response = Assert.IsType<GroupInviteResponse>(Assert.Single(conn.Sent));
        Assert.False(response.Success);
        AssertLocalization(response.LocalizedFailure, "LeaderLoggedOff", "Invite");
        _groups.Verify(
            groups => groups.BroadcastSystemMessage(
                It.IsAny<GroupInfo>(), It.IsAny<LocalizationPayload>(), It.IsAny<long>()),
            Times.Never);
    }

    // Found by handle, out of their group when the handler looks it up
    [Fact]
    public void GroupJoin_FriendWentOffline_PlayerNotFound()
    {
        long me = MakeDbAccount();
        long friend = MakeDbAccount();
        MockGroup(me);
        _sessions.Setup(sessions => sessions.GetOnlinePlayerByHandleOrUsername("friend#1")).Returns(friend);
        RecordingClientConnection conn = _lobby.Connect(me);

        MakeModuleOverMocks(conn).Dispatch(new GroupJoinRequest { FriendHandle = "friend#1", RequestId = 1 });

        GroupJoinResponse response = Assert.IsType<GroupJoinResponse>(Assert.Single(conn.Sent));
        Assert.False(response.Success);
        AssertLocalization(response.LocalizedFailure, "PlayerNotFound", "Invite");
    }

    // The request goes to the leader of the friend's group, whose connection is gone while they are still in it
    [Fact]
    public void GroupJoin_FriendsLeaderWentOffline_LeaderLoggedOff()
    {
        long me = MakeDbAccount();
        long leader = MakeDbAccount();
        long friend = MakeDbAccount();
        MockGroup(me);
        MockGroup(leader, friend);
        _sessions.Setup(sessions => sessions.GetOnlinePlayerByHandleOrUsername("friend#1")).Returns(friend);
        _sessions.Setup(sessions => sessions.GetClientConnection(friend)).Returns(_lobby.Connect(friend));
        RecordingClientConnection conn = _lobby.Connect(me);

        MakeModuleOverMocks(conn).Dispatch(new GroupJoinRequest { FriendHandle = "friend#1", RequestId = 1 });

        GroupJoinResponse response = Assert.IsType<GroupJoinResponse>(Assert.Single(conn.Sent));
        Assert.False(response.Success);
        AssertLocalization(response.LocalizedFailure, "LeaderLoggedOff", "Invite");
        _groups.Verify(
            groups => groups.CreateGroupRequest(
                It.IsAny<long>(), It.IsAny<long>(), It.IsAny<long>(),
                It.IsAny<GroupConfirmationRequest.JoinType>(), It.IsAny<TimeSpan>()),
            Times.Never);
    }

    // The inviter's connection is still there, their group is gone already
    [Fact]
    public void GroupConfirmation_InviterWentOffline_CreatorOffline()
    {
        long inviter = TestIds.Next();
        long me = TestIds.Next();
        MockGroup(me);
        _groups.Setup(groups => groups.PopGroupRequest(5)).Returns(new GroupRequestInfo(
            5, inviter, me, inviter, GroupConfirmationRequest.JoinType.InviteToFormGroup, DateTime.UtcNow.AddMinutes(1)));
        _sessions.Setup(sessions => sessions.GetClientConnection(inviter)).Returns(_lobby.Connect(inviter));
        RecordingClientConnection conn = _lobby.Connect(me);

        MakeModuleOverMocks(conn).Dispatch(new GroupConfirmationResponse
        {
            ConfirmationNumber = 5,
            GroupId = inviter,
            JoinerAccountId = me,
            Acceptance = GroupInviteResponseType.PlayerAccepted,
            RequestId = 1
        });

        AssertLocalization(Assert.Single(conn.SystemMessages), "FailedToJoinGroupError", "GroupInvite");
        _groups.Verify(groups => groups.JoinGroup(It.IsAny<long>(), It.IsAny<long>()), Times.Never);
    }
}
