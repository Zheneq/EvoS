using System.Net.WebSockets;
using EvoS.Framework.Network;
using EvoS.Framework.Network.WebSocket;

namespace Tests.Lib;

/// <summary>
/// A websocket over which the client sends the given messages, then closes it: a connection's <c>RunConnection</c>
/// over it handles each message as one received from a client, in order, then runs its close handler.
/// Sending is a no-op.
/// </summary>
public sealed class ScriptedWebSocket : WebSocket
{
    private readonly Queue<byte[]> _messages;
    private int _offset; // into the message being received, which may take several reads
    private WebSocketState _state = WebSocketState.Open;

    public ScriptedWebSocket(params WebSocketMessage[] messages)
    {
        _messages = new Queue<byte[]>(messages.Select(Serialize));
    }

    private static byte[] Serialize(WebSocketMessage message)
    {
        MemoryStream stream = new();
        EvosSerializer.Instance.Serialize(stream, message);
        return stream.ToArray();
    }

    public override WebSocketCloseStatus? CloseStatus =>
        _state == WebSocketState.Open ? null : WebSocketCloseStatus.NormalClosure;

    public override string? CloseStatusDescription => null;
    public override WebSocketState State => _state;
    public override string? SubProtocol => null;

    public override Task<WebSocketReceiveResult> ReceiveAsync(
        ArraySegment<byte> buffer,
        CancellationToken cancellationToken)
    {
        if (_state != WebSocketState.Open || !_messages.TryPeek(out byte[]? message))
        {
            _state = WebSocketState.CloseReceived;
            return Task.FromResult(new WebSocketReceiveResult(
                0, WebSocketMessageType.Close, true, WebSocketCloseStatus.NormalClosure, ""));
        }

        int count = Math.Min(buffer.Count, message.Length - _offset);
        Array.Copy(message, _offset, buffer.Array!, buffer.Offset, count);
        _offset += count;
        bool endOfMessage = _offset == message.Length;
        if (endOfMessage)
        {
            _messages.Dequeue();
            _offset = 0;
        }
        return Task.FromResult(new WebSocketReceiveResult(count, WebSocketMessageType.Binary, endOfMessage));
    }

    public override Task SendAsync(
        ArraySegment<byte> buffer,
        WebSocketMessageType messageType,
        bool endOfMessage,
        CancellationToken cancellationToken) => Task.CompletedTask;

    public override Task CloseAsync(
        WebSocketCloseStatus closeStatus,
        string? statusDescription,
        CancellationToken cancellationToken)
    {
        _state = WebSocketState.Closed;
        return Task.CompletedTask;
    }

    public override Task CloseOutputAsync(
        WebSocketCloseStatus closeStatus,
        string? statusDescription,
        CancellationToken cancellationToken) => CloseAsync(closeStatus, statusDescription, cancellationToken);

    public override void Abort()
    {
        _state = WebSocketState.Aborted;
    }

    public override void Dispose()
    {
    }
}
