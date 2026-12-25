using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.DataAccess;

namespace Tests.Lib;

/// <summary>
/// A PvP game with no server, over the shared services <see cref="TestLobby"/> hands out; it sends no reports. A test
/// that sets the game up subclasses it, to reach its protected members.
/// </summary>
public class TestPvpGame(TimeProvider? time = null) : PvpGame(
    null,
    SessionManager.Instance,
    ClientNotifier.Ambient,
    GameManager.Instance,
    QueuePenaltyManager.Instance,
    QueuePriorityManager.Instance,
    DB.Get().AccountDao,
    DB.Get().MatchHistoryDao,
    new StubGameReports(),
    time ?? TimeProvider.System);
