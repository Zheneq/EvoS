using System;
using System.Collections.Generic;
using System.Net;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;

namespace CentralServer.LobbyServer.Session;

public interface ISessionRegistry
{
    /// <summary>
    /// A player's session is about to start: their connection is initialized but not registered yet,
    /// so <see cref="GetClientConnection"/> does not return it. Raised under the session lock.
    /// </summary>
    event Action<long> OnSessionStarting;

    /// <summary>
    /// A player's session has started: their connection is registered, so <see cref="GetClientConnection"/> returns
    /// it. Raised after the session lock is released, so a handler may call back into the registry. Not raised when
    /// <see cref="OnPlayerConnect"/> rejects the connection. A handler that throws is logged; the other handlers still
    /// run and the login succeeds.
    /// </summary>
    event Action<IClientConnection> OnSessionStarted;

    /// <summary>
    /// A player's client has logged in: <see cref="OnPlayerReady"/> was called once the client was sent its
    /// <c>LobbyServerReadyNotification</c>. The client handles messages in order, so what a handler sends reaches a
    /// client that has its lobby state, unlike what an <see cref="OnSessionStarted"/> handler sends. The connection
    /// sends group updates by then. Not raised for a connection that no longer holds the session. A handler that
    /// throws is logged; the other handlers still run.
    /// </summary>
    event Action<IClientConnection> OnSessionReady;

    /// <summary>
    /// A player's session has ended: their connection closed (<see cref="OnPlayerDisconnect"/>) or the session was
    /// killed (<see cref="KillSession"/>, which a new login does as well). The player is already offline. Not raised
    /// when a connection that no longer holds the session closes. Raised under the session lock, so that a new
    /// session cannot start before the end of the previous one is handled. A handler that throws is logged; the
    /// other handlers and the rest of the teardown still run.
    /// </summary>
    event Action<long> OnSessionEnded;

    IClientConnection? GetClientConnection(long accountId);
    LobbySessionInfo? GetSessionInfo(long accountId);

    /// <summary>Whether the player is online with a client that has no EvoS changes.</summary>
    bool IsVanilla(long accountId);

    IEnumerable<long> GetOnlinePlayers();
    long? GetOnlinePlayerByHandle(string handle);
    long? GetOnlinePlayerByHandleOrUsername(string handleOrUsername);
    /// <summary>
    /// Creates a (connecting) session for an account. When <paramref name="rejectIfActive"/> is set (the
    /// fresh-login path), the "already logged in" check covers both established sessions and logins still
    /// waiting for their websocket connect, and it happens under the same lock as
    /// OnPlayerConnect/OnPlayerDisconnect, so two concurrent logins cannot both pass the check.
    /// The reconnection path leaves it false, since reconnecting to an existing session is expected.
    /// When <paramref name="hasLiveGame"/> is set, the previous session's token is kept so that the player
    /// can reconnect to their game.
    /// </summary>
    LobbySessionInfo CreateSession(long accountId, LobbySessionInfo connectingSessionInfo,
        IPAddress ipAddress, bool hasLiveGame, bool rejectIfActive = false);

    /// <summary>Tells every connected client that the server is shutting down, so that it does not log in again.</summary>
    void NotifyServerShutdown();

    /// <summary>
    /// Whether the account has an established session or a login still waiting for its websocket connect,
    /// i.e. whether <see cref="CreateSession"/> with rejectIfActive would reject a fresh login right now.
    /// </summary>
    bool HasActiveSession(long accountId);

    /// <summary>
    /// A client registered on its websocket: checks it against the session <see cref="CreateSession"/> made,
    /// initializes the connection and registers it. Throws <c>RegisterGameException</c> if the session is
    /// missing or stale or the account is banned.
    /// </summary>
    void OnPlayerConnect(IClientConnection client, RegisterGameClientRequest registerRequest);

    /// <summary>
    /// The client <see cref="OnPlayerConnect"/> registered has been sent its <c>LobbyServerReadyNotification</c>:
    /// lets the connection send group updates (<see cref="IClientConnection.SetLobbyReady"/>), then raises
    /// <see cref="OnSessionReady"/>. Does nothing if the connection no longer holds the session.
    /// </summary>
    void OnPlayerReady(IClientConnection client);

    /// <summary>
    /// A client's websocket closed. If the connection still holds the account's current session (a reconnect
    /// may already have replaced it), the session is kept as disconnected so that the player can reconnect.
    /// </summary>
    void OnPlayerDisconnect(IClientConnection client);

    LobbySessionInfo? GetDisconnectedSessionInfo(long accountId);
    LobbySessionInfo? KillSession(long accountId);
    void Broadcast(WebSocketMessage message);
}
