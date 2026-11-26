#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.Gamemode;

/// <summary>What a block keeps a player from doing.</summary>
[Flags]
public enum DisableFlags
{
    None            = 0,
    Queue           = 1 << 0, // the queue and readying up outside a game; every game type but Custom and Tutorial
    CustomGames     = 1 << 1, // creating or joining a game outside the queue; the Custom game type
    GroupManagement = 1 << 2, // inviting, joining, leaving, kicking, promoting
}

/// <summary>
/// Per-player blocks, each set by a source (e.g. a tournament event) with a reason shown to the player. The lobby's
/// handlers ask before a player queues, readies up, creates or joins a game, or changes their group (MatchmakingModule,
/// GameLifecycleModule, GroupModule), and the queue status a player gets shows the blocked game types as unavailable.
/// A player is blocked from something while any of their blocks covers it. Blocks are kept in memory only.
/// </summary>
public class GameTypeAvailabilityManager(IClientNotifier notifier)
{
    private static readonly ILog log = LogManager.GetLogger(typeof(GameTypeAvailabilityManager));

    // Blocks that change which game types a player sees as available, so the player gets a new queue status
    private const DisableFlags NotifyFlags = DisableFlags.Queue | DisableFlags.CustomGames;

    private readonly Lock _lock = new();
    // account id -> source -> block
    private readonly Dictionary<long, Dictionary<string, BlockInfo>> _blocks = new();

    public readonly record struct BlockInfo(string Source, string Reason, DisableFlags Flags);

    /// <summary>The failure for a response to a blocked request.</summary>
    public static LocalizationPayload LocalizedFailure => LocalizationPayload.Create("GameModeUnavailable@Global");

    public IReadOnlyList<BlockInfo> GetBlocks(long accountId)
    {
        lock (_lock)
        {
            return _blocks.TryGetValue(accountId, out Dictionary<string, BlockInfo>? sources)
                ? sources.Values.ToList()
                : [];
        }
    }

    /// <summary>Sets the source's block on the account, replacing the one it had.</summary>
    public void Block(long accountId, string source, string reason, DisableFlags flags)
    {
        ServerQueueConfigurationUpdateNotification? queueStatus;
        lock (_lock)
        {
            if (!_blocks.TryGetValue(accountId, out Dictionary<string, BlockInfo>? sources))
            {
                sources = new Dictionary<string, BlockInfo>();
                _blocks[accountId] = sources;
            }
            DisableFlags replacedFlags = sources.TryGetValue(source, out BlockInfo replaced) ? replaced.Flags : DisableFlags.None;
            sources[source] = new BlockInfo(source, reason, flags);
            queueStatus = QueueStatusToSend(accountId, flags | replacedFlags);
        }
        Send(accountId, queueStatus);
    }

    public void Unblock(long accountId, string source)
    {
        ServerQueueConfigurationUpdateNotification? queueStatus;
        lock (_lock)
        {
            if (!_blocks.TryGetValue(accountId, out Dictionary<string, BlockInfo>? sources)
                || !sources.Remove(source, out BlockInfo removed))
            {
                log.Error($"Attempted to remove nonexistent block {source} from {accountId}");
                return;
            }
            if (sources.Count == 0)
            {
                _blocks.Remove(accountId);
            }
            queueStatus = QueueStatusToSend(accountId, removed.Flags);
        }
        Send(accountId, queueStatus);
    }

    /// <summary>The reason of a block covering any of the flags, or null if the account has none.</summary>
    public string? GetBlockReason(long accountId, DisableFlags flags)
    {
        lock (_lock)
        {
            return GetBlockReasonLocked(accountId, flags);
        }
    }

    /// <summary>The game types available to the account: the lobby's, without those the account is blocked from.</summary>
    public ServerQueueConfigurationUpdateNotification GetQueueStatus(long accountId)
    {
        lock (_lock)
        {
            return BuildQueueStatus(accountId);
        }
    }

    private string? GetBlockReasonLocked(long accountId, DisableFlags flags)
    {
        if (!_blocks.TryGetValue(accountId, out Dictionary<string, BlockInfo>? sources))
        {
            return null;
        }
        foreach (BlockInfo block in sources.Values)
        {
            if ((block.Flags & flags) != 0)
            {
                return block.Reason;
            }
        }
        return null;
    }

    // Under the lock, so that it is the status right after the change. Sent after the lock is released.
    private ServerQueueConfigurationUpdateNotification? QueueStatusToSend(long accountId, DisableFlags changed)
    {
        return (changed & NotifyFlags) != 0 ? BuildQueueStatus(accountId) : null;
    }

    private void Send(long accountId, ServerQueueConfigurationUpdateNotification? queueStatus)
    {
        if (queueStatus is not null && notifier.IsOnline(accountId))
        {
            notifier.Send(accountId, queueStatus);
        }
    }

    // GameModeManager builds new availabilities on every call, so marking them for this account changes no one else's
    private ServerQueueConfigurationUpdateNotification BuildQueueStatus(long accountId)
    {
        Dictionary<GameType, GameTypeAvailability> availabilities = GameModeManager.GetGameTypeAvailabilities();
        foreach ((GameType gameType, GameTypeAvailability availability) in availabilities)
        {
            if (GetBlockReasonLocked(accountId, GameTypeFlags(gameType)) is not null)
            {
                availability.IsActive = false;
            }
        }

        return new ServerQueueConfigurationUpdateNotification
        {
            FreeRotationAdditions = new Dictionary<CharacterType, RequirementCollection>(),
            GameTypeAvailabilies = availabilities,
            TierInstanceNames = [],
            AllowBadges = true,
            NewPlayerPvPQueueDuration = 0,
        };
    }

    private static DisableFlags GameTypeFlags(GameType gameType) => gameType switch
    {
        GameType.Custom => DisableFlags.CustomGames,
        GameType.Tutorial => DisableFlags.None,
        _ => DisableFlags.Queue,
    };
}
