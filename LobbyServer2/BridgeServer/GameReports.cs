using System;
using System.Threading.Tasks;
using CentralServer.LobbyServer.Discord;
using CentralServer.LobbyServer.Stats;
using CentralServer.LobbyServer.TrustWar;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.BridgeServer;

public class GameReports : IGameReports
{
    private static readonly ILog log = LogManager.GetLogger(typeof(GameReports));

    public async Task SendAsync(IFinalizationHost game, LobbyGameSummary summary, bool sendStats)
    {
        // Off the bridge receive loop, which starts the end of the game: Trust War reads and writes accounts
        await Task.Yield();

        try
        {
            TrustWarManager.CalculateTrustWar(game.GameInfo, game.GetHumanPlayerInfos(), summary);
        }
        catch (Exception e)
        {
            log.Error($"Failed to count the Trust War points of {game.ProcessCode}", e);
        }

        try
        {
            if (sendStats)
            {
                await StatsApi.Get().ParseStats(game.GameInfo, game.ServerName, game.ServerBuildVersion, summary);
            }

            DiscordManager.Get().SendGameReport(game.GameInfo, game.ServerName, game.ServerBuildVersion, summary);
            DiscordManager.Get().SendAdminGameReport(game.GameInfo, game.ServerName, game.ServerBuildVersion, summary);
        }
        catch (Exception e)
        {
            log.Error($"Failed to send the reports of {game.ProcessCode}", e);
        }
    }
}
