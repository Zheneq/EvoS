using System;
using System.Threading.Tasks;
using CentralServer.LobbyServer.Discord;
using CentralServer.LobbyServer.Stats;
using CentralServer.LobbyServer.TrustWar;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.BridgeServer;

public class GameReports(TrustWarManager trustWar, StatsApi stats) : IGameReports
{
    private static readonly ILog log = LogManager.GetLogger(typeof(GameReports));

    // For Game until the game factory passes it the reports (3d). The container's, once LobbyServices has bound it; a
    // game made without a container, in a test, sends no reports.
    public static IGameReports Instance { get; internal set; } = new NoReports();

    public async Task SendAsync(IFinalizationHost game, LobbyGameSummary summary, bool sendStats)
    {
        // Off the bridge receive loop, which starts the end of the game: Trust War reads and writes accounts
        await Task.Yield();

        try
        {
            trustWar.CalculateTrustWar(game.GameInfo, game.GetHumanPlayerInfos(), summary);
        }
        catch (Exception e)
        {
            log.Error($"Failed to count the Trust War points of {game.ProcessCode}", e);
        }

        try
        {
            if (sendStats)
            {
                await stats.ParseStats(game.GameInfo, game.ServerName, game.ServerBuildVersion, summary);
            }

            DiscordManager.Get().SendGameReport(game.GameInfo, game.ServerName, game.ServerBuildVersion, summary);
            DiscordManager.Get().SendAdminGameReport(game.GameInfo, game.ServerName, game.ServerBuildVersion, summary);
        }
        catch (Exception e)
        {
            log.Error($"Failed to send the reports of {game.ProcessCode}", e);
        }
    }

    private sealed class NoReports : IGameReports
    {
        public Task SendAsync(IFinalizationHost game, LobbyGameSummary summary, bool sendStats) => Task.CompletedTask;
    }
}
