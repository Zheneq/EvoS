using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Friend;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;

namespace CentralServer.LobbyServer.Session;

public interface IClientConnection
{
    long AccountId { get; }
    string Handle { get; }
    string UserName { get; }
    long SessionToken { get; }
    void Send(WebSocketMessage message);
    /// <summary>Sends the message to every connected client.</summary>
    void Broadcast(WebSocketMessage message);
    void SendSystemMessage(LocalizationPayload message);
    void SendSystemMessage(string text);
    void BroadcastRefreshFriendList();
    void RefreshFriendList();
    /// <summary>
    /// Sends the player's group to each of its members, or to the player alone if they have none. With
    /// <paramref name="resetReadyState"/>, all of them are reset first, since each update lists everyone's ready state.
    /// </summary>
    void BroadcastRefreshGroup(bool resetReadyState = false);
    /// <summary>Sends the player their group, once the client is ready for it (<see cref="SetLobbyReady"/>)</summary>
    void RefreshGroup();
    /// <summary>
    /// The client has been sent its <c>LobbyServerReadyNotification</c>, which carries its group: from now on
    /// <see cref="RefreshGroup"/> sends, starting with an update now. Called by
    /// <see cref="ISessionRegistry.OnPlayerReady"/>.
    /// </summary>
    void SetLobbyReady();
    bool IsInGroup();
    Game CurrentGame { get; }
    bool IsInGame();
    bool IsInCharacterSelect();
    bool IsInQueue();
    void OnAccountVisualsUpdated();
    void ResetReadyState();
    void SendGameUnassignmentNotification();
    PlayerOnlineStatus Status { get; set; }
    void OnGameAssigned(Game game);
    void JoinGame(Game game);
    bool LeaveGame(Game game);
    void OnStartGame(Game game);
    bool IsConnected { get; }
    void Initialize(long accountId, string userName, long sessionToken);
    void CloseConnection();
    string? ProxyName { get; }
    /// <summary>The connection's pre-login log context (its <c>conn</c> tag), stable until and past login.</summary>
    string ConnectionMark { get; }
    CharacterType? ActiveCharacterType { get; }
}
