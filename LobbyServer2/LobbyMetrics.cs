using System;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using Microsoft.Extensions.DependencyInjection;
using Prometheus;

namespace CentralServer;

// The one place that registers Prometheus before-collect callbacks. A callback cannot be removed, so they are
// registered once per process, after LobbyServices.Activate, and read the container's instances: not the
// pre-initialized ones, and not those tests build.
public static class LobbyMetrics
{
    // TODO we need an automatic solution for registering metrics
    public static void Register(IServiceProvider services)
    {
        var sessions = (SessionManager)services.GetRequiredService<ISessionRegistry>();
        var games = (GameManager)services.GetRequiredService<IGameRegistry>();
        var matchmaking = (MatchmakingManager)services.GetRequiredService<IMatchmakingManager>();

        Metrics.DefaultRegistry.AddBeforeCollectCallback(sessions.CollectMetrics);
        Metrics.DefaultRegistry.AddBeforeCollectCallback(games.CollectMetrics);
        Metrics.DefaultRegistry.AddBeforeCollectCallback(matchmaking.CollectMetrics);
    }
}
