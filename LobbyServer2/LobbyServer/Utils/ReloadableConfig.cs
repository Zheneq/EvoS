using System;
using System.Collections.Generic;
using System.Threading;
using log4net;
using YamlDotNet.Serialization;

namespace CentralServer.LobbyServer.Utils;

public abstract class ReloadableConfig
{
    private static readonly List<ReloadableConfig> All = new();
    private static readonly Lock RegistryLock = new();

    protected static void Register(ReloadableConfig config)
    {
        lock (RegistryLock)
        {
            All.Add(config);
        }
    }

    public static void ShutdownAll()
    {
        lock (RegistryLock)
        {
            foreach (ReloadableConfig config in All)
            {
                config.Shutdown();
            }

            All.Clear();
        }
    }

    protected abstract void Shutdown();
}

// A YAML config that is loaded lazily on first Get() and hot-reloaded in the background when the file changes
// (IConfigFiles.Watch). Usage:
//
//     private static readonly ReloadableConfig<MyConfig> Config = new("my.yaml");
//     public static MyConfig Get() => Config.Get();
//
// The path is relative to the config directory. Fields read live via Get() pick up edits automatically; anything
// cached elsewhere at construction time will still need a restart.
public class ReloadableConfig<T> : ReloadableConfig where T : new()
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ReloadableConfig));

    private readonly IConfigFiles files;
    private readonly string path;
    private readonly Func<string, T> parse;
    private readonly Lock loadLock = new();

    private T instance;
    private IDisposable watch;
    private bool started;

    public ReloadableConfig(string path, Func<string, T> parse = null)
        : this(new ConfigFiles(), path, parse)
    {
        Register(this);
    }

    // On the given files, and not stopped by ShutdownAll; for tests
    internal ReloadableConfig(IConfigFiles files, string path, Func<string, T> parse = null)
    {
        this.files = files;
        this.path = path;
        this.parse = parse ?? DeserializeYaml;
    }

    private static T DeserializeYaml(string text)
    {
        return new DeserializerBuilder().Build().Deserialize<T>(text);
    }

    public T Get()
    {
        lock (loadLock)
        {
            if (!started)
            {
                Load();
                watch = files.Watch(path, Reload);
                started = true;
            }

            return instance;
        }
    }

    private void Load()
    {
        try
        {
            string text = files.ReadText(path);
            if (text is null)
            {
                if (instance == null)
                {
                    log.Info($"{path} not found, using defaults");
                    instance = new T();
                }

                // If the file was removed after we loaded it, keep the last known config.
                return;
            }

            instance = parse(text) ?? new T();
        }
        catch (Exception e)
        {
            log.Error($"Failed to (re)load {path}, keeping previous configuration", e);
            instance ??= new T();
        }
    }

    private void Reload()
    {
        lock (loadLock)
        {
            log.Info($"Reloading {path}");
            Load();
        }
    }

    protected override void Shutdown()
    {
        lock (loadLock)
        {
            watch?.Dispose();
            watch = null;
        }
    }
}
