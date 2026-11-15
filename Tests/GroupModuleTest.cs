using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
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

    // Use unique per-test AccountIds to avoid cross-test interference.
    private static long UniqueId() => (long)(Guid.NewGuid().GetHashCode() & 0x7FFFFFFF) + 2_000_000L;

    /// <summary>
    /// Minimal IHandlerRegistry that lets tests dispatch messages directly into a module.
    /// </summary>
    private sealed class CapturingRegistry : IHandlerRegistry
    {
        private readonly Dictionary<Type, Action<WebSocketMessage>> _handlers = new();

        void IHandlerRegistry.Register<T>(Action<T> handler)
        {
            _handlers[typeof(T)] = msg => handler((T)msg);
        }

        public void Dispatch<T>(T message) where T : WebSocketMessage
        {
            if (_handlers.TryGetValue(typeof(T), out var handler))
                handler(message);
            else
                throw new InvalidOperationException($"No handler registered for {typeof(T).Name}");
        }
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
        long accountId = UniqueId();
        GroupManager.CreateGroup(accountId);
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
        long accountId = UniqueId();
        GroupManager.CreateGroup(accountId);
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
        long accountId = UniqueId();
        GroupManager.CreateGroup(accountId);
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
        long accountId = UniqueId();
        GroupManager.CreateGroup(accountId);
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
        long accountId = UniqueId();
        GroupManager.CreateGroup(accountId);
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
        long accountId = UniqueId();
        GroupManager.CreateGroup(accountId);
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new GroupLeaveRequest { RequestId = 5 });

        Assert.True(GroupManager.GetPlayerGroup(accountId)?.IsSolo() ?? false);
        Assert.Equal(1, conn.FriendListRefreshes);
    }

    // Case 6: GroupConfirmationResponse with unknown confirmation number while in a solo group
    //         → exactly one system message recorded (invite-expired path)
    [Fact]
    public void GroupConfirmation_UnknownConfirmationNumber_OneSystemMessage()
    {
        long accountId = UniqueId();
        GroupManager.CreateGroup(accountId);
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
        new GroupModule(leaderConn, sessions, groups, Mock.Of<IGameRegistry>()).Register(registry);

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
}
