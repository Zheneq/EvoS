using CentralServer.LobbyServer.Gamemode;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="GameTypeAvailabilityManager"/>, each on an instance of its own with a
/// <see cref="RecordingClientNotifier"/> on which A and B are online. The game types are the repository's
/// (Config/GameSubTypes).
/// </summary>
public class GameTypeAvailabilityManagerTest : EvosTest
{
    private const long A = 1;
    private const long B = 2;
    private const long Offline = 3;

    private readonly RecordingClientNotifier _notifier = new() { OnlineAccounts = { A, B } };
    private readonly GameTypeAvailabilityManager _manager;

    public GameTypeAvailabilityManagerTest(ITestOutputHelper output) : base(output)
    {
        _manager = new GameTypeAvailabilityManager(_notifier);
    }

    private List<ServerQueueConfigurationUpdateNotification> QueueStatusesSentTo(long accountId)
    {
        return _notifier.Sent
            .Where(sent => sent.AccountId == accountId)
            .Select(sent => sent.Message)
            .OfType<ServerQueueConfigurationUpdateNotification>()
            .ToList();
    }

    private static Dictionary<GameType, bool> Active(ServerQueueConfigurationUpdateNotification status)
    {
        return status.GameTypeAvailabilies.ToDictionary(kv => kv.Key, kv => kv.Value.IsActive);
    }

    // The lobby's availabilities with the game types the flags cover turned off
    private Dictionary<GameType, bool> ActiveWithout(params GameType[] blocked)
    {
        return Active(_manager.GetQueueStatus(Offline))
            .ToDictionary(kv => kv.Key, kv => kv.Value && !blocked.Contains(kv.Key));
    }

    // ---- Blocks and reasons ----

    [Fact]
    public void NoBlock_NoReason()
    {
        Assert.Null(_manager.GetBlockReason(A, DisableFlags.Queue | DisableFlags.CustomGames | DisableFlags.GroupManagement));
        Assert.Empty(_manager.GetBlocks(A));
    }

    [Fact]
    public void Block_ReasonForItsFlagsOnly()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.Queue | DisableFlags.GroupManagement);

        Assert.Equal("a tournament match", _manager.GetBlockReason(A, DisableFlags.Queue));
        Assert.Equal("a tournament match", _manager.GetBlockReason(A, DisableFlags.GroupManagement));
        Assert.Equal("a tournament match", _manager.GetBlockReason(A, DisableFlags.CustomGames | DisableFlags.Queue));
        Assert.Null(_manager.GetBlockReason(A, DisableFlags.CustomGames));
        Assert.Null(_manager.GetBlockReason(B, DisableFlags.Queue));
        Assert.Equal(
            [new GameTypeAvailabilityManager.BlockInfo("event", "a tournament match", DisableFlags.Queue | DisableFlags.GroupManagement)],
            _manager.GetBlocks(A));
    }

    [Fact]
    public void Block_SameSourceAgain_Replaced()
    {
        _manager.Block(A, "event", "first", DisableFlags.Queue);

        _manager.Block(A, "event", "second", DisableFlags.CustomGames);

        Assert.Null(_manager.GetBlockReason(A, DisableFlags.Queue));
        Assert.Equal("second", _manager.GetBlockReason(A, DisableFlags.CustomGames));
        Assert.Single(_manager.GetBlocks(A));
    }

    [Fact]
    public void Unblock_OneOfTwoSources_KeepsTheOther()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.Queue);
        _manager.Block(A, "admin", "an admin's block", DisableFlags.Queue | DisableFlags.CustomGames);

        _manager.Unblock(A, "event");

        Assert.Equal("an admin's block", _manager.GetBlockReason(A, DisableFlags.Queue));
        Assert.Equal(["admin"], _manager.GetBlocks(A).Select(block => block.Source));
    }

    [Fact]
    public void Unblock_LastSource_NothingLeft()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.Queue);

        _manager.Unblock(A, "event");

        Assert.Empty(_manager.GetBlocks(A));
        Assert.Null(_manager.GetBlockReason(A, DisableFlags.Queue));
    }

    [Fact]
    public void Unblock_NoSuchBlock_LogsErrorAndSendsNothing()
    {
        _manager.Block(A, "admin", "an admin's block", DisableFlags.Queue);
        _notifier.ClearRecorded();
        using LogCapture logs = new();

        _manager.Unblock(A, "event");
        _manager.Unblock(B, "event");

        Assert.Equal("an admin's block", _manager.GetBlockReason(A, DisableFlags.Queue));
        Assert.Empty(_notifier.Sent);
        Assert.Single(logs.ErrorsAbout(A));
        Assert.Single(logs.ErrorsAbout(B));
    }

    // ---- Queue status ----

    [Fact]
    public void GetQueueStatus_BlockedGameTypesInactive()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.Queue);

        Dictionary<GameType, bool> active = Active(_manager.GetQueueStatus(A));

        Assert.Equal(ActiveWithout(GameType.Practice, GameType.Coop, GameType.PvP, GameType.Ranked), active);
        Assert.True(ActiveWithout()[GameType.PvP]); // active in the test config, so the block shows
        Assert.False(active[GameType.PvP]);
    }

    [Fact]
    public void GetQueueStatus_CustomGamesBlocked_OnlyCustomInactive()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.CustomGames);

        Dictionary<GameType, bool> active = Active(_manager.GetQueueStatus(A));

        Assert.Equal(ActiveWithout(GameType.Custom), active);
        Assert.True(ActiveWithout()[GameType.Custom]);
        Assert.False(active[GameType.Custom]);
    }

    // The tutorial is never blocked
    [Fact]
    public void GetQueueStatus_EverythingBlocked_TutorialStillActive()
    {
        _manager.Block(A, "event", "a tournament match",
            DisableFlags.Queue | DisableFlags.CustomGames | DisableFlags.GroupManagement);

        Assert.True(Active(_manager.GetQueueStatus(A))[GameType.Tutorial]);
    }

    [Fact]
    public void GetQueueStatus_GroupManagementBlocked_AllAsUsual()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.GroupManagement);

        Assert.Equal(ActiveWithout(), Active(_manager.GetQueueStatus(A)));
    }

    // Each status is built anew, so one player's block does not show in another's
    [Fact]
    public void GetQueueStatus_OtherAccountUnaffected()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.Queue | DisableFlags.CustomGames);
        _manager.GetQueueStatus(A);

        Assert.Equal(ActiveWithout(), Active(_manager.GetQueueStatus(B)));
    }

    [Fact]
    public void GetQueueStatus_HasTheLobbyDefaults()
    {
        ServerQueueConfigurationUpdateNotification status = _manager.GetQueueStatus(A);

        Assert.True(status.AllowBadges);
        Assert.Equal(0, status.NewPlayerPvPQueueDuration);
        Assert.Empty(status.FreeRotationAdditions);
        Assert.Empty(status.TierInstanceNames);
    }

    // ---- Notifications ----

    [Theory]
    [InlineData(DisableFlags.Queue)]
    [InlineData(DisableFlags.CustomGames)]
    [InlineData(DisableFlags.Queue | DisableFlags.GroupManagement)]
    public void Block_ChangingAvailableGameTypes_SendsQueueStatus(DisableFlags flags)
    {
        _manager.Block(A, "event", "a tournament match", flags);

        ServerQueueConfigurationUpdateNotification sent = Assert.Single(QueueStatusesSentTo(A));
        Assert.Equal(Active(_manager.GetQueueStatus(A)), Active(sent));
        Assert.Contains(false, Active(sent).Values);
        Assert.Empty(QueueStatusesSentTo(B));
    }

    [Fact]
    public void Block_GroupManagementOnly_SendsNothing()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.GroupManagement);
        _manager.Unblock(A, "event");

        Assert.Empty(_notifier.Sent);
    }

    // The replaced block covered the queue, so the player gets the game types back
    [Fact]
    public void Block_ReplacingQueueBlockWithGroupManagement_SendsQueueStatusWithGameTypesBack()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.Queue);
        _notifier.ClearRecorded();

        _manager.Block(A, "event", "a tournament match", DisableFlags.GroupManagement);

        ServerQueueConfigurationUpdateNotification sent = Assert.Single(QueueStatusesSentTo(A));
        Assert.Equal(ActiveWithout(), Active(sent));
    }

    [Fact]
    public void Unblock_SendsQueueStatusWithGameTypesBack()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.Queue);
        _notifier.ClearRecorded();

        _manager.Unblock(A, "event");

        ServerQueueConfigurationUpdateNotification sent = Assert.Single(QueueStatusesSentTo(A));
        Assert.Equal(ActiveWithout(), Active(sent));
    }

    [Fact]
    public void Block_OfflineAccount_SendsNothing()
    {
        _manager.Block(Offline, "event", "a tournament match", DisableFlags.Queue);
        _manager.Unblock(Offline, "event");

        Assert.Empty(_notifier.Sent);
    }

    // ---- Concurrency ----

    // A source's block removed while another source's is added must not take the new one with it (tournaments
    // review, L7)
    [Fact]
    public void ParallelBlockAndUnblock_LoseNoBlock()
    {
        long[] accounts = Enumerable.Range(100, 2000).Select(id => (long)id).ToArray();

        Parallel.ForEach(accounts, accountId => Parallel.Invoke(
            () =>
            {
                _manager.Block(accountId, "event", "a tournament match", DisableFlags.GroupManagement);
                _manager.Unblock(accountId, "event");
            },
            () => _manager.Block(accountId, "admin", "an admin's block", DisableFlags.GroupManagement)));

        Assert.All(accounts, accountId =>
            Assert.Equal(["admin"], _manager.GetBlocks(accountId).Select(block => block.Source)));
    }
}
