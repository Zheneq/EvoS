using CentralServer.BridgeServer;

namespace Tests.Lib;

/// <summary>
/// Server pool for tests that build a matchmaking queue of their own: it only answers whether a server is available.
/// Has none until the test sets <see cref="Available"/>. <see cref="FailNextCheck"/> makes the next check throw.
/// </summary>
public class FakeServerPool : IServerPool
{
    public bool Available { get; set; }

    /// <summary>When set, the next availability check throws, as a broken server pool would, and clears it.</summary>
    public bool FailNextCheck { get; set; }

    public event Action<BridgeServerProtocol>? OnServerReconnected
    {
        add => throw new NotSupportedException();
        remove => throw new NotSupportedException();
    }

    public bool IsAnyServerAvailable()
    {
        if (FailNextCheck)
        {
            FailNextCheck = false;
            throw new InvalidOperationException("The server pool failed (test)");
        }
        return Available;
    }

    public void AddServer(BridgeServerProtocol gameServer) => throw new NotSupportedException();

    public void RemoveServer(string processCode) => throw new NotSupportedException();

    public BridgeServerProtocol GetServer(bool custom = false) => throw new NotSupportedException();

    public List<BridgeServerProtocol> GetServers() => throw new NotSupportedException();

    public BridgeServerProtocol FindServerByAddress(string address) => throw new NotSupportedException();

    public bool HasOtherServerWithFingerprint(string fingerprint, string processCode) =>
        throw new NotSupportedException();

    public void DisconnectByFingerprint(string fingerprint) => throw new NotSupportedException();
}
