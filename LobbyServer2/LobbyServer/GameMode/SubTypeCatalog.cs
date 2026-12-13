using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework;
using log4net;

namespace CentralServer.LobbyServer.Gamemode;

// The sub types of the game types that have config files (SubTypeLoader.GameTypes), a SubTypeSnapshot each. Loaded at
// startup, where a load that fails throws, and again whenever one of a game type's files changes, which rebuilds that
// game type's snapshot only. A reload that fails is logged and keeps the last good snapshot.
public sealed class SubTypeCatalog : IDisposable
{
    private static readonly ILog log = LogManager.GetLogger(typeof(SubTypeCatalog));

    private readonly IConfigFiles _files;
    private readonly List<IDisposable> _watches = [];

    // Serializes the reloads, from the load to the event, so that a slow load cannot swap an older snapshot in over a
    // newer one and the events come in the order of the snapshots. Readers do not take it, so a handler of Changed can
    // read the catalog, and nothing else takes it, so a handler can take its own locks.
    private readonly Lock _reloadLock = new();

    private volatile ImmutableDictionary<GameType, SubTypeSnapshot> _snapshots;

    // Raised after a game type's snapshot was replaced, with the one it replaced, on the thread the file change was
    // reported on, one change at a time. Each handler is called on its own; one that throws is logged.
    public event Action<SubTypeChange> Changed;

    // watch: false loads the sub types once and never again, as for the pre-initialized MatchmakingManager.Instance,
    // which the container's replaces at startup: it must not reload, and raise Changed, next to the container's
    public SubTypeCatalog(IConfigFiles files, bool watch = true)
    {
        _files = files;
        _snapshots = SubTypeLoader.GameTypes.ToImmutableDictionary(gameType => gameType, Load);
        if (!watch)
        {
            return;
        }
        foreach (GameType gameType in SubTypeLoader.GameTypes)
        {
            foreach (string file in SubTypeLoader.FilesOf(gameType))
            {
                _watches.Add(files.Watch(file, () => Reload(gameType)));
            }
        }
    }

    // The game type's sub types now; null for a game type that has no config files
    public SubTypeSnapshot Get(GameType gameType) => _snapshots.GetValueOrDefault(gameType);

    private SubTypeSnapshot Load(GameType gameType)
    {
        SubTypeSnapshot snapshot = SubTypeLoader.Load(_files, gameType, error => log.Error(error));
        log.Info($"Loaded {snapshot.Count} {gameType} sub types: "
                 + string.Join(", ", snapshot.SubTypes.Select(subType => subType.LocalizedName)));
        foreach (var descriptor in snapshot.AsymmetricDescriptors.Values)
        {
            log.Info($"Registered asymmetric subtype '{descriptor.LocalizedName}' "
                     + $"(N={descriptor.NumControlledCharacters}, skip mm={descriptor.SkipMatchmaking}) "
                     + $"derived from '{descriptor.BaseSubTypeName}'");
        }
        return snapshot;
    }

    private void Reload(GameType gameType)
    {
        lock (_reloadLock)
        {
            SubTypeSnapshot loaded;
            try
            {
                loaded = Load(gameType);
            }
            catch (Exception e)
            {
                log.Error($"Failed to reload the {gameType} sub types, keeping the previous ones", e);
                return;
            }

            SubTypeSnapshot replaced = _snapshots[gameType];
            _snapshots = _snapshots.SetItem(gameType, loaded);
            Changed.InvokeEach(
                new SubTypeChange(gameType, replaced, loaded),
                $"Error in a handler of a change of the {gameType} sub types");
        }
    }

    public void Dispose()
    {
        foreach (IDisposable watch in _watches)
        {
            watch.Dispose();
        }
    }
}

public readonly record struct SubTypeChange(GameType GameType, SubTypeSnapshot Old, SubTypeSnapshot New)
{
    // The bits of a sub type mask that mean another sub type now: the old sub types that are not at the same index, by
    // name, in the new ones (moved, removed, renamed). Sub types added after the others, or changed in what they are,
    // change no bit. A sub type mask holds the first 16.
    public ushort ChangedBits
    {
        get
        {
            ushort bits = 0;
            for (int i = 0; i < Old.Count && i < 16; i++)
            {
                if (i >= New.Count || New.GetSubType(i).LocalizedName != Old.GetSubType(i).LocalizedName)
                {
                    bits |= (ushort)(1 << i);
                }
            }
            return bits;
        }
    }
}
