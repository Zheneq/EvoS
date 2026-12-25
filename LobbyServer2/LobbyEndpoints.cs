using System.Net.WebSockets;
using System.Threading.Tasks;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer;
using EvoS.Framework;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace CentralServer;

/// <summary>The websocket endpoints of the lobby: the game clients' and the game servers'.</summary>
public static class LobbyEndpoints
{
    public const string GameClients = "/LobbyGameClientSessionManager";
    public const string GameServers = "/BridgeServer";

    // app: with the lobby's services (LobbyServices.AddLobbyServices)
    public static void Map(WebApplication app)
    {
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = EvosConfiguration.GetLobbyServerTimeOut()
        });
        app.Map(GameClients,
            sub => sub.Run(context => AcceptConnection(context,
                context.RequestServices.GetRequiredService<LobbyServerProtocol>(),
                // Ping game clients and drop those that stop answering, so that a crashed client does not stay
                // online until TCP gives up. Game servers keep the one-way keep-alive.
                new WebSocketAcceptContext { KeepAliveTimeout = EvosConfiguration.GetLobbyServerKeepAliveTimeout() })));
        app.Map(GameServers,
            sub => sub.Run(context => AcceptConnection(context,
                context.RequestServices.GetRequiredService<BridgeServerProtocol>())));
    }

    private static async Task AcceptConnection<TMessage>(
        HttpContext context,
        WebSocketBehaviorBase<TMessage> behavior,
        WebSocketAcceptContext acceptContext = null)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync(acceptContext ?? new WebSocketAcceptContext());
        await behavior.RunConnection(socket, context);
    }
}
