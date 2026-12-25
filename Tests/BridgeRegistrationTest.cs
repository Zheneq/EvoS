using CentralServer.BridgeServer;
using Microsoft.AspNetCore.Http;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// A game server connection joining and leaving the pool, without a socket: <see cref="BridgeServerProtocol"/> over a
/// <see cref="ServerManager"/> of its own and a Moq key store. Registering through a signed challenge needs a message
/// through a socket and is left to scenario tests.
/// </summary>
public class BridgeRegistrationTest(ITestOutputHelper output) : EvosTest(output)
{
    private readonly ServerManager _servers = new(TimeProvider.System);
    private readonly Mock<IGameServerKeys> _keys = new();

    private BridgeServerProtocol Connection() =>
        new(_servers, new FakeSessionRegistry(), _keys.Object) { ProcessCode = $"bridge-{Guid.NewGuid()}" };

    [Fact]
    public void CompleteRegistration_AddsTheServerToThePoolOnce()
    {
        BridgeServerProtocol conn = Connection();

        conn.CompleteRegistration();
        conn.CompleteRegistration();

        Assert.Same(conn, Assert.Single(_servers.GetServers()));
    }

    // RunConnection runs the connection's open and close handlers, as for a server that connects and goes away
    [Fact]
    public void Close_RemovesTheServerAndItsPendingKey()
    {
        BridgeServerProtocol conn = Connection();
        conn.CompleteRegistration();

        conn.RunConnection(new ClosingWebSocket(), new DefaultHttpContext()).GetAwaiter().GetResult();

        Assert.Empty(_servers.GetServers());
        _keys.Verify(keys => keys.RemovePending(conn), Times.Once);
    }
}
