using System.Reflection;
using CentralServer;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.Extensions.DependencyInjection;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for the services <see cref="LobbyServices.AddLobbyServices"/> registers, on a container of their own
/// (the static instances are not bound to it).
/// </summary>
public class LobbyServicesTest(ITestOutputHelper output) : EvosTest(output)
{
    // Everything a connection needs can be built from the container, and so can the services that only the static
    // instances are bound to. Building the container's MatchmakingManager while other tests build the static one
    // also covers loading sub types concurrently.
    [Fact]
    public void Services_Resolve()
    {
        using ServiceProvider services = new ServiceCollection().AddLobbyServices().BuildServiceProvider();

        Assert.NotNull(services.GetRequiredService<LobbyServerProtocol>());
        Assert.NotNull(services.GetRequiredService<BridgeServerProtocol>());
        Assert.NotNull(services.GetRequiredService<IQueuePriorityManager>());
    }

    // Every DAO DB has comes from the set the container was given, and a set of a test's own shares nothing with
    // DB.Get()
    [Fact]
    public void Daos_ComeFromTheGivenSet()
    {
        DB db = DB.CreateInMemory();
        using ServiceProvider services = new ServiceCollection().AddLobbyServices(db).BuildServiceProvider();

        FieldInfo[] daos = typeof(DB).GetFields(BindingFlags.Public | BindingFlags.Instance);
        Assert.Equal(12, daos.Length);
        foreach (FieldInfo dao in daos)
        {
            Assert.Same(dao.GetValue(db), services.GetRequiredService(dao.FieldType));
        }

        long accountId = TestIds.Next();
        services.GetRequiredService<AccountDao>()
            .CreateAccount(TestAccountHelper.MakeAccount(accountId, $"services{accountId}", 1500, 0, "elo"));
        Assert.Null(DB.Get().AccountDao.GetAccount(accountId));
    }

    // An API server's or the directory server's container hands out the lobby's instances, not a second generation
    [Fact]
    public void ServicesFrom_HandsOutTheLobbysInstances()
    {
        using ServiceProvider lobby = new ServiceCollection().AddLobbyServices(DB.CreateInMemory()).BuildServiceProvider();
        LobbyServices.Activate(lobby);
        using (ServiceProvider api = new ServiceCollection().AddLobbyServicesFrom(lobby).BuildServiceProvider())
        {
            Assert.Same(lobby.GetRequiredService<ISessionRegistry>(), api.GetRequiredService<ISessionRegistry>());
            Assert.Same(lobby.GetRequiredService<IGroupRegistry>(), api.GetRequiredService<IGroupRegistry>());
            Assert.Same(lobby.GetRequiredService<IGameRegistry>(), api.GetRequiredService<IGameRegistry>());
            Assert.Same(lobby.GetRequiredService<IMatchmakingManager>(), api.GetRequiredService<IMatchmakingManager>());
            Assert.Same(lobby.GetRequiredService<AccountDao>(), api.GetRequiredService<AccountDao>());
        }

        // Disposing the API server's container leaves the lobby's services to the lobby
        Assert.Empty(lobby.GetRequiredService<ISessionRegistry>().GetOnlinePlayers());
    }

    // Instances, not factories: a container disposes the IDisposable objects its factories return, so a factory
    // would let an API server's container dispose a lobby service that became disposable
    [Fact]
    public void ServicesFrom_RegistersInstances()
    {
        using ServiceProvider lobby = new ServiceCollection().AddLobbyServices(DB.CreateInMemory()).BuildServiceProvider();
        LobbyServices.Activate(lobby);

        ServiceCollection api = new();
        api.AddLobbyServicesFrom(lobby);

        Assert.NotEmpty(api);
        Assert.All(api, descriptor =>
        {
            Assert.Equal(ServiceLifetime.Singleton, descriptor.Lifetime);
            Assert.Same(lobby.GetRequiredService(descriptor.ServiceType), descriptor.ImplementationInstance);
            Assert.Null(descriptor.ImplementationFactory);
        });
    }

    // The pre-initialized GroupManager listens to the pre-initialized SessionManager, the container's to the
    // container's, so a login through the container creates exactly one group, in the container's registry
    [Fact]
    public void Login_CreatesOneGroup()
    {
        using ServiceProvider services = new ServiceCollection().AddLobbyServices().BuildServiceProvider();
        var groups = services.GetRequiredService<IGroupRegistry>();
        long accountId = TestIds.Next();

        LogIn(services, accountId);

        GroupInfo group = Assert.Single(groups.GetGroups());
        Assert.Equal(new[] { accountId }, group.Members);
        Assert.Equal(-1, new TestLobby().Groups.GetGroupID(accountId));
    }

    // A login before anything has asked for the group registry
    [Fact]
    public void Activate_LoginBeforeGroupRegistryResolved_CreatesGroup()
    {
        using ServiceProvider services = new ServiceCollection().AddLobbyServices().BuildServiceProvider();
        LobbyServices.Activate(services);
        long accountId = TestIds.Next();

        LogIn(services, accountId);

        GroupInfo group = Assert.Single(services.GetRequiredService<IGroupRegistry>().GetGroups());
        Assert.Equal(new[] { accountId }, group.Members);
    }

    // Why Activate exists: the container creates the group registry when it is first asked for, and one created after
    // the login has missed it
    [Fact]
    public void WithoutActivate_LoginBeforeGroupRegistryResolved_NoGroup()
    {
        using ServiceProvider services = new ServiceCollection().AddLobbyServices().BuildServiceProvider();
        long accountId = TestIds.Next();

        LogIn(services, accountId);

        var groups = services.GetRequiredService<IGroupRegistry>();
        Assert.Empty(groups.GetGroups());
        Assert.Equal(-1, groups.GetGroupID(accountId));
    }

    // A login through the container's session registry, the way a client logs in, for a new account in the global DB
    private static void LogIn(IServiceProvider services, long accountId)
    {
        DB.Get().AccountDao.CreateAccount(TestAccountHelper.MakeAccount(accountId, $"services{accountId}", 1500, 0, "elo"));
        new TestLobby().LogIn(services.GetRequiredService<ISessionRegistry>(), accountId);
    }
}
