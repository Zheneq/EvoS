using System;
using System.Runtime.CompilerServices;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.DataAccess;
using Microsoft.Extensions.DependencyInjection;

namespace CentralServer;

public static class LobbyServices
{
    public static IServiceCollection AddLobbyServices(this IServiceCollection services)
    {
        // DB still creates the DAOs; the container hands out the same instances
        services.AddSingleton(_ => DB.Get().AccountDao);
        services.AddSingleton(_ => DB.Get().MatchHistoryDao);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ISessionRegistry, SessionManager>();
        services.AddSingleton<IGroupRegistry, GroupManager>();
        services.AddSingleton<IQueuePenaltyManager, QueuePenaltyManager>();
        services.AddSingleton<IQueuePriorityManager, QueuePriorityManager>();
        services.AddSingleton<IServerPool, ServerManager>();
        services.AddSingleton<IGameRegistry, GameManager>();
        services.AddSingleton<IMatchmakingManager, MatchmakingManager>();
        services.AddSingleton<IClientNotifier, SessionManagerClientNotifier>();
        services.AddTransient<LobbyServerProtocol>();
        return services;
    }

    // Points the transitional static Instances at the container's singletons.
    // TODO remove these statics, rely on DI
    public static void BindStaticInstances(IServiceProvider services)
    {
        // Run every manager's static initializer before replacing any Instance. Each initializer builds
        // the pre-initialized instance from the other managers' current Instances (GroupManager subscribes
        // to SessionManager, MatchmakingManager to GroupManager and QueuePenaltyManager, GameManager to
        // ServerManager); those must still be the pre-initialized ones, or a throwaway instance would subscribe
        // to the container's services. Without this, the runtime may run an initializer as late as the
        // assignment below.
        foreach (Type manager in new[]
                 {
                     typeof(SessionManager), typeof(GroupManager), typeof(QueuePenaltyManager),
                     typeof(QueuePriorityManager), typeof(ServerManager), typeof(GameManager),
                     typeof(MatchmakingManager)
                 })
        {
            RuntimeHelpers.RunClassConstructor(manager.TypeHandle);
        }

        SessionManager.Instance = (SessionManager)services.GetRequiredService<ISessionRegistry>();
        GroupManager.Instance = (GroupManager)services.GetRequiredService<IGroupRegistry>();
        QueuePenaltyManager.Instance = (QueuePenaltyManager)services.GetRequiredService<IQueuePenaltyManager>();
        QueuePriorityManager.Instance = (QueuePriorityManager)services.GetRequiredService<IQueuePriorityManager>();
        ServerManager.Instance = (ServerManager)services.GetRequiredService<IServerPool>();
        GameManager.Instance = (GameManager)services.GetRequiredService<IGameRegistry>();
        MatchmakingManager.Instance = (MatchmakingManager)services.GetRequiredService<IMatchmakingManager>();
        // Not constructed here: the container's notifier uses the container's session registry
        ClientNotifier.Set(services.GetRequiredService<IClientNotifier>());
    }
}
