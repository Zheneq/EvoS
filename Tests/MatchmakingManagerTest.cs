using Newtonsoft.Json.Linq;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="MatchmakingManager"/>, each on a manager of its own: a real <see cref="GroupManager"/> over a
/// <see cref="FakeSessionRegistry"/> on which every player is online unless a test says otherwise, a mocked queue
/// penalty manager, a <see cref="GameTypeAvailabilityManager"/>, a <see cref="FakeServerPool"/>, a
/// <see cref="RecordingClientNotifier"/> and a fake clock, so that they share no state with other tests. The queues load the repository's sub types (Config/GameSubTypes).
/// When the group and penalty events are raised is tested in <see cref="GroupManagerTest"/> and
/// <see cref="QueuePenaltyClockTest"/>.
/// </summary>
public class MatchmakingManagerTest : EvosTest
{
    private const long A = 1;
    private const long B = 2;

    // PvP
    private const string Deathmatch = "Deathmatch@SubTypes";
    private const string RankedCustom = "RankedCustom@SubTypes";
    private const string AllFourCharacters = "AllFourCharacters@SubTypes"; // not allowed for groups

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingClientNotifier _notifier = new();
    private readonly Mock<IQueuePenaltyManager> _penalties = new();
    private readonly GameTypeAvailabilityManager _availability;
    private readonly IGroupRegistry _groups;
    private readonly IMatchmakingManager _matchmaking;
    private readonly FakeServerPool _servers = new();
    private readonly AccountDao _accounts = DB.CreateInMemory().AccountDao;
    // The repository's sub types, which a test can change
    private readonly FakeConfigFiles _files = TestSubTypeFiles.Repository();
    private readonly SubTypeCatalog _subTypes;

    public MatchmakingManagerTest(ITestOutputHelper output) : base(output)
    {
        AccountDao accounts = _accounts;
        _subTypes = new SubTypeCatalog(_files);
        _groups = new GroupManager(_sessions, _notifier, accounts, _time);
        _availability = new GameTypeAvailabilityManager(_notifier, _subTypes);
        _matchmaking = new MatchmakingManager(_sessions, _groups, _penalties.Object, _availability, _subTypes,
            new QueuePriorityManager(_time), Mock.Of<IGameRegistry>(), _servers, _notifier, accounts,
            Mock.Of<MatchHistoryDao>(), _time);
    }

    // A group of online players led by the first one, the others joining in order. Forgets the notifications this
    // sends.
    private GroupInfo MakeGroup(params long[] members)
    {
        foreach (long member in members)
        {
            _sessions.StartSession(member);
        }
        long groupId = _groups.GetGroupID(members[0]);
        foreach (long member in members.Skip(1))
        {
            _groups.JoinGroup(groupId, member);
        }
        _notifier.ClearRecorded();
        return _groups.GetGroup(groupId);
    }

    private ushort PvPMask(params string[] subTypes)
    {
        List<GameSubType> pvpSubTypes = _matchmaking.GetQueue(GameType.PvP).MatchmakingQueueInfo.GameConfig.SubTypes;
        return (ushort)subTypes.Aggregate(0, (mask, subType) =>
        {
            int index = pvpSubTypes.FindIndex(st => st.LocalizedName == subType);
            Assert.True(index >= 0, $"{subType} is not in the PvP queue");
            return mask | (1 << index);
        });
    }

    private List<T> SentTo<T>(long accountId)
    {
        return _notifier.Sent
            .Where(sent => sent.AccountId == accountId)
            .Select(sent => sent.Message)
            .OfType<T>()
            .ToList();
    }

    // ---- Update ----

    // The matchmaking tick goes on to the next queue when one fails: the first queue updated throws (its server
    // availability check fails), the other still tells its players their queue status
    [Fact]
    public void Update_OneQueueFails_TheOtherIsStillUpdated()
    {
        // The queues read the players' accounts when they update
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(A, "coop", 1500, 0, "elo"));
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(B, "pvp", 1500, 0, "elo"));
        GroupInfo coop = MakeGroup(A);
        GroupInfo pvp = MakeGroup(B);
        Assert.True(_groups.SetGameType(A, GameType.Coop));
        Assert.True(_groups.SetGameType(B, GameType.PvP));
        Assert.True(_matchmaking.AddGroupToQueue(coop));
        Assert.True(_matchmaking.AddGroupToQueue(pvp));
        _notifier.ClearRecorded();
        _servers.FailNextCheck = true;

        using LogCapture logs = new();
        _matchmaking.Update();

        Assert.Single(new[] { A, B }, member => SentTo<MatchmakingQueueStatusNotification>(member).Count > 0);
        Assert.Contains(logs.Errors(), e => e.ExceptionObject?.Message == "The server pool failed (test)");
    }

    // ---- AddGroupToQueue ----

    [Fact]
    public void AddGroupToQueue_MemberBlocked_NotQueuedAndLeaderToldWhy()
    {
        GroupInfo group = MakeGroup(A, B);
        LocalizationPayload blocked = LocalizationPayload.Create("QueueDodgerPenaltyAppliedToGroupmate", "Matchmaking");
        _penalties.Setup(penalties => penalties.CheckQueuePenalties(B, GameType.PvP, A)).Returns(blocked);

        Assert.False(_matchmaking.AddGroupToQueue(group));

        Assert.False(_matchmaking.IsQueued(group));
        Assert.Equal(new[] { (A, blocked) }, _notifier.SystemMessages);
        Assert.Equal(new[] { (A, true) }, _notifier.GroupRefreshes);
        Assert.Empty(_notifier.Sent);
    }

    // A queue block stored after the checks, its unqueue run before the add and finding nothing (not raised here): the
    // group is added, then found blocked and taken out, its members told as on the unqueue, not that it was queued, and
    // the leader told why, as by the checks before the add. A block from games is found the same way
    // (IsBlockedFromMatch_GamesBlockOrQueueBlockForTheGameType).
    [Fact]
    public void AddGroupToQueue_MemberBlockedWhileAdded_LeavesQueueAndLeaderToldWhy()
    {
        GroupInfo group = MakeGroup(A, B);
        LocalizationPayload blocked = LocalizationPayload.Create("QueueDodgerPenaltyAppliedToGroupmate", "Matchmaking");
        // None at the checks before the add, then the one stored meanwhile
        _penalties.SetupSequence(penalties => penalties.CheckQueuePenalties(B, GameType.PvP, A))
            .Returns((LocalizationPayload)null!)
            .Returns(blocked);
        _penalties.Setup(penalties => penalties.IsBlockedFromQueue(B, GameType.PvP)).Returns(true);

        Assert.False(_matchmaking.AddGroupToQueue(group));

        Assert.False(_matchmaking.IsQueued(group));
        foreach (long member in new[] { A, B })
        {
            MatchmakingQueueAssignmentNotification assignment =
                Assert.Single(SentTo<MatchmakingQueueAssignmentNotification>(member));
            Assert.Null(assignment.MatchmakingQueueInfo);
            Assert.Empty(SentTo<MatchmakingQueueToPlayersNotification>(member));
        }
        Assert.Equal(new[] { (A, blocked) }, _notifier.SystemMessages);
        Assert.Contains((A, true), _notifier.GroupRefreshes);
    }

    // The block found after the add is lifted again before the leader can be told why: the group is out of the queue,
    // so its ready state is reset all the same
    [Fact]
    public void AddGroupToQueue_MemberBlockedWhileAddedThenUnblocked_ReadyStateReset()
    {
        GroupInfo group = MakeGroup(A, B);
        _penalties.Setup(penalties => penalties.IsBlockedFromQueue(B, GameType.PvP)).Returns(true);

        Assert.False(_matchmaking.AddGroupToQueue(group));

        Assert.False(_matchmaking.IsQueued(group));
        Assert.Empty(_notifier.SystemMessages);
        Assert.Contains((A, true), _notifier.GroupRefreshes);
    }

    // The leader's block or a member's. Group ready-up goes through this check: a member's ready state can predate
    // their block, and the last member readying up would queue the group otherwise.
    [Theory]
    [InlineData(A, "You")]
    [InlineData(B, "bob#2")]
    public void AddGroupToQueue_MemberBlockedFromGames_NotQueuedAndLeaderToldWhy(long blocked, string named)
    {
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(B, "bob", 1500, 0, "elo"));
        GroupInfo group = MakeGroup(A, B);
        _availability.Block(blocked, "event", "a tournament match", DisableFlags.Games);
        _notifier.ClearRecorded();

        Assert.False(_matchmaking.AddGroupToQueue(group));

        Assert.False(_matchmaking.IsQueued(group));
        Assert.Equal(new[] { (A, $"{named} cannot join queue due to a tournament match.") }, _notifier.SystemMessageTexts);
        Assert.Equal(new[] { (A, true) }, _notifier.GroupRefreshes);
        Assert.Empty(_notifier.Sent);
    }

    // The sub types are the leader's selection, filtered for the group
    [Fact]
    public void AddGroupToQueue_TellsMembersTheyAreQueuedForGroupsSubTypes()
    {
        GroupInfo group = MakeGroup(A, B);
        _groups.SetRequestedSubTypeMask(A, GameType.PvP, PvPMask(Deathmatch, RankedCustom, AllFourCharacters));

        Assert.True(_matchmaking.AddGroupToQueue(group));

        Assert.True(_matchmaking.IsQueued(group));
        foreach (long member in new[] { A, B })
        {
            MatchmakingQueueAssignmentNotification assignment =
                Assert.Single(SentTo<MatchmakingQueueAssignmentNotification>(member));
            Assert.Equal(GameType.PvP, assignment.MatchmakingQueueInfo.GameType);

            MatchmakingQueueToPlayersNotification queued =
                Assert.Single(SentTo<MatchmakingQueueToPlayersNotification>(member));
            Assert.Equal(member, queued.AccountId);
            Assert.Equal(MatchmakingQueueToPlayersNotification.MatchmakingQueueMessage.QueueConfirmed, queued.MessageToSend);
            Assert.Equal(GameType.PvP, queued.GameType);
            Assert.Equal(PvPMask(Deathmatch, RankedCustom), queued.SubTypeMask);
        }
        Assert.Equal(new[] { A, B }, _notifier.FriendListUpdates.Order());
    }

    // Two ready-ups at once, or a join request while queued. In the lobby, the ready reset takes the group out of the
    // queue (MatchmakingModule.UpdateGroupReadyState), which tells its players it left: the add tells them nothing
    // itself, or they would be told twice. The recording notifier resets nothing, so the group stays queued here.
    [Fact]
    public void AddGroupToQueue_AlreadyQueued_ReadyStateResetAndNobodyToldItLeft()
    {
        GroupInfo group = MakeGroup(A, B);
        Assert.True(_matchmaking.AddGroupToQueue(group));
        _notifier.ClearRecorded();

        Assert.False(_matchmaking.AddGroupToQueue(group));

        Assert.Empty(SentTo<MatchmakingQueueAssignmentNotification>(A));
        Assert.Empty(SentTo<MatchmakingQueueAssignmentNotification>(B));
        Assert.Equal(new[] { (A, true) }, _notifier.GroupRefreshes);
    }

    // ---- RemoveGroupFromQueue ----

    [Fact]
    public void RemoveGroupFromQueue_TellsMembersTheyLeft()
    {
        GroupInfo group = MakeGroup(A, B);
        Assert.True(_matchmaking.AddGroupToQueue(group));
        _notifier.ClearRecorded();

        Assert.True(_matchmaking.RemoveGroupFromQueue(group));

        Assert.False(_matchmaking.IsQueued(group));
        foreach (long member in new[] { A, B })
        {
            MatchmakingQueueAssignmentNotification assignment =
                Assert.Single(SentTo<MatchmakingQueueAssignmentNotification>(member));
            Assert.Null(assignment.MatchmakingQueueInfo);
        }
        Assert.Equal(new[] { (A, false) }, _notifier.GroupRefreshes);
        Assert.Equal(new[] { A, B }, _notifier.FriendListUpdates.Order());
    }

    [Fact]
    public void RemoveGroupFromQueue_NotQueued_TellsNobody()
    {
        GroupInfo group = MakeGroup(A, B);

        Assert.False(_matchmaking.RemoveGroupFromQueue(group));

        Assert.Empty(_notifier.Sent);
        Assert.Empty(_notifier.GroupRefreshes);
        Assert.Empty(_notifier.FriendListUpdates);
    }

    // ---- Leaving the queue when the group changes ----

    [Fact]
    public void QueuedGroup_PlayerJoins_LeavesQueue()
    {
        GroupInfo group = MakeGroup(A);
        MakeGroup(B);
        Assert.True(_matchmaking.AddGroupToQueue(group));

        _groups.JoinGroup(group.GroupId, B);

        Assert.False(_matchmaking.IsQueued(group));
    }

    [Fact]
    public void QueuedGroup_MemberLeaves_LeavesQueue()
    {
        GroupInfo group = MakeGroup(A, B);
        Assert.True(_matchmaking.AddGroupToQueue(group));

        _groups.CreateGroup(B);

        Assert.False(_matchmaking.IsQueued(group));
    }

    // Who is told that a group whose members changed left the queue: the players it was queued with. The change is
    // made before the group leaves the queue, so the player who left is no longer a member by then, and their client
    // would keep its queue state (which locks its game mode selection) if they were not told.
    [Fact]
    public void QueuedGroup_MemberLeaves_LeaverAndMembersToldItLeft()
    {
        GroupInfo group = MakeGroup(A, B);
        Assert.True(_matchmaking.AddGroupToQueue(group));
        _notifier.ClearRecorded();

        _groups.CreateGroup(B);

        foreach (long member in new[] { A, B })
        {
            MatchmakingQueueAssignmentNotification assignment =
                Assert.Single(SentTo<MatchmakingQueueAssignmentNotification>(member));
            Assert.Null(assignment.MatchmakingQueueInfo);
        }
    }

    [Fact]
    public void QueuedGroup_MemberKicked_KickedPlayerToldItLeft()
    {
        GroupInfo group = MakeGroup(A, B);
        Assert.True(_matchmaking.AddGroupToQueue(group));
        _notifier.ClearRecorded();

        Assert.True(_groups.KickMember(group.GroupId, B));

        Assert.False(_matchmaking.IsQueued(group));
        MatchmakingQueueAssignmentNotification assignment =
            Assert.Single(SentTo<MatchmakingQueueAssignmentNotification>(B));
        Assert.Null(assignment.MatchmakingQueueInfo);
    }

    // The player who joined was never told the group was queued, and the stock client fails on being told it left
    [Fact]
    public void QueuedGroup_PlayerJoins_OnlyQueuedMembersToldItLeft()
    {
        GroupInfo group = MakeGroup(A);
        MakeGroup(B);
        Assert.True(_matchmaking.AddGroupToQueue(group));
        _notifier.ClearRecorded();

        _groups.JoinGroup(group.GroupId, B);

        MatchmakingQueueAssignmentNotification assignment =
            Assert.Single(SentTo<MatchmakingQueueAssignmentNotification>(A));
        Assert.Null(assignment.MatchmakingQueueInfo);
        Assert.Empty(SentTo<MatchmakingQueueAssignmentNotification>(B));
    }

    // A player queued alone who joins a group leaves the queue with their solo group, which is gone by the time it
    // leaves. They are told once, whether the group they join was queued or not.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QueuedSoloPlayer_JoinsGroup_ToldTheirQueueLeftOnce(bool joinedGroupQueued)
    {
        GroupInfo group = MakeGroup(A);
        GroupInfo solo = MakeGroup(B);
        Assert.True(_matchmaking.AddGroupToQueue(solo));
        if (joinedGroupQueued)
        {
            Assert.True(_matchmaking.AddGroupToQueue(group));
        }
        _notifier.ClearRecorded();

        _groups.JoinGroup(group.GroupId, B);

        Assert.Null(_groups.GetGroup(solo.GroupId));
        Assert.False(_matchmaking.IsQueued(solo));
        Assert.False(_matchmaking.IsQueued(group));
        MatchmakingQueueAssignmentNotification assignment =
            Assert.Single(SentTo<MatchmakingQueueAssignmentNotification>(B));
        Assert.Null(assignment.MatchmakingQueueInfo);
    }

    [Fact]
    public void QueuedGroup_LeaderPromotesMember_LeavesQueueAndResetsReadyState()
    {
        GroupInfo group = MakeGroup(A, B);
        Assert.True(_matchmaking.AddGroupToQueue(group));
        _notifier.ClearRecorded();

        Assert.True(_groups.PromoteMember(group, B));

        Assert.False(_matchmaking.IsQueued(group));
        Assert.Contains((B, true), _notifier.GroupRefreshes);
    }

    [Fact]
    public void QueuedGroup_MemberBlocked_LeavesQueue()
    {
        GroupInfo group = MakeGroup(A, B);
        Assert.True(_matchmaking.AddGroupToQueue(group));

        _penalties.Raise(penalties => penalties.QueueBlockApplied += null, B);

        Assert.False(_matchmaking.IsQueued(group));
    }

    [Fact]
    public void QueuedGroup_MemberBlockedFromGames_LeavesQueueAndMembersTold()
    {
        GroupInfo group = MakeGroup(A, B);
        Assert.True(_matchmaking.AddGroupToQueue(group));
        _notifier.ClearRecorded();

        _availability.Block(B, "event", "a tournament match", DisableFlags.Games);

        Assert.False(_matchmaking.IsQueued(group));
        foreach (long member in new[] { A, B })
        {
            MatchmakingQueueAssignmentNotification assignment =
                Assert.Single(SentTo<MatchmakingQueueAssignmentNotification>(member));
            Assert.Null(assignment.MatchmakingQueueInfo);
        }
    }

    [Fact]
    public void QueuedGroup_MemberBlockedFromGroupManagement_StaysQueued()
    {
        GroupInfo group = MakeGroup(A, B);
        Assert.True(_matchmaking.AddGroupToQueue(group));

        _availability.Block(B, "event", "a tournament match", DisableFlags.GroupManagement);

        Assert.True(_matchmaking.IsQueued(group));
    }

    // What a queue asks as it takes a match's groups (MatchmakingQueue.TryTakeGroups): a block from games, or a queue
    // block for that game type
    [Fact]
    public void IsBlockedFromMatch_GamesBlockOrQueueBlockForTheGameType()
    {
        const long groupManagementBlocked = 3;
        IQueueHost host = (IQueueHost)_matchmaking;
        _availability.Block(A, "event", "a tournament match", DisableFlags.Games);
        _availability.Block(groupManagementBlocked, "event", "a tournament match", DisableFlags.GroupManagement);
        _penalties.Setup(penalties => penalties.IsBlockedFromQueue(B, GameType.PvP)).Returns(true);

        Assert.True(host.IsBlockedFromMatch(A, GameType.Coop));
        Assert.True(host.IsBlockedFromMatch(B, GameType.PvP));
        Assert.False(host.IsBlockedFromMatch(B, GameType.Coop));
        Assert.False(host.IsBlockedFromMatch(groupManagementBlocked, GameType.PvP));
    }

    // Its sub type mask would be filtered for the new game type's queue while it waits in the old one's
    [Fact]
    public void QueuedGroup_GameTypeChanges_LeavesQueue()
    {
        GroupInfo group = MakeGroup(A, B);
        Assert.True(_matchmaking.AddGroupToQueue(group));

        Assert.True(_groups.SetGameType(A, GameType.Coop));

        Assert.False(_matchmaking.IsQueued(group));
    }

    // Ranked is a queueable game type, but the manager has no queue for it. The group's ready state is reset, as when
    // a member has a queue penalty, so that its members do not wait ready for a queue it is not in.
    [Fact]
    public void AddGroupToQueue_GameTypeWithoutQueue_NotQueuedAndReadyStateReset()
    {
        GroupInfo group = MakeGroup(A);
        Assert.True(_groups.SetGameType(A, GameType.Ranked));
        _notifier.ClearRecorded();

        Assert.False(_matchmaking.AddGroupToQueue(group));

        Assert.False(_matchmaking.IsQueued(group));
        Assert.Equal(new[] { (A, true) }, _notifier.GroupRefreshes);
    }

    // ---- Sub type selection ----

    // A group of two selecting a sub type that is not allowed for groups
    [Fact]
    public void UpdateSelectedSubTypes_MaskChanges_ResetsReadyState()
    {
        GroupInfo group = MakeGroup(A, B);
        Assert.NotEqual(PvPMask(RankedCustom), group.SubTypeMask);
        _groups.SetRequestedSubTypeMask(A, GameType.PvP, PvPMask(RankedCustom, AllFourCharacters));

        _matchmaking.UpdateSelectedSubTypes(group);

        Assert.Equal(PvPMask(RankedCustom), group.SubTypeMask);
        Assert.Equal(new[] { (A, true) }, _notifier.GroupRefreshes);
    }

    [Fact]
    public void UpdateSelectedSubTypes_MaskChangesWithoutReset_NoRefresh()
    {
        GroupInfo group = MakeGroup(A, B);
        Assert.NotEqual(PvPMask(RankedCustom), group.SubTypeMask);
        _groups.SetRequestedSubTypeMask(A, GameType.PvP, PvPMask(RankedCustom, AllFourCharacters));

        _matchmaking.UpdateSelectedSubTypes(group, resetReadyStateIfUpdated: false);

        Assert.Equal(PvPMask(RankedCustom), group.SubTypeMask);
        Assert.Empty(_notifier.GroupRefreshes);
    }

    [Fact]
    public void UpdateSelectedSubTypes_MaskUnchanged_NoRefresh()
    {
        GroupInfo group = MakeGroup(A, B);
        _groups.SetRequestedSubTypeMask(A, GameType.PvP, PvPMask(RankedCustom, AllFourCharacters));
        _matchmaking.UpdateSelectedSubTypes(group);
        _notifier.ClearRecorded();

        _matchmaking.UpdateSelectedSubTypes(group);

        Assert.Equal(PvPMask(RankedCustom), group.SubTypeMask);
        Assert.Empty(_notifier.GroupRefreshes);
    }

    // A group whose leader has no session: the mask is left as it is
    [Fact]
    public void UpdateSelectedSubTypes_LeaderOffline_NothingChanges()
    {
        _groups.CreateGroup(A);
        GroupInfo group = _groups.GetPlayerGroup(A);
        ushort mask = group.SubTypeMask;
        Assert.NotEqual(PvPMask(RankedCustom), mask);
        _groups.SetRequestedSubTypeMask(A, GameType.PvP, PvPMask(RankedCustom));
        _notifier.ClearRecorded();

        _matchmaking.UpdateSelectedSubTypes(group);

        Assert.Equal(mask, group.SubTypeMask);
        Assert.Empty(_notifier.GroupRefreshes);
    }

    // The game registry has no game server to give (the mock's default)
    [Fact]
    public void StartGame_NoGameServer_Null()
    {
        List<GameSubType> subTypes = _matchmaking.GetQueue(GameType.PvP).MatchmakingQueueInfo.GameConfig.SubTypes;

        Assert.Null(_matchmaking.StartGame([], [], GameType.PvP, subTypes, null!, 0, MatchParameters.Default));
    }

    // ---- A change of the sub types ----

    // A solo player queued for PvP, with the first sub type (Deathmatch), as a player who selected none is
    private GroupInfo QueueForDeathmatch(long accountId)
    {
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(accountId, $"changed{accountId}", 1500, 0, "elo"));
        GroupInfo group = MakeGroup(accountId);
        Assert.True(_groups.SetGameType(accountId, GameType.PvP));
        Assert.True(_matchmaking.AddGroupToQueue(group));
        Assert.Equal(PvPMask(Deathmatch), group.SubTypeMask);
        _notifier.ClearRecorded();
        return group;
    }

    // Changes PvP's sub types file, which the catalog reloads at once
    private void ChangeDeathMatchFile(Action<JArray> change)
    {
        JArray subTypes = JArray.Parse(_files.ReadText(TestSubTypeFiles.DeathMatch)!);
        change(subTypes);
        _files.Write(TestSubTypeFiles.DeathMatch, subTypes.ToString());
    }

    // Deathmatch's bit is RankedCustom's now: the group leaves the queue, and is told why
    [Fact]
    public void SubTypesMoved_GroupQueuedForAMovedOneLeavesTheQueue()
    {
        GroupInfo group = QueueForDeathmatch(A);

        ChangeDeathMatchFile(subTypes =>
        {
            JToken deathmatch = subTypes[0];
            deathmatch.Remove();
            subTypes.Insert(1, deathmatch);
        });

        Assert.False(_matchmaking.IsQueued(group));
        Assert.Contains(_notifier.SystemMessageTexts,
            message => message.AccountId == A && message.Text.Contains("PvP game modes have changed"));
    }

    // A sub type added after the others moves only the asymmetric ones: Deathmatch's bit still means Deathmatch
    [Fact]
    public void SubTypesChanged_GroupOfUnchangedBitsStaysQueued()
    {
        GroupInfo group = QueueForDeathmatch(A);

        ChangeDeathMatchFile(subTypes =>
        {
            JObject added = (JObject)subTypes[0].DeepClone();
            added["LocalizedName"] = "AddedDeathmatch@SubTypes";
            subTypes.Add(added);
        });

        Assert.True(_matchmaking.IsQueued(group));
        Assert.Empty(_notifier.SystemMessageTexts);
    }
}
