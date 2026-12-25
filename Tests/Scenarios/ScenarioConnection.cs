using System.Net.WebSockets;
using System.Text;

namespace Tests.Scenarios;

/// <summary>
/// The far end of one of the lobby's websockets, a game client's or a game server's: sends messages and keeps what the
/// lobby sends, for the test to <see cref="Expect{T}"/>.
/// </summary>
public abstract class ScenarioConnection<TMessage>(string name) : IAsyncDisposable
    where TMessage : class
{
    // Real time: how long a message may take on a busy machine. The lobby's own waits are on the scenario's clock.
    private static readonly TimeSpan ExpectTimeout = TimeSpan.FromSeconds(10);

    private readonly ClientWebSocket _socket = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Lock _lock = new();
    private readonly List<TMessage> _received = [];
    private int _expected; // Messages up to the last one expected
    private TaskCompletionSource _changed = NewSignal();
    private Task _receiving = Task.CompletedTask;

    public string Name => name;

    /// <summary>Completes when the connection has ended, whichever side closed it.</summary>
    public Task Closed => _receiving;

    protected abstract byte[] Serialize(TMessage message);

    protected abstract TMessage Deserialize(byte[] data);

    /// <summary>Called for each message, in order, before the test can see it.</summary>
    protected virtual Task OnReceived(TMessage message) => Task.CompletedTask;

    protected async Task Open(Uri endpoint)
    {
        await _socket.ConnectAsync(endpoint, CancellationToken.None);
        _receiving = Task.Run(Receive);
    }

    public async Task Send(TMessage message)
    {
        byte[] data = Serialize(message);
        await _sendLock.WaitAsync();
        try
        {
            await _socket.SendAsync(data, WebSocketMessageType.Binary, true, CancellationToken.None);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// The next message of this type, which fits <paramref name="predicate"/>, after the last one expected. The others
    /// on the way are skipped, so expect messages in the order the lobby sends them.
    /// </summary>
    public async Task<T> Expect<T>(Func<T, bool>? predicate = null) where T : TMessage
    {
        DateTime deadline = DateTime.UtcNow + ExpectTimeout;
        while (true)
        {
            Task changed;
            lock (_lock)
            {
                for (int i = _expected; i < _received.Count; i++)
                {
                    if (_received[i] is T message && predicate?.Invoke(message) is not false)
                    {
                        _expected = i + 1;
                        return message;
                    }
                }
                changed = _changed.Task;
            }

            TimeSpan left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero || await Task.WhenAny(changed, Task.Delay(left)) != changed)
            {
                throw new TimeoutException(Describe<T>());
            }
        }
    }

    /// <summary>Every message of this type received so far, expected or not.</summary>
    public List<T> Received<T>() where T : TMessage
    {
        lock (_lock)
        {
            return _received.OfType<T>().ToList();
        }
    }

    /// <summary>The connection is lost: no close message, as when the program is killed.</summary>
    public async Task Drop()
    {
        _socket.Abort();
        await _receiving;
    }

    public async ValueTask DisposeAsync()
    {
        await Drop();
        _socket.Dispose();
    }

    private async Task Receive()
    {
        byte[] buffer = new byte[8192];
        try
        {
            while (true)
            {
                // The lobby sends a message in fragments
                using MemoryStream data = new();
                WebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(buffer, CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await _socket.CloseOutputAsync(
                            WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                        return;
                    }
                    data.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                TMessage message = Deserialize(data.ToArray());
                await OnReceived(message);
                TaskCompletionSource changed;
                lock (_lock)
                {
                    _received.Add(message);
                    changed = _changed;
                    _changed = NewSignal();
                }
                changed.SetResult();
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The connection was lost, or dropped by the test
        }
    }

    private string Describe<T>()
    {
        StringBuilder text = new($"{name} did not receive a {typeof(T).Name} that fits. ");
        lock (_lock)
        {
            text.Append($"Connection: {_socket.State}, {_receiving.Status} {_receiving.Exception?.GetBaseException()}. ");
            text.Append("Received since the last message expected: ");
            text.AppendJoin(", ", _received.Skip(_expected).Select(message => message.GetType().Name));
        }
        return text.ToString();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
