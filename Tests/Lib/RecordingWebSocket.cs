using System.Net.WebSockets;
using EvoS.Framework.Network;
using EvoS.Framework.Network.WebSocket;

namespace Tests.Lib;

/// <summary>
/// A websocket that stays open, the client sending nothing, until <see cref="CloseFromClient"/>, and keeps the messages
/// sent over it. A connection's <c>RunConnection</c> over it returns at once with a task that completes after the
/// connection's close handler has run, once the client has closed the socket.
/// </summary>
public sealed class RecordingWebSocket : WebSocket
{
    private readonly TaskCompletionSource<WebSocketReceiveResult> _closed = new();
    private readonly MemoryStream _message = new(); // the message being sent, which may take several frames
    private WebSocketState _state = WebSocketState.Open;

    /// <summary>The messages sent over the socket, deserialized as the client would</summary>
    public List<WebSocketMessage> Sent { get; } = new();

    public void CloseFromClient()
    {
        _state = WebSocketState.CloseReceived;
        _closed.TrySetResult(new WebSocketReceiveResult(
            0, WebSocketMessageType.Close, true, WebSocketCloseStatus.NormalClosure, ""));
    }

    public override WebSocketCloseStatus? CloseStatus =>
        _state == WebSocketState.Open ? null : WebSocketCloseStatus.NormalClosure;

    public override string? CloseStatusDescription => null;
    public override WebSocketState State => _state;
    public override string? SubProtocol => null;

    public override Task<WebSocketReceiveResult> ReceiveAsync(
        ArraySegment<byte> buffer,
        CancellationToken cancellationToken) => _closed.Task;

    public override Task SendAsync(
        ArraySegment<byte> buffer,
        WebSocketMessageType messageType,
        bool endOfMessage,
        CancellationToken cancellationToken)
    {
        _message.Write(buffer.Array!, buffer.Offset, buffer.Count);
        if (endOfMessage)
        {
            Sent.Add((WebSocketMessage)EvosSerializer.Instance.Deserialize(new MemoryStream(_message.ToArray())));
            _message.SetLength(0);
        }
        return Task.CompletedTask;
    }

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
