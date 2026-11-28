using CentralServer.BridgeServer;

namespace Tests.Lib;

/// <summary>
/// Server pool for tests that build a matchmaking queue or a key manager of their own: it answers whether a server is
/// available (none until the test sets <see cref="Available"/>; <see cref="FailNextCheck"/> makes the next check
/// throw, and <see cref="OnNextCheck"/> runs something on it) and whether another server uses a key, and records disconnections by key. It never raises
/// <see cref="OnServerReconnected"/>.
/// </summary>
public class FakeServerPool : IServerPool
{
    public bool Available { get; set; }

    /// <summary>When set, the next availability check throws, as a broken server pool would, and clears it.</summary>
    public bool FailNextCheck { get; set; }

    /// <summary>Runs once, on the next availability check, before it answers; cleared before it runs.</summary>
    public Action? OnNextCheck { get; set; }

    /// <summary>What <see cref="HasOtherServerWithFingerprint"/> answers.</summary>
    public bool OtherServerHasFingerprint { get; set; }

    public List<string> DisconnectedFingerprints { get; } = [];

    public event Action<BridgeServerProtocol>? OnServerReconnected
    {
        add { }
        remove { }
    }

    public bool IsAnyServerAvailable()
    {
        Action? onCheck = OnNextCheck;
        OnNextCheck = null;
        onCheck?.Invoke();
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

    public bool HasOtherServerWithFingerprint(string fingerprint, string processCode) => OtherServerHasFingerprint;

    public void DisconnectByFingerprint(string fingerprint) => DisconnectedFingerprints.Add(fingerprint);
}
