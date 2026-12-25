using System.Net;
using CentralServer.LobbyServer.Admin;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Session;
using EvoS.Framework;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Exceptions;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;
using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="SessionManager"/>. Most run on an instance of the class's own, with an in-memory account
/// store and a fake clock (expiry, bans, session ends, metrics). Starting sessions goes through the global instance,
/// because the global <see cref="GroupManager"/> listens to its <see cref="ISessionRegistry.OnSessionStarting"/>.
/// Joined to [Collection("ClientNotifierSeam")] because starting a session creates a group in the
/// process-global <see cref="GroupManager"/>.
/// </summary>
[Collection("ClientNotifierSeam")]
public class SessionManagerTest : EvosTest
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly AccountDao _accounts = DB.CreateInMemory().AccountDao;
    private readonly SessionManager _sessions;
    private readonly TestLobby _lobby = new();

    public SessionManagerTest(ITestOutputHelper output) : base(output)
    {
        _sessions = new SessionManager(_accounts, _time, new AccountPenaltyExpiry(_accounts, _time));
    }

    private ISessionRegistry Sessions => _sessions;

    // An account in the global DB, for logins through the global session manager
    private static long MakeAccount()
    {
        long accountId = TestIds.Next();
        DB.Get().AccountDao.CreateAccount(TestAccountHelper.MakeAccount(accountId, $"session{accountId}", 1500, 0, "elo"));
        return accountId;
    }

    // An account in this class's own store, for logins through _sessions
    private long MakeOwnAccount()
    {
        long accountId = TestIds.Next();
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(accountId, $"session{accountId}", 1500, 0, "elo"));
        return accountId;
    }

    // The accounts OnSessionEnded is raised for, on this class's own session manager (no group manager listens to it)
    private List<long> RecordSessionsEnded()
    {
        List<long> ended = [];
        ((ISessionRegistry)_sessions).OnSessionEnded += ended.Add;
        return ended;
    }

    [Fact]
    public void HasActiveSession_NoSession_False()
    {
        Assert.False(_sessions.HasActiveSession(TestIds.Next()));
    }

    [Fact]
    public void HasActiveSession_LoginInProgress_True()
    {
        long accountId = MakeOwnAccount();
        ((ISessionRegistry)_sessions).CreateSession(accountId, null, IPAddress.Loopback, hasLiveGame: false);

        Assert.True(_sessions.HasActiveSession(accountId));
    }

    [Fact]
    public void Login_StartsSessionInSoloGroup()
    {
        long accountId = MakeAccount();

        RecordingClientConnection conn = _lobby.LogIn(accountId);

        Assert.Same(conn, _lobby.Sessions.GetClientConnection(accountId));
        GroupInfo group = _lobby.Groups.GetPlayerGroup(accountId);
        Assert.NotNull(group);
        Assert.True(group.IsSolo());
        Assert.True(group.IsLeader(accountId));
        Assert.Equal(1, group.SubTypeMask);
    }

    [Fact]
    public void Login_LogsNoErrors()
    {
        long accountId = MakeAccount();
        MemoryAppender appender = new();
        Logger root = ((Hierarchy)LogManager.GetRepository()).Root;
        root.AddAppender(appender);
        try
        {
            _lobby.LogIn(accountId);
        }
        finally
        {
            root.RemoveAppender(appender);
        }

        // Group creation used to look for the leader's connection before the session was registered
        Assert.DoesNotContain(
            appender.GetEvents(),
            e => e.Level >= Level.Error && e.RenderedMessage.Contains(accountId.ToString()));
    }

    [Fact]
    public void Login_RaisesSessionStartingBeforeSessionIsRegistered()
    {
        long accountId = MakeAccount();
        bool raised = false;
        IClientConnection? connectionWhenRaised = null;

        void OnSessionStarting(long startingAccountId)
        {
            if (startingAccountId != accountId) return; // other tests may log in concurrently
            raised = true;
            connectionWhenRaised = _lobby.Sessions.GetClientConnection(startingAccountId);
        }

        _lobby.Sessions.OnSessionStarting += OnSessionStarting;
        try
        {
            _lobby.LogIn(accountId);
        }
        finally
        {
            _lobby.Sessions.OnSessionStarting -= OnSessionStarting;
        }

        Assert.True(raised);
        Assert.Null(connectionWhenRaised);
    }

    [Fact]
    public void Relogin_LeavesPreviousGroupForSoloGroup()
    {
        long leader = MakeAccount();
        long member = MakeAccount();
        _lobby.LogIn(leader);
        _lobby.LogIn(member);
        long groupId = _lobby.Groups.GetGroupID(leader);
        _lobby.Groups.JoinGroup(groupId, member);
        Assert.Equal(new[] { leader, member }, _lobby.Groups.GetGroupMembers(groupId));

        _lobby.LogIn(member);

        Assert.Equal(new[] { leader }, _lobby.Groups.GetGroupMembers(groupId));
        GroupInfo memberGroup = _lobby.Groups.GetPlayerGroup(member);
        Assert.NotEqual(groupId, memberGroup.GroupId);
        Assert.True(memberGroup.IsSolo());
    }

    [Fact]
    public void CreateSession_WithLiveGame_KeepsSessionToken()
    {
        long accountId = MakeAccount();
        _lobby.LogIn(accountId);
        long sessionToken = _lobby.Sessions.GetSessionInfo(accountId)!.SessionToken;

        LobbySessionInfo next = _lobby.Sessions.CreateSession(accountId, null, IPAddress.Loopback, hasLiveGame: true);

        Assert.Equal(sessionToken, next.SessionToken);
    }

    [Fact]
    public void CreateSession_WithoutLiveGame_IssuesNewSessionToken()
    {
        long accountId = MakeAccount();
        _lobby.LogIn(accountId);
        long sessionToken = _lobby.Sessions.GetSessionInfo(accountId)!.SessionToken;

        LobbySessionInfo next = _lobby.Sessions.CreateSession(accountId, null, IPAddress.Loopback, hasLiveGame: false);

        Assert.NotEqual(sessionToken, next.SessionToken);
    }

    // ---- OnSessionStarted ----

    // The connections OnSessionStarted is raised for, on this class's own session manager
    private List<IClientConnection> RecordSessionsStarted()
    {
        List<IClientConnection> started = [];
        Sessions.OnSessionStarted += started.Add;
        return started;
    }

    [Fact]
    public void Login_RaisesSessionStartedOnceWithTheRegisteredConnection()
    {
        long accountId = MakeOwnAccount();
        List<IClientConnection> started = RecordSessionsStarted();
        IClientConnection? registeredWhenRaised = null;
        Sessions.OnSessionStarted += conn => registeredWhenRaised = Sessions.GetClientConnection(conn.AccountId);

        RecordingClientConnection conn = _lobby.LogIn(_sessions, accountId);

        Assert.Equal([conn], started);
        Assert.Same(conn, registeredWhenRaised);
    }

    [Fact]
    public void Relogin_RaisesSessionStartedForEachLogin()
    {
        long accountId = MakeOwnAccount();
        List<IClientConnection> started = RecordSessionsStarted();

        RecordingClientConnection first = _lobby.LogIn(_sessions, accountId);
        RecordingClientConnection second = _lobby.LogIn(_sessions, accountId);

        Assert.Equal([first, second], started);
    }

    // Raised outside the session lock: a handler on another thread can use the registry while it runs
    [Fact]
    public void SessionStarted_HandlerCanUseTheRegistryFromAnotherThread()
    {
        long accountId = MakeOwnAccount();
        long otherAccountId = MakeOwnAccount();
        bool otherLoginDone = false;
        Sessions.OnSessionStarted += conn =>
        {
            if (conn.AccountId != accountId) return;
            otherLoginDone = Task.Run(() => _lobby.LogIn(_sessions, otherAccountId)).Wait(TimeSpan.FromSeconds(5));
        };

        _lobby.LogIn(_sessions, accountId);

        Assert.True(otherLoginDone, "a login from another thread was blocked while the handler ran");
        Assert.NotNull(Sessions.GetClientConnection(otherAccountId));
    }

    // The session is registered when OnSessionStarted is raised, so a handler that fails is logged and the login goes
    // on: the other handlers run, and the player is online
    [Fact]
    public void Login_SessionStartedHandlerThrows_StillLogsInAndRunsTheOthers()
    {
        long accountId = MakeOwnAccount();
        Sessions.OnSessionStarted += _ => throw new InvalidOperationException("handler failed");
        List<IClientConnection> started = RecordSessionsStarted();
        using LogCapture log = new();

        RecordingClientConnection conn = _lobby.LogIn(_sessions, accountId);

        Assert.Equal([conn], started);
        Assert.Same(conn, Sessions.GetClientConnection(accountId));
        Assert.Single(log.ErrorsAbout(accountId));
    }

    [Fact]
    public void RejectedLogin_DoesNotRaiseSessionStarted()
    {
        long accountId = MakeOwnAccount();
        PersistedAccountData account = _accounts.GetAccount(accountId);
        account.AdminComponent.Locked = true;
        account.AdminComponent.LockedUntil = _time.GetUtcNow().UtcDateTime.AddMinutes(1);
        List<IClientConnection> started = RecordSessionsStarted();

        Assert.Throws<RegisterGameException>(() => _lobby.LogIn(_sessions, accountId));

        Assert.Empty(started);
    }

    // ---- OnSessionReady ----

    // The connections OnSessionReady is raised for, on this class's own session manager
    private List<IClientConnection> RecordSessionsReady()
    {
        List<IClientConnection> ready = [];
        Sessions.OnSessionReady += ready.Add;
        return ready;
    }

    // The connection sends group updates by the time the handlers run, so a handler can change the player's group
    [Fact]
    public void Ready_MarksTheConnectionReadyThenRaisesSessionReady()
    {
        long accountId = MakeOwnAccount();
        List<IClientConnection> ready = RecordSessionsReady();
        int? readyCallsWhenRaised = null;
        Sessions.OnSessionReady += conn => readyCallsWhenRaised = ((RecordingClientConnection)conn).LobbyReadySentCounts.Count;

        RecordingClientConnection conn = _lobby.LogIn(_sessions, accountId);

        Assert.Equal([conn], ready);
        Assert.Single(conn.LobbyReadySentCounts);
        Assert.Equal(1, readyCallsWhenRaised);
    }

    // A newer login took the session over before the old connection's client was ready: that connection is about to
    // close, and the newer one is made ready by its own login
    [Fact]
    public void Ready_ReplacedConnection_DoesNothing()
    {
        long accountId = MakeOwnAccount();
        RecordingClientConnection first = _lobby.LogIn(_sessions, accountId);
        _lobby.LogIn(_sessions, accountId);
        List<IClientConnection> ready = RecordSessionsReady();
        int firstReadyCalls = first.LobbyReadySentCounts.Count;

        Sessions.OnPlayerReady(first);

        Assert.Empty(ready);
        Assert.Equal(firstReadyCalls, first.LobbyReadySentCounts.Count);
    }

    [Fact]
    public void Ready_HandlerThrows_RunsTheOthersAndLogs()
    {
        long accountId = MakeOwnAccount();
        Sessions.OnSessionReady += _ => throw new InvalidOperationException("handler failed");
        List<IClientConnection> ready = RecordSessionsReady();
        using LogCapture log = new();

        RecordingClientConnection conn = _lobby.LogIn(_sessions, accountId);

        Assert.Equal([conn], ready);
        Assert.Single(log.ErrorsAbout(accountId));
    }

    // ---- OnSessionEnded ----

    [Fact]
    public void Disconnect_EndsSession()
    {
        long accountId = MakeOwnAccount();
        RecordingClientConnection conn = _lobby.LogIn(_sessions, accountId);
        List<long> ended = RecordSessionsEnded();

        ((ISessionRegistry)_sessions).OnPlayerDisconnect(conn);

        Assert.Equal(new[] { accountId }, ended);
        Assert.Null(((ISessionRegistry)_sessions).GetClientConnection(accountId));
    }

    // A new login kills the previous session, then its socket closes
    [Fact]
    public void Relogin_EndsPreviousSessionOnce()
    {
        long accountId = MakeOwnAccount();
        RecordingClientConnection oldConn = _lobby.LogIn(_sessions, accountId);
        List<long> ended = RecordSessionsEnded();

        RecordingClientConnection newConn = _lobby.LogIn(_sessions, accountId);
        ((ISessionRegistry)_sessions).OnPlayerDisconnect(oldConn);

        Assert.Equal(new[] { accountId }, ended);
        Assert.Equal(1, oldConn.CloseConnectionCalls);
        Assert.Same(newConn, ((ISessionRegistry)_sessions).GetClientConnection(accountId));
    }

    [Fact]
    public void KillSession_EndsSessionOnce()
    {
        long accountId = MakeOwnAccount();
        RecordingClientConnection conn = _lobby.LogIn(_sessions, accountId);
        List<long> ended = RecordSessionsEnded();

        Assert.NotNull(((ISessionRegistry)_sessions).KillSession(accountId));
        Assert.Null(((ISessionRegistry)_sessions).KillSession(accountId));

        Assert.Equal(new[] { accountId }, ended);
        Assert.Equal(1, conn.CloseConnectionCalls);
    }

    // The session is already gone when OnSessionEnded is raised, so a handler that fails is logged and the rest of
    // the teardown goes on: the other handlers, recording the logout, closing the connection, the login that killed
    // the session
    private List<long> RecordSessionsEndedAfterFailingHandler()
    {
        ((ISessionRegistry)_sessions).OnSessionEnded += _ => throw new InvalidOperationException("handler failed");
        return RecordSessionsEnded();
    }

    [Fact]
    public void Disconnect_HandlerThrows_StillEndsSessionAndRecordsLogout()
    {
        long accountId = MakeOwnAccount();
        RecordingClientConnection conn = _lobby.LogIn(_sessions, accountId);
        long sessionToken = ((ISessionRegistry)_sessions).GetSessionInfo(accountId)!.SessionToken;
        List<long> ended = RecordSessionsEndedAfterFailingHandler();
        using LogCapture log = new();

        ((ISessionRegistry)_sessions).OnPlayerDisconnect(conn);

        Assert.Equal(new[] { accountId }, ended);
        Assert.Null(((ISessionRegistry)_sessions).GetClientConnection(accountId));
        Assert.Equal($"{sessionToken}", _accounts.GetAccount(accountId).AdminComponent.LastLogoutSessionToken);
        Assert.Single(log.ErrorsAbout(accountId));
    }

    [Fact]
    public void Relogin_HandlerThrows_StillClosesPreviousConnectionAndLogsIn()
    {
        long accountId = MakeOwnAccount();
        RecordingClientConnection oldConn = _lobby.LogIn(_sessions, accountId);
        List<long> ended = RecordSessionsEndedAfterFailingHandler();

        RecordingClientConnection newConn = _lobby.LogIn(_sessions, accountId);

        Assert.Equal(new[] { accountId }, ended);
        Assert.Equal(1, oldConn.CloseConnectionCalls);
        Assert.Same(newConn, ((ISessionRegistry)_sessions).GetClientConnection(accountId));
    }

    [Fact]
    public void KillSession_HandlerThrows_StillClosesConnection()
    {
        long accountId = MakeOwnAccount();
        RecordingClientConnection conn = _lobby.LogIn(_sessions, accountId);
        List<long> ended = RecordSessionsEndedAfterFailingHandler();

        Assert.NotNull(((ISessionRegistry)_sessions).KillSession(accountId));

        Assert.Equal(new[] { accountId }, ended);
        Assert.Equal(1, conn.CloseConnectionCalls);
    }

    // ---- Metrics ----

    [Fact]
    public void CollectMetrics_CountsConnectedPlayersPerClientBranch()
    {
        SessionManager.ClientVersions.WithLabels("gone").Set(1); // nobody online uses it any more
        _lobby.LogIn(_sessions, MakeOwnAccount(), "AtlasReactor-1-2_1.2.3-beta");
        _lobby.LogIn(_sessions, MakeOwnAccount(), "AtlasReactor-1-2_1.2.3-beta");
        _lobby.LogIn(_sessions, MakeOwnAccount(), "AtlasReactor-1-2");
        // Still logging in: not online yet
        ((ISessionRegistry)_sessions).CreateSession(MakeOwnAccount(), null, IPAddress.Loopback, hasLiveGame: false);

        _sessions.CollectMetrics();

        Assert.Equal(3, SessionManager.LobbySize.Value);
        Assert.Equal(2, SessionManager.ClientVersions.WithLabels("beta").Value);
        Assert.Equal(1, SessionManager.ClientVersions.WithLabels("vanilla").Value);
        Assert.Equal(0, SessionManager.ClientVersions.WithLabels("gone").Value);
    }

    [Fact]
    public void DisconnectedSession_KeptForTenMinutes()
    {
        long accountId = MakeOwnAccount();
        RecordingClientConnection conn = _lobby.LogIn(_sessions, accountId);
        Sessions.OnPlayerDisconnect(conn);

        _time.Advance(TimeSpan.FromMinutes(10));
        Assert.NotNull(Sessions.GetDisconnectedSessionInfo(accountId));

        _time.Advance(TimeSpan.FromTicks(1));
        Assert.Null(Sessions.GetDisconnectedSessionInfo(accountId));
    }

    // An abandoned login must not lock the account out
    [Fact]
    public void LoginThatNeverConnects_StopsCountingAsActiveAfter30Seconds()
    {
        long accountId = MakeOwnAccount();
        Sessions.CreateSession(accountId, null, IPAddress.Loopback, hasLiveGame: false);

        _time.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromTicks(1));
        Assert.True(_sessions.HasActiveSession(accountId));
        Assert.Throws<ConflictException>(() =>
            Sessions.CreateSession(accountId, null, IPAddress.Loopback, hasLiveGame: false, rejectIfActive: true));

        _time.Advance(TimeSpan.FromTicks(1));
        Assert.False(_sessions.HasActiveSession(accountId));
        Assert.NotNull(
            Sessions.CreateSession(accountId, null, IPAddress.Loopback, hasLiveGame: false, rejectIfActive: true));
    }

    [Fact]
    public void Disconnect_RecordsLastLogoutAtTheClocksTime()
    {
        long accountId = MakeOwnAccount();
        RecordingClientConnection conn = _lobby.LogIn(_sessions, accountId);
        _time.Advance(TimeSpan.FromMinutes(5));

        Sessions.OnPlayerDisconnect(conn);

        Assert.Equal(_time.GetUtcNow().UtcDateTime, _accounts.GetAccount(accountId).AdminComponent.LastLogout);
    }

    [Fact]
    public void Login_BannedUntilLater_RejectedUntilTheBanRunsOut()
    {
        long accountId = MakeOwnAccount();
        PersistedAccountData account = _accounts.GetAccount(accountId);
        account.AdminComponent.Locked = true;
        account.AdminComponent.LockedUntil = _time.GetUtcNow().UtcDateTime.AddMinutes(1);

        var rejected = Assert.Throws<RegisterGameException>(() => _lobby.LogIn(_sessions, accountId));
        Assert.Equal("This account is temporarily banned. Please, try again later.", rejected.Message);
        Assert.Null(Sessions.GetClientConnection(accountId));

        _time.Advance(TimeSpan.FromMinutes(1));
        RecordingClientConnection conn = _lobby.LogIn(_sessions, accountId);

        Assert.Same(conn, Sessions.GetClientConnection(accountId));
        Assert.False(_accounts.GetAccount(accountId).AdminComponent.Locked);
    }

    // A reconnect into a live game keeps the session token, so only the connection tells the old socket from the
    // new one: the old socket closing late must not end the new session
    [Fact]
    public void ReconnectIntoLiveGame_OldSocketClosing_KeepsNewSession()
    {
        long accountId = MakeOwnAccount();
        RecordingClientConnection oldConn = _lobby.LogIn(_sessions, accountId);
        List<long> ended = RecordSessionsEnded();

        LobbySessionInfo session = Sessions.CreateSession(accountId, null, IPAddress.Loopback, hasLiveGame: true);
        Assert.Equal(oldConn.SessionToken, session.SessionToken);
        RecordingClientConnection newConn = _lobby.Connect(accountId);
        Sessions.OnPlayerConnect(newConn, new RegisterGameClientRequest
        {
            SessionInfo = new LobbySessionInfo { AccountId = accountId, SessionToken = session.SessionToken }
        });
        DateTime lastLogout = _accounts.GetAccount(accountId).AdminComponent.LastLogout;
        _time.Advance(TimeSpan.FromMinutes(1));

        Sessions.OnPlayerDisconnect(oldConn);

        Assert.Same(newConn, Sessions.GetClientConnection(accountId));
        Assert.Equal([accountId], ended); // once, when the reconnect replaced the old session
        Assert.Equal(lastLogout, _accounts.GetAccount(accountId).AdminComponent.LastLogout);
    }
}
