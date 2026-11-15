using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Session;
using EvoS.Framework;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// "An online player is in exactly one group", as code outside the group manager sees it, including code that the
/// manager's own notifications run. Here every notification looks the player's group up, which the real connections
/// do in some of theirs (<see cref="GroupManagerConnectionTest"/> runs those). The fallback in
/// <c>GetPlayerGroup</c>, which creates a group for an online player without one and logs an error, must then never
/// run in the middle of a change.
/// </summary>
public class GroupManagerInvariantTest : EvosTest
{
    // Unique to this class: the check for logged errors looks for these ids, and other classes run in parallel.
    // Enough for a full group and one more player.
    private static readonly long[] Accounts = [9_500_101, 9_500_102, 9_500_103, 9_500_104, 9_500_105, 9_500_106];
    private static readonly long A = Accounts[0];
    private static readonly long B = Accounts[1];
    private static readonly long C = Accounts[2];

    // What the fallback logs. A failed join logs an error about the player as well.
    private const string FallbackError = "wasn't in any group";

    private readonly FakeSessionRegistry _sessions = new();
    private readonly LookupNotifier _notifier;
    private readonly IGroupRegistry _groups;

    public GroupManagerInvariantTest(ITestOutputHelper output) : base(output)
    {
        // In the global DB, where system messages and log lines look the handle up
        foreach (long accountId in Accounts)
        {
            DB.Get().AccountDao.CreateAccount(
                TestAccountHelper.MakeAccount(accountId, $"groupinv{accountId}", 1500, 0, "elo"));
        }
        _notifier = new LookupNotifier(_sessions);
        _groups = new GroupManager(_sessions, _notifier, DB.Get().AccountDao, TimeProvider.System);
        _notifier.Groups = _groups;
    }

    /// <summary>
    /// Looks the account's group up on every call, as a connection refreshing its group does, and keeps what it found
    /// </summary>
    private sealed class LookupNotifier(ISessionRegistry sessions) : IClientNotifier
    {
        private readonly Lock _lock = new();
        private List<(long AccountId, GroupInfo? Group)> _lookups = [];

        public IGroupRegistry Groups { get; set; } = null!;

        public List<(long AccountId, GroupInfo? Group)> TakeLookups()
        {
            lock (_lock)
            {
                List<(long AccountId, GroupInfo? Group)> lookups = _lookups;
                _lookups = [];
                return lookups;
            }
        }

        // Not a lookup. The group manager asks the session registry instead.
        public bool IsOnline(long accountId) => sessions.GetClientConnection(accountId) is not null;

        public void Send(long accountId, WebSocketMessage message) => LookUp(accountId);
        public void SendSystemMessage(long accountId, LocalizationPayload message) => LookUp(accountId);
        public void SendSystemMessage(long accountId, string text) => LookUp(accountId);
        public void MarkFriendListForUpdate(long accountId) => LookUp(accountId);
        public void RefreshFriendList(long accountId) => LookUp(accountId);
        public void BroadcastRefreshGroup(long accountId, bool resetReadyState) => LookUp(accountId);
        public void RefreshGroup(long accountId) => LookUp(accountId);

        private void LookUp(long accountId)
        {
            GroupInfo? group = Groups.GetPlayerGroup(accountId);
            lock (_lock)
            {
                _lookups.Add((accountId, group));
            }
        }
    }

    // A group led by the first player, the others joining in order, all of them online. Formed while they are offline,
    // so that the fallback cannot run before the change under test, then each gets a connection.
    private GroupInfo MakeOnlineGroup(params long[] members)
    {
        _groups.CreateGroup(members[0]);
        long groupId = _groups.GetGroupID(members[0]);
        foreach (long member in members.Skip(1))
        {
            _groups.JoinGroup(groupId, member);
        }
        foreach (long member in members)
        {
            _sessions.Attach(new RecordingClientConnection { AccountId = member });
        }
        return _groups.GetGroup(groupId);
    }

    // Runs a group change, then checks that it threw nothing, that the fallback did not run, that every lookup its
    // notifications made found a group the player is still in once the change is complete, and that the groups are
    // consistent
    private void Change(Action action)
    {
        _notifier.TakeLookups();
        using (LogCapture log = new())
        {
            action();
            Assert.DoesNotContain(log.ErrorsAbout(Accounts), e => e.RenderedMessage.Contains(FallbackError));
        }

        List<(long AccountId, GroupInfo? Group)> lookups = _notifier.TakeLookups();
        Assert.NotEmpty(lookups);
        foreach (var (accountId, group) in
                 lookups.Where(l => _sessions.GetClientConnection(l.AccountId) is not null))
        {
            Assert.NotNull(group);
            Assert.Contains(accountId, group.Members);
        }
        GroupInvariants.AssertConsistent(_groups, _sessions.GetOnlinePlayers());
    }

    [Fact]
    public void Join()
    {
        GroupInfo group = MakeOnlineGroup(A, B);
        MakeOnlineGroup(C);

        Change(() => _groups.JoinGroup(group.GroupId, C));

        Assert.Equal(new[] { A, B, C }, group.Members);
    }

    // What HandleGroupLeaveRequest does
    [Fact]
    public void LeaveToSoloGroup()
    {
        GroupInfo group = MakeOnlineGroup(A, B, C);

        Change(() => _groups.CreateGroup(C));

        Assert.Equal(new[] { A, B }, group.Members);
        Assert.Equal(new[] { C }, _groups.GetPlayerGroup(C).Members);
    }

    [Fact]
    public void Kick()
    {
        GroupInfo group = MakeOnlineGroup(A, B, C);

        Change(() => _groups.KickMember(group.GroupId, C));

        Assert.Equal(new[] { A, B }, group.Members);
        Assert.Equal(new[] { C }, _groups.GetPlayerGroup(C).Members);
    }

    [Fact]
    public void FailedJoin_FullGroup()
    {
        long[] members = Accounts.Take(LobbyConfiguration.GetMaxGroupSize()).ToArray();
        long joiner = Accounts[members.Length];
        GroupInfo group = MakeOnlineGroup(members);
        long soloGroupId = MakeOnlineGroup(joiner).GroupId;

        Change(() => _groups.JoinGroup(group.GroupId, joiner));

        Assert.Equal(members, group.Members);
        GroupInfo joinerGroup = _groups.GetPlayerGroup(joiner);
        Assert.NotEqual(soloGroupId, joinerGroup.GroupId);
        Assert.Equal(new[] { joiner }, joinerGroup.Members);
    }

    // The group was disbanded after the player was invited to it
    [Fact]
    public void FailedJoin_DisbandedGroup()
    {
        long soloGroupId = MakeOnlineGroup(A).GroupId;
        _groups.CreateGroup(B);
        long disbandedGroupId = _groups.GetGroupID(B);
        _groups.CreateGroup(B); // offline, so that the fallback cannot run
        Assert.Null(_groups.GetGroup(disbandedGroupId));

        Change(() => _groups.JoinGroup(disbandedGroupId, A));

        GroupInfo group = _groups.GetPlayerGroup(A);
        Assert.NotEqual(soloGroupId, group.GroupId);
        Assert.Equal(new[] { A }, group.Members);
    }

    // The previous connection is still registered while the session starts, so the player is online throughout
    [Fact]
    public void SessionStart_InAGroup()
    {
        GroupInfo group = MakeOnlineGroup(A, B);

        Change(() => _sessions.StartSession(B));

        Assert.Equal(new[] { A }, group.Members);
        GroupInfo newGroup = _groups.GetPlayerGroup(B);
        Assert.NotEqual(group.GroupId, newGroup.GroupId);
        Assert.Equal(new[] { B }, newGroup.Members);
    }

    // A state that should not happen: online, but no session started
    [Fact]
    public void Fallback_OnlinePlayerWithoutGroup_GetsSoloGroupOnce()
    {
        _sessions.Attach(new RecordingClientConnection { AccountId = A });

        using LogCapture log = new();
        GroupInfo group = _groups.GetPlayerGroup(A);

        Assert.NotNull(group);
        Assert.Equal(new[] { A }, group.Members);
        Assert.Equal(GroupInfo.DefaultGameType, group.SelectedGameType);
        Assert.Equal(group.GroupId, _groups.GetGroupID(A));
        Assert.Single(log.ErrorsAbout(A), e => e.RenderedMessage.Contains(FallbackError));

        Assert.Same(group, _groups.GetPlayerGroup(A));
        Assert.Single(log.ErrorsAbout(A), e => e.RenderedMessage.Contains(FallbackError));
    }

    // A player is never without a group in the middle of a move, so a lookup from another thread never needs the
    // fallback
    [Fact]
    public async Task Fallback_LookupsDuringMoves_NeverRun()
    {
        FakeSessionRegistry sessions = new();
        IGroupRegistry groups = new GroupManager(
            sessions, new RecordingClientNotifier(), DB.Get().AccountDao, TimeProvider.System);
        groups.CreateGroup(A);
        groups.CreateGroup(B);
        long groupId = groups.GetGroupID(A);
        sessions.Attach(new RecordingClientConnection { AccountId = A });
        sessions.Attach(new RecordingClientConnection { AccountId = B });

        using LogCapture log = new();
        bool moving = true;
        Task lookups = Task.Run(() =>
        {
            while (Volatile.Read(ref moving))
            {
                groups.GetPlayerGroup(B);
            }
        });
        Task moves = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 2000; i++)
                {
                    groups.JoinGroup(groupId, B);
                    groups.CreateGroup(B);
                }
            }
            finally
            {
                Volatile.Write(ref moving, false);
            }
        });
        await Task.WhenAll(lookups, moves);

        Assert.DoesNotContain(log.ErrorsAbout(A, B), e => e.RenderedMessage.Contains(FallbackError));
        GroupInvariants.AssertConsistent(groups, [A, B]);
    }
}
