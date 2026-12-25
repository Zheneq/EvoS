using CentralServer.BridgeServer;
using EvoS.Framework.DataAccess;

namespace Tests.Lib;

/// <summary>
/// A PvP game with no server, over the lobby's services (one of its own if none is given); its reports are
/// recorded (<see cref="Reports"/>). A test
/// that sets the game up subclasses it, to reach its protected members.
/// </summary>
public class TestPvpGame : PvpGame
{
    public TestPvpGame(TestLobby? lobby = null, TimeProvider? time = null)
        : this(lobby ?? new TestLobby(), time ?? TimeProvider.System, new StubGameReports())
    {
    }

    private TestPvpGame(TestLobby lobby, TimeProvider time, StubGameReports reports)
        : base(
            null,
            lobby.Sessions,
            lobby.Notifier,
            lobby.Games,
            lobby.Penalties,
            lobby.Priority,
            lobby.Accounts,
            DB.Get().MatchHistoryDao,
            reports,
            time)
    {
        Reports = reports;
    }

    public StubGameReports Reports { get; }
}
