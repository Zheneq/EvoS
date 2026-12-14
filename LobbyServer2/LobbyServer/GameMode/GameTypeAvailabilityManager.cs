#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CentralServer.LobbyServer.Practice;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Tutorial;
using EvoS.Framework;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.Gamemode;

/// <summary>What a block keeps a player from doing.</summary>
[Flags]
public enum DisableFlags
{
    None            = 0,
    Games           = 1 << 0, // being in the queue, readying up outside a game, creating or joining any game; every game type
    GroupManagement = 1 << 1, // inviting, joining, leaving, kicking, promoting
}

/// <summary>
/// Per-player blocks, each set by a source (e.g. a tournament event) with a reason shown to the player. The lobby's
/// handlers ask before a player queues, readies up, creates or joins a game, or changes their group (MatchmakingModule,
/// GameLifecycleModule, CustomGameModule, GroupModule), and the queue status a player gets shows every game type as
/// unavailable while they are blocked from games. MatchmakingManager keeps a group with a member blocked from games out
/// of the queue, taking it out when the block is set (<see cref="GamesBlocked"/>). A player is blocked from something
/// while any of their blocks covers it. Blocks are kept in memory only. By design, a game the player is already in is
/// not affected: whoever sets the block handles that. Replays are not covered either: the client plays them without
/// asking the lobby. The queue status is built from the sub type catalog's sub types and the game types the lobby
/// config makes available.
/// </summary>
public class GameTypeAvailabilityManager(IClientNotifier notifier, SubTypeCatalog subTypes)
{
    private static readonly ILog log = LogManager.GetLogger(typeof(GameTypeAvailabilityManager));

    /// <summary>
    /// Raised with the account after a block covering <see cref="DisableFlags.Games"/> is set, outside the lock, even
    /// if the player's new queue status could not be sent. A handler that throws is logged; the other handlers still
    /// run, and the block stays set.
    /// </summary>
    public event Action<long> GamesBlocked = delegate { };

    // Blocks that change which game types a player sees as available, so the player gets a new queue status
    private const DisableFlags NotifyFlags = DisableFlags.Games;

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
        SetBlock(accountId, source, reason, flags, expectBlock: null);
    }

    /// <summary>Sets the source's block on the account, unless the account already has one from that source.</summary>
    /// <returns>Whether the block was set.</returns>
    public bool TryAddBlock(long accountId, string source, string reason, DisableFlags flags)
    {
        return SetBlock(accountId, source, reason, flags, expectBlock: false);
    }

    /// <summary>Replaces the source's block on the account, if the account has one from that source.</summary>
    /// <returns>Whether the block was replaced.</returns>
    public bool TryReplaceBlock(long accountId, string source, string reason, DisableFlags flags)
    {
        return SetBlock(accountId, source, reason, flags, expectBlock: true);
    }

    // With expectBlock set, only if the account has a block from the source (true) or has none (false)
    private bool SetBlock(long accountId, string source, string reason, DisableFlags flags, bool? expectBlock)
    {
        ServerQueueConfigurationUpdateNotification? queueStatus;
        lock (_lock)
        {
            BlockInfo replaced = default; // Flags None if there is none
            bool hasBlock = _blocks.TryGetValue(accountId, out Dictionary<string, BlockInfo>? sources)
                            && sources.TryGetValue(source, out replaced);
            if (expectBlock is not null && expectBlock != hasBlock)
            {
                return false;
            }
            if (sources is null)
            {
                sources = new Dictionary<string, BlockInfo>();
                _blocks[accountId] = sources;
            }
            sources[source] = new BlockInfo(source, reason, flags);
            queueStatus = QueueStatusToSend(accountId, flags | replaced.Flags);
        }
        Send(accountId, queueStatus);
        if ((flags & DisableFlags.Games) != 0)
        {
            GamesBlocked.InvokeEach(accountId, $"Failed to handle a games block on {accountId}");
        }
        return true;
    }

    /// <summary>Removes the source's block from the account.</summary>
    /// <returns>Whether the account had a block from that source.</returns>
    public bool Unblock(long accountId, string source)
    {
        ServerQueueConfigurationUpdateNotification? queueStatus;
        lock (_lock)
        {
            if (!_blocks.TryGetValue(accountId, out Dictionary<string, BlockInfo>? sources)
                || !sources.Remove(source, out BlockInfo removed))
            {
                return false;
            }
            if (sources.Count == 0)
            {
                _blocks.Remove(accountId);
            }
            queueStatus = QueueStatusToSend(accountId, removed.Flags);
        }
        Send(accountId, queueStatus);
        return true;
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
    // Building or sending one can fail; that is logged, and the change it follows stands: a block is still followed by
    // GamesBlocked, whose handlers take the player's group out of the queue.
    private ServerQueueConfigurationUpdateNotification? QueueStatusToSend(long accountId, DisableFlags changed)
    {
        if ((changed & NotifyFlags) == 0)
        {
            return null;
        }

        try
        {
            return BuildQueueStatus(accountId);
        }
        catch (Exception e)
        {
            log.Error($"Failed to build the queue status of {accountId} after a block change", e);
            return null;
        }
    }

    private void Send(long accountId, ServerQueueConfigurationUpdateNotification? queueStatus)
    {
        if (queueStatus is null)
        {
            return;
        }

        try
        {
            if (notifier.IsOnline(accountId))
            {
                notifier.Send(accountId, queueStatus);
            }
        }
        catch (Exception e)
        {
            log.Error($"Failed to send the queue status to {accountId} after a block change", e);
        }
    }

    // The availabilities are new on every call, so marking them for this account changes no one else's
    private ServerQueueConfigurationUpdateNotification BuildQueueStatus(long accountId)
    {
        Dictionary<GameType, GameTypeAvailability> availabilities = GetGameTypeAvailabilities();
        if (GetBlockReasonLocked(accountId, DisableFlags.Games) is not null)
        {
            foreach (GameTypeAvailability availability in availabilities.Values)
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

    // How many will-fill slots a team of the game type may have
    public static int MaxWillFillPerTeam(GameType gameType) => gameType switch
    {
        GameType.Coop or GameType.PvP => 4,
        GameType.Custom => 5,
        _ => 0,
    };

    private Dictionary<GameType, GameTypeAvailability> GetGameTypeAvailabilities()
    {
        Dictionary<GameType, GameTypeAvailability> gameTypes = new Dictionary<GameType, GameTypeAvailability>();

        foreach (GameType gameType in new[]
                 {
                     GameType.Tutorial,
                     GameType.Practice,
                     GameType.Coop,
                     GameType.PvP,
                     GameType.Ranked,
                     GameType.Custom,
                     GameType.Solo
                 })
        {
            gameTypes.Add(gameType, GetGameTypeAvailability(gameType));
        }

        return gameTypes;
    }

    private GameTypeAvailability GetGameTypeAvailability(GameType gameType)
    {
        return gameType switch
        {
            GameType.Tutorial => GetTutorialGameTypeAvailability(),
            GameType.Practice => GetPracticeGameTypeAvailability(),
            GameType.Coop => GetQueuedGameTypeAvailability(gameType, LobbyConfiguration.GetGameTypeCoopAvailable()),
            GameType.PvP => GetQueuedGameTypeAvailability(gameType, LobbyConfiguration.GetGameTypePvPAvailable()),
            GameType.Ranked => GetRankedGameTypeAvailability(),
            GameType.Custom => GetQueuedGameTypeAvailability(gameType, LobbyConfiguration.GetGameTypeCustomAvailable()),
            GameType.Solo => GetSoloGameTypeAvailability(),
            _ => null!
        };
    }

    private static GameTypeAvailability GetPracticeGameTypeAvailability()
    {
        GameTypeAvailability type = new GameTypeAvailability();
        type.MaxWillFillPerTeam = MaxWillFillPerTeam(GameType.Practice);
        type.IsActive = LobbyConfiguration.GetGameTypePracticeAvailable();
        type.QueueableGroupSizes = new Dictionary<int, RequirementCollection> { { 1, null! } };
        type.TeamAPlayers = 1;
        type.SubTypes = PracticeGame.SubTypes;
        return type;
    }

    private static GameTypeAvailability GetTutorialGameTypeAvailability()
    {
        return new GameTypeAvailability
        {
            IsActive = true,
            MaxWillFillPerTeam = MaxWillFillPerTeam(GameType.Tutorial),
            SubTypes = TutorialGame.SubTypes
        };
    }

    // Coop, PvP and custom games: the sub type catalog's sub types
    private GameTypeAvailability GetQueuedGameTypeAvailability(GameType gameType, bool isActive)
    {
        return new GameTypeAvailability
        {
            IsActive = isActive,
            MaxWillFillPerTeam = MaxWillFillPerTeam(gameType),
            SubTypes = subTypes.Get(gameType).SubTypes.ToList()
        };
    }

    private static GameTypeAvailability GetRankedGameTypeAvailability()
    {
        GameTypeAvailability type = new GameTypeAvailability();
        type.IsActive = LobbyConfiguration.GetGameTypeRankedAvailable();
        type.MaxWillFillPerTeam = MaxWillFillPerTeam(GameType.Ranked);
        type.SubTypes = new List<GameSubType>();
        return type;
    }

    // Never playable, but the client needs it. When every game type is inactive (a Games block), its play menu
    // selects the first clickable button, and the hidden Solo button counts as clickable for a player who is not
    // in a group. The client then looks Solo up in the queue status: without it, it throws. One sub type with no
    // maps gives it sub types to look at and none it can queue for.
    private static GameTypeAvailability GetSoloGameTypeAvailability()
    {
        return new GameTypeAvailability
        {
            IsActive = false,
            MaxWillFillPerTeam = MaxWillFillPerTeam(GameType.Solo),
            SubTypes = [new GameSubType { GameMapConfigs = [] }]
        };
    }
}
