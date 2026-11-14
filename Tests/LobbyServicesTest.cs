using System.Net;
using CentralServer;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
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
        Assert.NotNull(services.GetRequiredService<IQueuePriorityManager>());
    }

    // The pre-initialized GroupManager listens to the pre-initialized SessionManager, the container's to the
    // container's, so a login through the container creates exactly one group, in the container's registry
    [Fact]
    public void Login_CreatesOneGroup()
    {
        using ServiceProvider services = new ServiceCollection().AddLobbyServices().BuildServiceProvider();
        var sessions = services.GetRequiredService<ISessionRegistry>();
        var groups = services.GetRequiredService<IGroupRegistry>();
        const long accountId = 9_400_001;
        DB.Get().AccountDao.CreateAccount(TestAccountHelper.MakeAccount(accountId, $"services{accountId}", 1500, 0, "elo"));

        LobbySessionInfo session = sessions.CreateSession(accountId, null, IPAddress.Loopback, hasLiveGame: false);
        sessions.OnPlayerConnect(new RecordingClientConnection { AccountId = accountId }, new RegisterGameClientRequest
        {
            SessionInfo = new LobbySessionInfo { AccountId = accountId, SessionToken = session.SessionToken }
        });

        GroupInfo group = Assert.Single(groups.GetGroups());
        Assert.Equal(new[] { accountId }, group.Members);
        Assert.Equal(-1, new TestLobby().Groups.GetGroupID(accountId));
    }
}
