using CentralServer.BridgeServer;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;
using Microsoft.AspNetCore.Http;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for which messages a <see cref="LobbyServerProtocol"/> handles: registration, and every other message only
/// while the connection holds its account's session. Each test runs a protocol of its own over a
/// <see cref="ScriptedWebSocket"/>, with mock registries and managers and a <see cref="GroupManager"/> of its own.
/// </summary>
public class LobbyServerProtocolSessionGuardTest : EvosTest
{
    private readonly Mock<ISessionRegistry> _sessions = new();
    private readonly Mock<IMatchmakingManager> _matchmaking = new();
    private readonly IGroupRegistry _groups;

    public LobbyServerProtocolSessionGuardTest(ITestOutputHelper output) : base(output)
    {
        _groups = new GroupManager(_sessions.Object, new RecordingClientNotifier(), Mock.Of<AccountDao>(), TimeProvider.System);
    }

    private LobbyServerProtocol MakeProtocol() => new(
        _sessions.Object,
        _groups,
        Mock.Of<IGameRegistry>(),
        new CustomGameManager(Mock.Of<IGameRegistry>()),
        _matchmaking.Object,
        Mock.Of<IQueuePenaltyManager>(),
        new RecordingClientNotifier(),
        new GameTypeAvailabilityManager(new RecordingClientNotifier(), TestSubTypeFiles.Catalog()),
        TestSubTypeFiles.Catalog(),
        Mock.Of<AccountDao>());

    // The connection holds the account's session, and the account is in a solo group
    private LobbyServerProtocol Registered(long accountId)
    {
        LobbyServerProtocol conn = MakeProtocol();
        conn.Initialize(accountId, $"user{accountId}", 1);
        _sessions.Setup(sessions => sessions.GetClientConnection(accountId)).Returns(conn);
        _groups.CreateGroup(accountId);
        return conn;
    }

    // The client sends the messages, then closes the connection
    private static void Run(LobbyServerProtocol conn, params WebSocketMessage[] messages)
    {
        conn.RunConnection(new ScriptedWebSocket(messages), new DefaultHttpContext()).GetAwaiter().GetResult();
    }

    // A leader's request to leave the queue always reaches the matchmaking manager
    private void VerifyLeftQueue(Times times)
    {
        _matchmaking.Verify(
            matchmaking => matchmaking.RemoveGroupFromQueue(It.IsAny<GroupInfo>(), It.IsAny<bool>()),
            times);
    }

    [Fact]
    public void HoldsSession_HandlesMessages()
    {
        LobbyServerProtocol conn = Registered(9_600_001);

        Run(conn, new LeaveMatchmakingQueueRequest { RequestId = 1 });

        VerifyLeftQueue(Times.Once());
    }

    // A newer connection holds the session: this one is about to close and must not act for the player any more
    [Fact]
    public void SessionTakenOver_DropsMessages()
    {
        const long accountId = 9_600_002;
        LobbyServerProtocol conn = Registered(accountId);
        _sessions
            .Setup(sessions => sessions.GetClientConnection(accountId))
            .Returns(new RecordingClientConnection { AccountId = accountId });

        Run(conn, new LeaveMatchmakingQueueRequest { RequestId = 1 });

        VerifyLeftQueue(Times.Never());
    }

    // Before registering, the connection's account is 0: its handlers would act for that account
    [Fact]
    public void NotRegistered_DropsMessages()
    {
        LobbyServerProtocol conn = MakeProtocol();

        Run(conn, new GroupLeaveRequest { RequestId = 1 });

        Assert.Equal(-1, _groups.GetGroupID(0));
    }

    [Fact]
    public void NotRegistered_HandlesRegistration()
    {
        LobbyServerProtocol conn = MakeProtocol();

        Run(conn, new RegisterGameClientRequest
        {
            RequestId = 1,
            SessionInfo = new LobbySessionInfo { AccountId = 9_600_004, SessionToken = 1 }
        });

        _sessions.Verify(
            sessions => sessions.OnPlayerConnect(conn, It.IsAny<RegisterGameClientRequest>()),
            Times.Once());
    }
}
