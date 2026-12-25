using System;
using System.Linq;
using System.Runtime.CompilerServices;
using CentralServer.ApiServer;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Admin;
using CentralServer.LobbyServer.Chat;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.Discord;
using CentralServer.LobbyServer.Event;
using CentralServer.LobbyServer.Friend;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.SoloGames;
using CentralServer.LobbyServer.Stats;
using CentralServer.LobbyServer.TrustWar;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework.DataAccess;
using Microsoft.Extensions.DependencyInjection;

namespace CentralServer;

public static class LobbyServices
{
    // db: the DAO set the services use; DB.Get() unless a test passes its own (DB.CreateInMemory())
    public static IServiceCollection AddLobbyServices(this IServiceCollection services, DB db = null)
    {
        int first = services.Count;
        services.AddDaos(db);
        services.AddSingleton(TimeProvider.System);
        // Built by the container rather than handed to it, so that the container disposes it at shutdown: its watches stop
        services.AddSingleton<IConfigFiles>(_ => new ConfigFiles());
        services.AddSingleton<SubTypeCatalog>();
        services.AddSingleton<AccountPenaltyExpiry>();
        services.AddSingleton<ISessionRegistry, SessionManager>();
        services.AddSingleton<IGroupRegistry, GroupManager>();
        services.AddSingleton<IQueuePenaltyManager, QueuePenaltyManager>();
        services.AddSingleton<IQueuePriorityManager, QueuePriorityManager>();
        services.AddSingleton<IServerPool, ServerManager>();
        services.AddSingleton<IGameRegistry, GameManager>();
        services.AddSingleton<IGameFactory, GameFactory>();
        services.AddSingleton<CustomGameManager>();
        services.AddSingleton<SoloGameLauncher>();
        services.AddSingleton<IMatchmakingManager, MatchmakingManager>();
        services.AddSingleton<IClientNotifier, SessionManagerClientNotifier>();
        services.AddSingleton<FriendManager>();
        services.AddSingleton<CrashReportManager>();
        services.AddSingleton<AdminMessageManager>();
        services.AddSingleton<AdminManager>();
        services.AddSingleton<UsernameRequestManager>();
        services.AddSingleton<DiscordManager>();
        services.AddSingleton<TrustWarManager>();
        services.AddSingleton<StatsApi>();
        services.AddSingleton<GameReports>();
        services.AddSingleton<IGameReports>(provider => provider.GetRequiredService<GameReports>());
        services.AddSingleton<GameTypeAvailabilityManager>();
        services.AddSingleton<QueueStatusUpdates>();
        services.AddSingleton<MatchEventManager>();
        services.AddSingleton<ServiceTokenManager>();
        services.AddSingleton<IWebhookTransport, HttpWebhookTransport>();
        services.AddSingleton<WebhookSender>();
        services.AddSingleton<MatchEventWebhooks>();
        services.AddSingleton<ChatManager>();
        services.AddSingleton<IChatBotPlatform>(provider => provider.GetRequiredService<ChatManager>());
        services.AddSingleton<ConfirmationPromptManager>();
        services.AddSingleton<ConfirmationPromptWebhooks>();
        services.AddSingleton<MapPickBanManager>();
        services.AddSingleton<MapPickBanWebhooks>();
        services.AddSingleton<TournamentManager>();
        services.AddSingleton<ITournamentCalls, TournamentCalls>();
        services.AddSingleton<TournamentBot>();
        services.AddSingleton<TournamentWebhooks>();
        services.AddSingleton<LobbyShutdown>(); // TODO do not use concrete implementation
        services.AddSingleton<ILobbyShutdown>(provider => provider.GetRequiredService<LobbyShutdown>());
        services.AddSingleton<GameServerKeyManager>();
        services.AddSingleton<IGameServerKeys>(provider => provider.GetRequiredService<GameServerKeyManager>());
        services.AddTransient<LobbyServerProtocol>();
        services.AddTransient<BridgeServerProtocol>();

        // For Activate: the provider cannot list its registrations, and the collection may hold other services too
        Type[] singletons = services
            .Skip(first)
            .Where(descriptor => descriptor.Lifetime == ServiceLifetime.Singleton)
            .Select(descriptor => descriptor.ServiceType)
            .ToArray();
        services.AddSingleton(new LobbySingletons(singletons));
        return services;
    }

    // DB still creates the DAOs; the container hands out the same instances. DB.Get() is called when a DAO is first
    // resolved, not here, so that building the service collection does not open the database.
    private static void AddDaos(this IServiceCollection services, DB db)
    {
        DB Daos() => db ?? DB.Get();
        services.AddSingleton(_ => Daos().AccountDao);
        services.AddSingleton(_ => Daos().LoginDao);
        services.AddSingleton(_ => Daos().MatchHistoryDao);
        services.AddSingleton(_ => Daos().RegistrationCodeDao);
        services.AddSingleton(_ => Daos().AdminMessageDao);
        services.AddSingleton(_ => Daos().MiscDao);
        services.AddSingleton(_ => Daos().UserFeedbackDao);
        services.AddSingleton(_ => Daos().ChatHistoryDao);
        services.AddSingleton(_ => Daos().ClientErrorDao);
        services.AddSingleton(_ => Daos().ClientErrorReportDao);
        services.AddSingleton(_ => Daos().UserMetadataDao);
        services.AddSingleton(_ => Daos().GameServerKeyDao);
        services.AddSingleton(_ => Daos().ServiceTokenDao);
        services.AddSingleton(_ => Daos().ConfirmationPromptDao);
    }

    // The lobby's background work, as hosted services the app starts and stops. Only the host calls this: a test's
    // container or an API server's must not run it, and AddLobbyServicesFrom must not forward it, so it is not part of
    // AddLobbyServices.
    public static IServiceCollection AddLobbyBackgroundServices(this IServiceCollection services)
    {
        services.AddHostedService<GroupRequestExpiryService>();
        services.AddHostedService<FriendListRefreshService>();
        services.AddHostedService<MuteExpiryService>();
        services.AddHostedService<MatchmakingService>();
        services.AddHostedService<ServerStatisticsService>();
        services.AddHostedService<WebhookDeliveryService>();
        services.AddHostedService<ConfirmationPromptService>();
        services.AddHostedService<MapPickBanService>();
        return services;
    }

    // Makes the lobby's singletons resolvable in another container of the same process (an API server, the directory
    // server), as the lobby's own instances. Never call AddLobbyServices there: it would build a second generation of
    // managers. Resolves every lobby singleton now, so call it after LobbyServices.Activate, which has created them
    // all. Registered as instances, which a container does not dispose: the lobby's container owns them.
    public static IServiceCollection AddLobbyServicesFrom(this IServiceCollection services, IServiceProvider lobby)
    {
        foreach (Type type in lobby.GetRequiredService<LobbySingletons>().ServiceTypes)
        {
            services.AddSingleton(type, lobby.GetRequiredService(type));
        }
        return services;
    }

    // Creates every singleton AddLobbyServices registers. Some of them subscribe to other services' events in their
    // constructors, and the container creates a singleton on its first resolve, so one that nothing has resolved yet
    // misses every event raised until then: a session started before the group registry exists gets no solo group.
    // Call right after building the container.
    public static void Activate(IServiceProvider services)
    {
        foreach (Type singleton in services.GetRequiredService<LobbySingletons>().ServiceTypes)
        {
            services.GetRequiredService(singleton);
        }
    }

    private sealed record LobbySingletons(Type[] ServiceTypes);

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
