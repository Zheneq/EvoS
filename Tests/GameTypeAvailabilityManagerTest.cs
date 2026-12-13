using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;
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
    // Unique to the test, so that a log line naming one is this test's (LogCapture sees every test class)
    private readonly long A = TestIds.Next();
    private readonly long B = TestIds.Next();
    private readonly long Offline = TestIds.Next();

    private readonly RecordingClientNotifier _notifier;
    private readonly GameTypeAvailabilityManager _manager;

    public GameTypeAvailabilityManagerTest(ITestOutputHelper output) : base(output)
    {
        _notifier = new RecordingClientNotifier { OnlineAccounts = { A, B } };
        _manager = new GameTypeAvailabilityManager(_notifier, TestSubTypeFiles.Catalog());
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

    // The lobby's availabilities, as a player with no block sees them
    private Dictionary<GameType, bool> LobbyActive()
    {
        return Active(_manager.GetQueueStatus(Offline));
    }

    // Every game type the lobby has, each inactive
    private void AssertAllInactive(ServerQueueConfigurationUpdateNotification status)
    {
        Dictionary<GameType, bool> active = Active(status);
        Assert.Equal(LobbyActive().Keys, active.Keys);
        Assert.All(active.Values, Assert.False);
    }

    // ---- Blocks and reasons ----

    [Fact]
    public void NoBlock_NoReason()
    {
        Assert.Null(_manager.GetBlockReason(A, DisableFlags.Games | DisableFlags.GroupManagement));
        Assert.Empty(_manager.GetBlocks(A));
    }

    [Fact]
    public void Block_ReasonForItsFlagsOnly()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.Games);

        Assert.Equal("a tournament match", _manager.GetBlockReason(A, DisableFlags.Games));
        Assert.Equal("a tournament match", _manager.GetBlockReason(A, DisableFlags.Games | DisableFlags.GroupManagement));
        Assert.Null(_manager.GetBlockReason(A, DisableFlags.GroupManagement));
        Assert.Null(_manager.GetBlockReason(B, DisableFlags.Games));
        Assert.Equal(
            [new GameTypeAvailabilityManager.BlockInfo("event", "a tournament match", DisableFlags.Games)],
            _manager.GetBlocks(A));
    }

    [Fact]
    public void Block_SameSourceAgain_Replaced()
    {
        _manager.Block(A, "event", "first", DisableFlags.Games);

        _manager.Block(A, "event", "second", DisableFlags.GroupManagement);

        Assert.Null(_manager.GetBlockReason(A, DisableFlags.Games));
        Assert.Equal("second", _manager.GetBlockReason(A, DisableFlags.GroupManagement));
        Assert.Single(_manager.GetBlocks(A));
    }

    [Fact]
    public void TryAddBlock_NoBlockFromTheSource_Set()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.GroupManagement);

        Assert.True(_manager.TryAddBlock(A, "admin", "an admin's block", DisableFlags.Games));

        Assert.Equal("an admin's block", _manager.GetBlockReason(A, DisableFlags.Games));
        Assert.Equal(["admin", "event"], _manager.GetBlocks(A).Select(block => block.Source).Order());
    }

    [Fact]
    public void TryAddBlock_SourceTaken_KeepsTheBlock()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.GroupManagement);

        Assert.False(_manager.TryAddBlock(A, "event", "an admin's block", DisableFlags.Games));

        Assert.Equal(
            [new GameTypeAvailabilityManager.BlockInfo("event", "a tournament match", DisableFlags.GroupManagement)],
            _manager.GetBlocks(A));
    }

    [Fact]
    public void TryReplaceBlock_SourceHasBlock_Replaced()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.Games);

        Assert.True(_manager.TryReplaceBlock(A, "event", "an admin's change", DisableFlags.GroupManagement));

        Assert.Equal(
            [new GameTypeAvailabilityManager.BlockInfo("event", "an admin's change", DisableFlags.GroupManagement)],
            _manager.GetBlocks(A));
    }

    // Including when the account has a block from another source
    [Fact]
    public void TryReplaceBlock_NoBlockFromTheSource_SetsNothing()
    {
        _manager.Block(A, "admin", "an admin's block", DisableFlags.GroupManagement);

        Assert.False(_manager.TryReplaceBlock(A, "event", "an admin's change", DisableFlags.Games));
        Assert.False(_manager.TryReplaceBlock(B, "event", "an admin's change", DisableFlags.Games));

        Assert.Equal(["admin"], _manager.GetBlocks(A).Select(block => block.Source));
        Assert.Empty(_manager.GetBlocks(B));
    }

    [Fact]
    public void Unblock_OneOfTwoSources_KeepsTheOther()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.Games);
        _manager.Block(A, "admin", "an admin's block", DisableFlags.Games | DisableFlags.GroupManagement);

        Assert.True(_manager.Unblock(A, "event"));

        Assert.Equal("an admin's block", _manager.GetBlockReason(A, DisableFlags.Games));
        Assert.Equal(["admin"], _manager.GetBlocks(A).Select(block => block.Source));
    }

    [Fact]
    public void Unblock_LastSource_NothingLeft()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.Games);

        Assert.True(_manager.Unblock(A, "event"));

        Assert.Empty(_manager.GetBlocks(A));
        Assert.Null(_manager.GetBlockReason(A, DisableFlags.Games));
    }

    // Not an error: an admin may have lifted the block before the one who set it does
    [Fact]
    public void Unblock_NoSuchBlock_ReturnsFalseLogsNoErrorAndSendsNothing()
    {
        _manager.Block(A, "admin", "an admin's block", DisableFlags.Games);
        _notifier.ClearRecorded();
        using LogCapture logs = new();

        Assert.False(_manager.Unblock(A, "event"));
        Assert.False(_manager.Unblock(B, "event"));

        Assert.Equal("an admin's block", _manager.GetBlockReason(A, DisableFlags.Games));
        Assert.Empty(_notifier.Sent);
        Assert.Empty(logs.ErrorsAbout(A));
        Assert.Empty(logs.ErrorsAbout(B));
    }

    // ---- Queue status ----

    // Tutorial, Practice and Custom included
    [Fact]
    public void GetQueueStatus_GamesBlocked_EveryGameTypeInactive()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.Games);

        AssertAllInactive(_manager.GetQueueStatus(A));
        // Active for a player with no block, so the block shows
        Assert.True(LobbyActive()[GameType.Tutorial]);
        Assert.True(LobbyActive()[GameType.PvP]);
        Assert.True(LobbyActive()[GameType.Custom]);
    }

    [Fact]
    public void GetQueueStatus_GroupManagementBlocked_AllAsUsual()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.GroupManagement);

        Assert.Equal(LobbyActive(), Active(_manager.GetQueueStatus(A)));
    }

    // Each status is built anew, so one player's block does not show in another's
    [Fact]
    public void GetQueueStatus_OtherAccountUnaffected()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.Games);
        _manager.GetQueueStatus(A);

        Assert.Contains(true, Active(_manager.GetQueueStatus(B)).Values);
        Assert.Equal(LobbyActive(), Active(_manager.GetQueueStatus(B)));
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

    // Under a Games block the client's play menu can select Solo, and then it throws if Solo is not there
    // (GameTypeAvailabilityManager.GetSoloGameTypeAvailability). It has a sub type, as the client expects, and no map to play.
    [Theory]
    [InlineData(DisableFlags.None)]
    [InlineData(DisableFlags.Games)]
    public void GetQueueStatus_HasSoloThatCannotBePlayed(DisableFlags flags)
    {
        if (flags != DisableFlags.None)
        {
            _manager.Block(A, "event", "a tournament match", flags);
        }

        GameTypeAvailability solo = _manager.GetQueueStatus(A).GameTypeAvailabilies[GameType.Solo];

        Assert.False(solo.IsActive);
        Assert.Equal(0, solo.MaxWillFillPerTeam);
        Assert.Empty(Assert.Single(solo.SubTypes).GameMapConfigs);
    }

    // ---- Notifications ----

    [Theory]
    [InlineData(DisableFlags.Games)]
    [InlineData(DisableFlags.Games | DisableFlags.GroupManagement)]
    public void Block_Games_SendsQueueStatus(DisableFlags flags)
    {
        _manager.Block(A, "event", "a tournament match", flags);

        AssertAllInactive(Assert.Single(QueueStatusesSentTo(A)));
        Assert.Empty(QueueStatusesSentTo(B));
    }

    [Fact]
    public void Block_GroupManagementOnly_SendsNothing()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.GroupManagement);
        _manager.Unblock(A, "event");

        Assert.Empty(_notifier.Sent);
    }

    // The replaced block covered games, so the player gets the game types back
    [Fact]
    public void Block_ReplacingGamesBlockWithGroupManagement_SendsQueueStatusWithGameTypesBack()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.Games);
        _notifier.ClearRecorded();

        _manager.Block(A, "event", "a tournament match", DisableFlags.GroupManagement);

        ServerQueueConfigurationUpdateNotification sent = Assert.Single(QueueStatusesSentTo(A));
        Assert.Equal(LobbyActive(), Active(sent));
    }

    [Fact]
    public void Unblock_SendsQueueStatusWithGameTypesBack()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.Games);
        _notifier.ClearRecorded();

        _manager.Unblock(A, "event");

        ServerQueueConfigurationUpdateNotification sent = Assert.Single(QueueStatusesSentTo(A));
        Assert.Equal(LobbyActive(), Active(sent));
    }

    [Fact]
    public void Block_OfflineAccount_SendsNothing()
    {
        _manager.Block(Offline, "event", "a tournament match", DisableFlags.Games);
        _manager.Unblock(Offline, "event");

        Assert.Empty(_notifier.Sent);
    }

    // ---- GamesBlocked (MatchmakingManager takes the player's group out of the queue) ----

    // Raised once the block is set, so that a handler finds it
    [Theory]
    [InlineData(DisableFlags.Games)]
    [InlineData(DisableFlags.Games | DisableFlags.GroupManagement)]
    public void Block_Games_RaisesGamesBlocked(DisableFlags flags)
    {
        List<(long AccountId, string? Reason)> raised = [];
        _manager.GamesBlocked += accountId => raised.Add((accountId, _manager.GetBlockReason(accountId, DisableFlags.Games)));

        _manager.Block(A, "event", "a tournament match", flags);

        Assert.Equal([(A, "a tournament match")], raised);
    }

    // A handler that fails does not keep the others from taking the player out of the queue
    [Fact]
    public void Block_GamesBlockedHandlerThrows_LogsAndRunsTheOthers()
    {
        // Unique, so that the log line is this test's (LogCapture sees every test class)
        long accountId = TestIds.Next();
        _manager.GamesBlocked += _ => throw new InvalidOperationException("handler failed");
        List<long> raised = [];
        _manager.GamesBlocked += raised.Add;
        using LogCapture log = new();

        _manager.Block(accountId, "event", "a tournament match", DisableFlags.Games);

        Assert.Equal([accountId], raised);
        Assert.Equal("a tournament match", _manager.GetBlockReason(accountId, DisableFlags.Games));
        Assert.Single(log.ErrorsAbout(accountId));
    }

    // Every account is online, and every message fails to be sent
    private sealed class FailingNotifier : IClientNotifier
    {
        public bool IsOnline(long accountId) => true;
        public void Send(long accountId, WebSocketMessage message) => throw new InvalidOperationException("send failed");
        public void SendSystemMessage(long accountId, LocalizationPayload message) { }
        public void SendSystemMessage(long accountId, string text) { }
        public void MarkFriendListForUpdate(long accountId) { }
        public void RefreshFriendList(long accountId) { }
        public void BroadcastRefreshGroup(long accountId, bool resetReadyState) { }
        public void RefreshGroup(long accountId) { }
    }

    // A queue status that cannot be sent does not keep the player's group from being taken out of the queue
    [Fact]
    public void Block_QueueStatusFailsToSend_LogsAndStillRaisesGamesBlocked()
    {
        // Unique, so that the log line is this test's (LogCapture sees every test class)
        long accountId = TestIds.Next();
        GameTypeAvailabilityManager manager = new(new FailingNotifier(), TestSubTypeFiles.Catalog());
        List<long> raised = [];
        manager.GamesBlocked += raised.Add;
        using LogCapture log = new();

        manager.Block(accountId, "event", "a tournament match", DisableFlags.Games);

        Assert.Equal([accountId], raised);
        Assert.Equal("a tournament match", manager.GetBlockReason(accountId, DisableFlags.Games));
        Assert.Single(log.ErrorsAbout(accountId));
    }

    [Fact]
    public void Unblock_QueueStatusFailsToSend_LogsAndUnblocks()
    {
        long accountId = TestIds.Next();
        GameTypeAvailabilityManager manager = new(new FailingNotifier(), TestSubTypeFiles.Catalog());
        manager.Block(accountId, "event", "a tournament match", DisableFlags.Games);
        using LogCapture log = new();

        manager.Unblock(accountId, "event");

        Assert.Null(manager.GetBlockReason(accountId, DisableFlags.Games));
        Assert.Single(log.ErrorsAbout(accountId));
    }

    [Fact]
    public void TryReplaceBlock_WithGames_SendsQueueStatusAndRaisesGamesBlocked()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.GroupManagement);
        _notifier.ClearRecorded();
        List<long> raised = [];
        _manager.GamesBlocked += raised.Add;

        _manager.TryReplaceBlock(A, "event", "a tournament match", DisableFlags.Games);

        AssertAllInactive(Assert.Single(QueueStatusesSentTo(A)));
        Assert.Equal([A], raised);
    }

    // A refused add or replace changes nothing, so the player is told nothing and their group is not taken out of the
    // queue
    [Fact]
    public void TryAddAndTryReplaceBlock_Refused_SendNothingAndDoNotRaiseGamesBlocked()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.GroupManagement);
        _notifier.ClearRecorded();
        List<long> raised = [];
        _manager.GamesBlocked += raised.Add;

        _manager.TryAddBlock(A, "event", "an admin's block", DisableFlags.Games);
        _manager.TryReplaceBlock(A, "admin", "an admin's block", DisableFlags.Games);

        Assert.Empty(_notifier.Sent);
        Assert.Empty(raised);
    }

    [Fact]
    public void GroupManagementBlockAndUnblock_DoNotRaiseGamesBlocked()
    {
        _manager.Block(A, "event", "a tournament match", DisableFlags.Games);
        List<long> raised = [];
        _manager.GamesBlocked += raised.Add;

        _manager.Block(A, "other", "a tournament match", DisableFlags.GroupManagement);
        _manager.Unblock(A, "event");
        _manager.Unblock(A, "other");

        Assert.Empty(raised);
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
