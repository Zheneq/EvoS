using EvoS.Framework.Network.WebSocket;

namespace CentralServer.LobbyServer.Session;

/// <summary>
/// Transitional static access point for <see cref="IClientNotifier"/>, for classes that do not receive it
/// through their constructor yet. In production it holds the container's notifier
/// (<see cref="LobbyServices.BindStaticInstances"/>); tests swap the implementation via
/// <see cref="Set"/> / <see cref="Reset"/> inside a <c>ClientNotifierScope</c>.
/// TODO remove once tests build their own graph with a recording notifier
/// </summary>
public static class ClientNotifier
{
    private static volatile IClientNotifier _instance = CreateDefault();

    public static IClientNotifier Get() => _instance;

    /// <summary>
    /// Forwards every call to whatever <see cref="Get"/> returns at the time of the call. For objects that take
    /// an <see cref="IClientNotifier"/> but are shared by tests (the pre-initialized static instances, the test
    /// lobby), so that a <c>ClientNotifierScope</c> still reaches them.
    /// </summary>
    internal static IClientNotifier Ambient { get; } = new AmbientClientNotifier();

    internal static void Set(IClientNotifier notifier) => _instance = notifier;

    internal static void Reset() => _instance = CreateDefault();

    private static IClientNotifier CreateDefault() => new SessionManagerClientNotifier(SessionManager.Instance);

    private sealed class AmbientClientNotifier : IClientNotifier
    {
        public bool IsOnline(long accountId) => Get().IsOnline(accountId);

        public void Send(long accountId, WebSocketMessage message) => Get().Send(accountId, message);

        public void SendSystemMessage(long accountId, LocalizationPayload message) =>
            Get().SendSystemMessage(accountId, message);

        public void SendSystemMessage(long accountId, string text) => Get().SendSystemMessage(accountId, text);

        public void MarkFriendListForUpdate(long accountId) => Get().MarkFriendListForUpdate(accountId);

        public void RefreshFriendList(long accountId) => Get().RefreshFriendList(accountId);

        public void BroadcastRefreshGroup(long accountId, bool resetReadyState) =>
            Get().BroadcastRefreshGroup(accountId, resetReadyState);

        public void NotifyJoinedGroup(long accountId) => Get().NotifyJoinedGroup(accountId);

        public void NotifyLeftGroup(long accountId) => Get().NotifyLeftGroup(accountId);

        public void NotifyGroupDisbanded(long accountId) => Get().NotifyGroupDisbanded(accountId);
    }
}
