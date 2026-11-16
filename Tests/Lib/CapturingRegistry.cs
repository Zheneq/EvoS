using CentralServer.LobbyServer.Session;
using EvoS.Framework.Network.WebSocket;

namespace Tests.Lib;

/// <summary>
/// An <see cref="IHandlerRegistry"/> that keeps what a module registers, so a test can dispatch messages directly
/// into the module.
/// </summary>
public sealed class CapturingRegistry : IHandlerRegistry
{
    private readonly Dictionary<Type, Action<WebSocketMessage>> _handlers = new();

    void IHandlerRegistry.Register<T>(Action<T> handler)
    {
        _handlers[typeof(T)] = msg => handler((T)msg);
    }

    public void Dispatch<T>(T message) where T : WebSocketMessage
    {
        if (!_handlers.TryGetValue(typeof(T), out Action<WebSocketMessage>? handler))
        {
            throw new InvalidOperationException($"No handler registered for {typeof(T).Name}");
        }

        handler(message);
    }
}
