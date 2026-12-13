using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using log4net;

namespace CentralServer.LobbyServer.Utils;

// The config files in a directory (Config, relative to the working directory, unless given another), watched with a
// FileSystemWatcher each. Disposing it stops every watch.
public sealed class ConfigFiles(string directory = "Config") : IConfigFiles, IDisposable
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ConfigFiles));

    // Collapses a burst of events (editors fire several per save) into one call
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(250);
    private const int ReadAttempts = 5;
    private static readonly TimeSpan ReadRetryDelay = TimeSpan.FromMilliseconds(100);

    private readonly Lock _lock = new();
    private readonly List<FileWatch> _watches = [];
    private bool _disposed;

    public string ReadText(string path)
    {
        string fullPath = Path.Combine(directory, path);
        // The writer may still hold the file when a change event fires; retry briefly
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return File.ReadAllText(fullPath);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (IOException e) when (attempt < ReadAttempts)
            {
                log.Warn($"Could not read {fullPath} (attempt {attempt}), retrying: {e.Message}");
                Thread.Sleep(ReadRetryDelay);
            }
        }
    }

    public IDisposable Watch(string path, Action onChanged)
    {
        FileWatch watch = new(this, Path.Combine(directory, path), onChanged);
        lock (_lock)
        {
            if (_disposed)
            {
                return watch;
            }
            _watches.Add(watch);
        }
        watch.Start();
        return watch;
    }

    public void Dispose()
    {
        List<FileWatch> watches;
        lock (_lock)
        {
            _disposed = true;
            watches = [.. _watches];
            _watches.Clear();
        }

        foreach (FileWatch watch in watches)
        {
            watch.Stop();
        }
    }

    private void Remove(FileWatch watch)
    {
        lock (_lock)
        {
            _watches.Remove(watch);
        }
    }

    private sealed class FileWatch(ConfigFiles owner, string fullPath, Action onChanged) : IDisposable
    {
        private readonly Lock _lock = new();
        private FileSystemWatcher _watcher;
        private Timer _debounceTimer;
        private bool _stopped;

        public void Start()
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(fullPath));
            if (dir == null || !Directory.Exists(dir))
            {
                log.Warn($"Cannot watch {fullPath} for changes: directory does not exist");
                return;
            }

            // Watch the directory (not the file), and include FileName so that editors which save via a temp file
            // and a rename still trigger a call
            FileSystemWatcher watcher = new(dir, Path.GetFileName(fullPath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
            };
            watcher.Changed += OnChanged;
            watcher.Created += OnChanged;
            watcher.Deleted += OnChanged;
            watcher.Renamed += OnChanged;
            watcher.Error += OnError;
            lock (_lock)
            {
                if (_stopped)
                {
                    watcher.Dispose();
                    return;
                }
                _watcher = watcher;
                _debounceTimer = new Timer(_ => Call());
            }
            watcher.EnableRaisingEvents = true;
            log.Info($"Watching {fullPath} for changes");
        }

        private void OnChanged(object sender, FileSystemEventArgs e)
        {
            lock (_lock)
            {
                _debounceTimer?.Change(DebounceDelay, Timeout.InfiniteTimeSpan);
            }
        }

        private void OnError(object sender, ErrorEventArgs e)
        {
            // Buffer overflow etc. - we may have missed events, so resync
            log.Warn($"FileSystemWatcher error for {fullPath}, calling to resync", e.GetException());
            Call();
        }

        private void Call()
        {
            lock (_lock)
            {
                if (_stopped)
                {
                    return;
                }
            }

            try
            {
                onChanged();
            }
            catch (Exception e)
            {
                log.Error($"Failed to handle a change of {fullPath}", e);
            }
        }

        public void Dispose()
        {
            owner.Remove(this);
            Stop();
        }

        public void Stop()
        {
            FileSystemWatcher watcher;
            Timer debounceTimer;
            lock (_lock)
            {
                if (_stopped)
                {
                    return;
                }
                _stopped = true;
                watcher = _watcher;
                debounceTimer = _debounceTimer;
                _watcher = null;
                _debounceTimer = null;
            }

            if (watcher != null)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Changed -= OnChanged;
                watcher.Created -= OnChanged;
                watcher.Deleted -= OnChanged;
                watcher.Renamed -= OnChanged;
                watcher.Error -= OnError;
                watcher.Dispose();
            }
            debounceTimer?.Dispose();
        }
    }
}
