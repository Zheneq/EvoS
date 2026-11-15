using System.Net;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;

namespace Tests.Lib;

/// <summary>
/// Session registry for tests that build a manager of their own: a player is online from
/// <see cref="StartSession(long)"/> on, with a <see cref="RecordingClientConnection"/> or a connection the test
/// passes in. Logging in, disconnecting, broadcasting and session info are not supported.
/// </summary>
public class FakeSessionRegistry : ISessionRegistry
{
    private readonly Dictionary<long, IClientConnection> _connections = new();

    public event Action<long>? OnSessionStarting;

    /// <summary>
    /// Starts a session the way a login does: raises <see cref="OnSessionStarting"/>, then registers the
    /// connection (replacing the player's previous one).
    /// </summary>
    public RecordingClientConnection StartSession(long accountId) =>
        StartSession(new RecordingClientConnection { AccountId = accountId });

    /// <inheritdoc cref="StartSession(long)"/>
    /// <remarks>The session is for <paramref name="conn"/>'s account, which the connection must know already.</remarks>
    public T StartSession<T>(T conn) where T : IClientConnection
    {
        OnSessionStarting?.Invoke(conn.AccountId);
        return Attach(conn);
    }

    /// <summary>
    /// Registers the connection (replacing the player's previous one) without starting a session:
    /// <see cref="OnSessionStarting"/> is not raised, so the player stays in whatever group they are in, or in none.
    /// For setting up an online player in a given state.
    /// </summary>
    public T Attach<T>(T conn) where T : IClientConnection
    {
        _connections[conn.AccountId] = conn;
        return conn;
    }

    public IClientConnection? GetClientConnection(long accountId) => _connections.GetValueOrDefault(accountId);

    public IEnumerable<long> GetOnlinePlayers() => _connections.Keys.ToList();

    public LobbySessionInfo? GetSessionInfo(long accountId) => throw new NotSupportedException();

    public long? GetOnlinePlayerByHandle(string handle) => throw new NotSupportedException();

    // By the connection's handle and user name, where the session manager reads the session's
    public long? GetOnlinePlayerByHandleOrUsername(string handleOrUsername) =>
        _connections.Values
            .FirstOrDefault(conn => conn.Handle == handleOrUsername || conn.UserName == handleOrUsername)
            ?.AccountId;

    public LobbySessionInfo CreateSession(long accountId, LobbySessionInfo connectingSessionInfo,
        IPAddress ipAddress, bool hasLiveGame, bool rejectIfActive = false) => throw new NotSupportedException();

    public void OnPlayerConnect(IClientConnection client, RegisterGameClientRequest registerRequest) =>
        throw new NotSupportedException();

    public void OnPlayerDisconnect(IClientConnection client) => throw new NotSupportedException();

    public LobbySessionInfo? GetDisconnectedSessionInfo(long accountId) => throw new NotSupportedException();

    public LobbySessionInfo? KillSession(long accountId) => throw new NotSupportedException();

    public void Broadcast(WebSocketMessage message) => throw new NotSupportedException();
}
