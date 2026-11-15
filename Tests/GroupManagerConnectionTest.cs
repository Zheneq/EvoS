using CentralServer.BridgeServer;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.Static;
using log4net;
using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Group changes run through real <see cref="LobbyServerProtocol"/> connections and the real
/// <see cref="SessionManagerClientNotifier"/>, so that the connections' group callbacks, which look groups up in
/// the same <see cref="GroupManager"/>, run in the middle of the change. The other group tests record those
/// callbacks instead of running them. The connections have no socket, so what they send goes nowhere.
/// </summary>
public class GroupManagerConnectionTest : EvosTest
{
    // Unique to this class: the check for logged errors looks for these ids, and other classes run in parallel
    private const long A = 9_500_001;
    private const long B = 9_500_002;
    private const long C = 9_500_003;
    private static readonly long[] Accounts = [A, B, C];

    private readonly FakeSessionRegistry _sessions = new();
    private readonly IClientNotifier _notifier;
    private readonly IGroupRegistry _groups;

    public GroupManagerConnectionTest(ITestOutputHelper output) : base(output)
    {
        foreach (long accountId in Accounts)
        {
            MakeAccount(accountId);
        }
        _notifier = new SessionManagerClientNotifier(_sessions);
        _groups = new GroupManager(_sessions, _notifier, DB.Get().AccountDao);
    }

    // In the global DB, where system messages and log lines look the handle up.
    // GetGroupInfo needs the account's last character.
    private static void MakeAccount(long accountId)
    {
        PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"groupconn{accountId}", 1500, 0, "elo");
        account.AccountComponent.LastCharacter = CharacterType.Archer;
        account.CharacterData = new Dictionary<CharacterType, PersistedCharacterData>
        {
            { CharacterType.Archer, new PersistedCharacterData(CharacterType.Archer) }
        };
        DB.Get().AccountDao.CreateAccount(account);
    }

    private LobbyServerProtocol MakeConnection(long accountId)
    {
        LobbyServerProtocol conn = new(
            _sessions,
            _groups,
            Mock.Of<IGameRegistry>(),
            Mock.Of<IMatchmakingManager>(),
            Mock.Of<IQueuePenaltyManager>(),
            _notifier);
        conn.Initialize(accountId, $"groupconn{accountId}", accountId);
        return conn;
    }

    // Starts a session with a new connection. The connection replaces the player's previous one, if any, only after
    // the session has started: the order of a login.
    private LobbyServerProtocol Connect(long accountId)
    {
        return _sessions.StartSession(MakeConnection(accountId));
    }

    // A group led by the first player, the others joining in order, all of them online. Formed while they are offline,
    // so that no connection callback runs before the change under test, then each gets a connection.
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
            _sessions.Attach(MakeConnection(member));
        }
        AssertConsistent();
        return _groups.GetGroup(groupId);
    }

    // Runs a group change, then checks that it threw nothing, logged no error about the test's players (such as the
    // fallback in GetPlayerGroup finding one without a group), and left the groups consistent
    private void Change(Action action, params long[] withoutGroup)
    {
        MemoryAppender appender = new();
        Logger root = ((Hierarchy)LogManager.GetRepository()).Root;
        root.AddAppender(appender);
        try
        {
            action();
        }
        finally
        {
            root.RemoveAppender(appender);
        }

        Assert.DoesNotContain(
            appender.GetEvents(),
            e => e.Level >= Level.Error && Accounts.Any(id => e.RenderedMessage.Contains(id.ToString())));
        AssertConsistent(withoutGroup);
    }

    // Every online player except withoutGroup is in exactly one group, those are in none, and GetGroupID agrees with
    // the groups' members
    private void AssertConsistent(params long[] withoutGroup)
    {
        List<GroupInfo> groups = _groups.GetGroups();
        foreach (long accountId in _sessions.GetOnlinePlayers())
        {
            if (withoutGroup.Contains(accountId))
            {
                Assert.DoesNotContain(groups, g => g.Members.Contains(accountId));
                Assert.Equal(-1, _groups.GetGroupID(accountId));
            }
            else
            {
                GroupInfo group = Assert.Single(groups, g => g.Members.Contains(accountId));
                Assert.Equal(group.GroupId, _groups.GetGroupID(accountId));
            }
        }
        foreach (GroupInfo group in groups)
        {
            Assert.All(group.Members, member => Assert.Equal(group.GroupId, _groups.GetGroupID(member)));
        }
    }

    [Fact]
    public void Join_ExistingGroup()
    {
        Connect(A);
        Connect(B);
        GroupInfo group = _groups.GetPlayerGroup(A);

        Change(() => _groups.JoinGroup(group.GroupId, B));

        Assert.Equal(new[] { A, B }, group.Members);
        Assert.True(group.IsLeader(A));
    }

    // What HandleGroupLeaveRequest does
    [Fact]
    public void Leave_ToSoloGroup()
    {
        GroupInfo group = MakeOnlineGroup(A, B, C);

        Change(() => _groups.CreateGroup(C));

        Assert.Equal(new[] { A, B }, group.Members);
        GroupInfo soloGroup = _groups.GetPlayerGroup(C);
        Assert.NotEqual(group.GroupId, soloGroup.GroupId);
        Assert.Equal(new[] { C }, soloGroup.Members);
    }

    // What HandleGroupKickRequest does. The kicked player stays without a group until something asks for it.
    [Fact]
    public void Kick()
    {
        GroupInfo group = MakeOnlineGroup(A, B, C);

        Change(() => _groups.LeaveGroup(C, false, true), withoutGroup: C);

        Assert.Equal(new[] { A, B }, group.Members);
    }

    // The previous connection is replaced only after the session has started, so the group manager's notifications
    // for the group the player leaves reach it
    [Fact]
    public void SessionStart_PreviousConnectionStillRegistered()
    {
        GroupInfo group = MakeOnlineGroup(A, B);
        LobbyServerProtocol oldConn = (LobbyServerProtocol)_sessions.GetClientConnection(B)!;

        LobbyServerProtocol newConn = null!;
        Change(() => newConn = Connect(B));

        Assert.NotSame(oldConn, newConn);
        Assert.Same(newConn, _sessions.GetClientConnection(B));
        Assert.Equal(new[] { A }, group.Members);
        GroupInfo newGroup = _groups.GetPlayerGroup(B);
        Assert.NotEqual(group.GroupId, newGroup.GroupId);
        Assert.Equal(new[] { B }, newGroup.Members);
    }

    [Fact]
    public void Leave_LastButOneMember_GroupDisbandsForRemainingMember()
    {
        GroupInfo group = MakeOnlineGroup(A, B);

        Change(() => _groups.CreateGroup(A));

        Assert.Equal(new[] { B }, group.Members);
        Assert.True(group.IsLeader(B));
        Assert.Same(group, _groups.GetPlayerGroup(B));
        GroupInfo soloGroup = _groups.GetPlayerGroup(A);
        Assert.NotEqual(group.GroupId, soloGroup.GroupId);
        Assert.Equal(new[] { A }, soloGroup.Members);
    }
}
