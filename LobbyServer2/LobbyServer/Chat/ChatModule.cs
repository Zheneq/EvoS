using CentralServer.LobbyServer.Session;
using EvoS.Framework.Network.NetworkMessages;
using log4net;

namespace CentralServer.LobbyServer.Chat;

public class ChatModule : ILobbyModule
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ChatModule));
    private readonly IClientConnection _conn;
    private readonly ChatManager _chat;

    public ChatModule(IClientConnection conn, ChatManager chat)
    {
        _conn = conn;
        _chat = chat;
    }

    public void Register(IHandlerRegistry registry)
    {
        registry.Register<ChatNotification>(HandleChatNotification);
        registry.Register<GroupChatRequest>(HandleGroupChatRequest);
    }

    private void HandleChatNotification(ChatNotification notification)
    {
        _chat.HandleChatNotification(_conn, notification);
    }

    private void HandleGroupChatRequest(GroupChatRequest request)
    {
        _chat.HandleGroupChatRequest(_conn, request);
    }
}
