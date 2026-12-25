using System.Net;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;

namespace Tests.Lib;

/// <summary>
/// Session registry for tests that build a manager of their own: a player is online from
/// <see cref="StartSession(long)"/> on, with a <see cref="RecordingClientConnection"/> or a connection the test
/// passes in, until <see cref="EndSession"/> or a disconnect of that connection. Session info is made from the
/// connection. Logging in, killing sessions and broadcasting are not supported.
/// </summary>
public class FakeSessionRegistry : ISessionRegistry
{
    private readonly Dictionary<long, IClientConnection> _connections = new();

    public event Action<long>? OnSessionStarting;
    public event Action<IClientConnection>? OnSessionStarted;
    public event Action<IClientConnection>? OnSessionReady;
    public event Action<long>? OnSessionEnded;

    /// <summary>
    /// Starts a session the way a login does: raises <see cref="OnSessionStarting"/>, registers the
    /// connection (replacing the player's previous one), then raises <see cref="OnSessionStarted"/>.
    /// </summary>
    public RecordingClientConnection StartSession(long accountId) =>
        StartSession(new RecordingClientConnection { AccountId = accountId });

    /// <inheritdoc cref="StartSession(long)"/>
    /// <remarks>The session is for <paramref name="conn"/>'s account, which the connection must know already.</remarks>
    public T StartSession<T>(T conn) where T : IClientConnection
    {
        OnSessionStarting?.Invoke(conn.AccountId);
        Attach(conn);
        OnSessionStarted?.Invoke(conn);
        return conn;
    }

    /// <summary>
    /// Registers the connection (replacing the player's previous one) without starting a session:
    /// <see cref="OnSessionStarting"/> and <see cref="OnSessionStarted"/> are not raised, so the player stays in
    /// whatever group they are in, or in none.
    /// For setting up an online player in a given state.
    /// </summary>
    public T Attach<T>(T conn) where T : IClientConnection
    {
        _connections[conn.AccountId] = conn;
        return conn;
    }

    /// <summary>
    /// Ends the player's session the way a disconnect does: unregisters their connection, if any, then raises
    /// <see cref="OnSessionEnded"/> (every time, so that a test can end a session twice).
    /// </summary>
    public void EndSession(long accountId)
    {
        _connections.Remove(accountId);
        OnSessionEnded?.Invoke(accountId);
    }

    public IClientConnection? GetClientConnection(long accountId) => _connections.GetValueOrDefault(accountId);

    public IEnumerable<long> GetOnlinePlayers() => _connections.Keys.ToList();

    // Made from the player's connection, where the session manager keeps the login's
    public LobbySessionInfo? GetSessionInfo(long accountId) =>
        _connections.TryGetValue(accountId, out IClientConnection? conn)
            ? new LobbySessionInfo
            {
                AccountId = accountId,
                Handle = conn.Handle,
                UserName = conn.UserName,
                SessionToken = conn.SessionToken,
            }
            : null;

    /// <summary>The players <see cref="IsVanilla"/> is true for.</summary>
    public HashSet<long> VanillaPlayers { get; } = [];

    public bool IsVanilla(long accountId) => VanillaPlayers.Contains(accountId);

    public long? GetOnlinePlayerByHandle(string handle) => throw new NotSupportedException();

    // By the connection's handle and user name, where the session manager reads the session's
    public long? GetOnlinePlayerByHandleOrUsername(string handleOrUsername) =>
        _connections.Values
            .FirstOrDefault(conn => conn.Handle == handleOrUsername || conn.UserName == handleOrUsername)
            ?.AccountId;

    /// <summary>How many times the registry was asked to tell the clients that the server is shutting down.</summary>
    public int ServerShutdownNotifications { get; private set; }

    public void NotifyServerShutdown() => ServerShutdownNotifications++;

    // Online counts; the fake has no logins in progress
    public bool HasActiveSession(long accountId) => _connections.ContainsKey(accountId);

    public LobbySessionInfo CreateSession(long accountId, LobbySessionInfo connectingSessionInfo,
        IPAddress ipAddress, bool hasLiveGame, bool rejectIfActive = false) => throw new NotSupportedException();

    public void OnPlayerConnect(IClientConnection client, RegisterGameClientRequest registerRequest) =>
        throw new NotSupportedException();

    // Only for the connection that holds the session, as the session manager does
    public void OnPlayerReady(IClientConnection client)
    {
        if (_connections.GetValueOrDefault(client.AccountId) == client)
        {
            client.SetLobbyReady();
            OnSessionReady?.Invoke(client);
        }
    }

    // Ends the session only if the connection still holds it, as the session manager does
    public void OnPlayerDisconnect(IClientConnection client)
    {
        if (_connections.GetValueOrDefault(client.AccountId) == client)
        {
            EndSession(client.AccountId);
        }
    }

    public LobbySessionInfo? GetDisconnectedSessionInfo(long accountId) => throw new NotSupportedException();

    public LobbySessionInfo? KillSession(long accountId) => throw new NotSupportedException();

    public void Broadcast(WebSocketMessage message) => throw new NotSupportedException();
}
