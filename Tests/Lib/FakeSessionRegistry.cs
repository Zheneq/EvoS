using System.Net;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;

namespace Tests.Lib;

/// <summary>
/// Session registry for tests that build a manager of their own: a player is online from
/// <see cref="StartSession"/> on, with a <see cref="RecordingClientConnection"/>. Logging in, disconnecting and
/// broadcasting are not supported.
/// </summary>
public class FakeSessionRegistry : ISessionRegistry
{
    private readonly Dictionary<long, RecordingClientConnection> _connections = new();

    public event Action<long>? OnSessionStarting;

    /// <summary>
    /// Starts a session the way a login does: raises <see cref="OnSessionStarting"/>, then registers the
    /// connection (replacing the player's previous one).
    /// </summary>
    public RecordingClientConnection StartSession(long accountId)
    {
        OnSessionStarting?.Invoke(accountId);
        RecordingClientConnection conn = new() { AccountId = accountId };
        _connections[accountId] = conn;
        return conn;
    }

    public IClientConnection? GetClientConnection(long accountId) => _connections.GetValueOrDefault(accountId);

    public IEnumerable<long> GetOnlinePlayers() => _connections.Keys.ToList();

    public LobbySessionInfo? GetSessionInfo(long accountId) => throw new NotSupportedException();

    public long? GetOnlinePlayerByHandle(string handle) => throw new NotSupportedException();

    public long? GetOnlinePlayerByHandleOrUsername(string handleOrUsername) => throw new NotSupportedException();

    public LobbySessionInfo CreateSession(long accountId, LobbySessionInfo connectingSessionInfo,
        IPAddress ipAddress, bool hasLiveGame, bool rejectIfActive = false) => throw new NotSupportedException();

    public void OnPlayerConnect(IClientConnection client, RegisterGameClientRequest registerRequest) =>
        throw new NotSupportedException();

    public void OnPlayerDisconnect(IClientConnection client) => throw new NotSupportedException();

    public LobbySessionInfo? GetDisconnectedSessionInfo(long accountId) => throw new NotSupportedException();

    public LobbySessionInfo? KillSession(long accountId) => throw new NotSupportedException();

    public void Broadcast(WebSocketMessage message) => throw new NotSupportedException();
}
