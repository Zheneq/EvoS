using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;

namespace CentralServer.LobbyServer.Session;

/// <summary>
/// The production <see cref="IClientNotifier"/>: thin delegation to the account's connection in the
/// session registry. Every method is a no-op when the account is offline.
/// </summary>
internal sealed class SessionManagerClientNotifier(ISessionRegistry sessionRegistry) : IClientNotifier
{
    public bool IsOnline(long accountId) =>
        sessionRegistry.GetClientConnection(accountId) is not null;

    public void Send(long accountId, WebSocketMessage message) =>
        sessionRegistry.GetClientConnection(accountId)?.Send(message);

    public void SendSystemMessage(long accountId, LocalizationPayload message) =>
        sessionRegistry.GetClientConnection(accountId)?.SendSystemMessage(message);

    public void SendSystemMessage(long accountId, string text) =>
        sessionRegistry.GetClientConnection(accountId)?.SendSystemMessage(text);

    public void MarkFriendListForUpdate(long accountId) =>
        sessionRegistry.GetClientConnection(accountId)?.BroadcastRefreshFriendList();

    public void BroadcastRefreshGroup(long accountId, bool resetReadyState) =>
        sessionRegistry.GetClientConnection(accountId)?.BroadcastRefreshGroup(resetReadyState);

    public void RefreshFriendList(long accountId) =>
        sessionRegistry.GetClientConnection(accountId)?.RefreshFriendList();

    public void NotifyJoinedGroup(long accountId) =>
        sessionRegistry.GetClientConnection(accountId)?.OnJoinGroup();

    public void NotifyLeftGroup(long accountId) =>
        sessionRegistry.GetClientConnection(accountId)?.OnLeaveGroup();

    public void NotifyGroupDisbanded(long accountId) =>
        sessionRegistry.GetClientConnection(accountId)?.OnGroupDisbanded();
}
