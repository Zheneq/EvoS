using CentralServer.LobbyServer.Utils;

namespace Tests.Lib;

/// <summary>
/// In-memory <see cref="IConfigFiles"/>: a test sets a file's text (<see cref="With"/> before the code under test reads
/// it, <see cref="Write"/> and <see cref="Delete"/> after, which call the file's watches at once, on the test's thread)
/// and can make reading a file throw (<see cref="ReadFailures"/>).
/// </summary>
public sealed class FakeConfigFiles : IConfigFiles
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, string> _texts = new();
    private readonly List<Watching> _watches = [];

    // Thrown by ReadText for the file, as by one that cannot be read
    public Dictionary<string, Exception> ReadFailures { get; } = new();

    // The watches not disposed
    public int Watches
    {
        get
        {
            lock (_lock)
            {
                return _watches.Count;
            }
        }
    }

    public FakeConfigFiles With(string path, string text)
    {
        lock (_lock)
        {
            _texts[path] = text;
        }
        return this;
    }

    public void Write(string path, string text)
    {
        With(path, text);
        Notify(path);
    }

    public void Delete(string path)
    {
        lock (_lock)
        {
            _texts.Remove(path);
        }
        Notify(path);
    }

    public string? ReadText(string path)
    {
        if (ReadFailures.TryGetValue(path, out Exception? failure))
        {
            throw failure;
        }
        lock (_lock)
        {
            return _texts.GetValueOrDefault(path);
        }
    }

    public IDisposable Watch(string path, Action onChanged)
    {
        Watching watch = new(this, path, onChanged);
        lock (_lock)
        {
            _watches.Add(watch);
        }
        return watch;
    }

    private void Notify(string path)
    {
        List<Watching> watches;
        lock (_lock)
        {
            watches = _watches.Where(watch => watch.Path == path).ToList();
        }
        foreach (Watching watch in watches)
        {
            watch.OnChanged();
        }
    }

    private sealed class Watching(FakeConfigFiles owner, string path, Action onChanged) : IDisposable
    {
        public string Path => path;

        public Action OnChanged => onChanged;

        public void Dispose()
        {
            lock (owner._lock)
            {
                owner._watches.Remove(this);
            }
        }
    }
}
