using System.Threading.Tasks;
using EvoS.Framework.Network.Static;

namespace CentralServer.BridgeServer;

// The reports on a game that ended with a summary: Trust War contributions, stats, the Discord game logs.
// MatchFinalizer starts them on the bridge receive loop and does not wait for them.
public interface IGameReports
{
    // sendStats: whether the game goes to the stats API (FinalizationPolicy.SendStats)
    Task SendAsync(IFinalizationHost game, LobbyGameSummary summary, bool sendStats);

    // For the admins: a match was cancelled because of a player
    void ReportDodge(string message);
}
