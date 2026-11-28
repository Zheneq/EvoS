using System.Reflection;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="MatchmakingQueue"/>, each on a queue of its own: a real <see cref="GroupManager"/> over a
/// <see cref="FakeSessionRegistry"/>, a <see cref="FakeServerPool"/>, a recording host in place of the
/// <see cref="MatchmakingManager"/>, an in-memory account store of its own (<see cref="DB.CreateInMemory"/>) and a
/// fake clock, so that they share no state with other tests. The sub types are the repository's (Config/GameSubTypes), which the build copies next to the tests.
/// The recording host does not filter sub types, so each group queues with the mask the test gives it.
/// </summary>
public class MatchmakingQueueTest : EvosTest
{
    private const long A = 1;
    private const long B = 2;
    private const long C = 3;
    private const long D = 4;

    // Coop
    private const string CoopWithHumans = "CoopWithHumans@SubTypes";
    private const string SingleGroupVsBots = "SingleGroupVsBots@SubTypes"; // AntiSocial: the group plays alone
    private const string AllFourCharacters = "AllFourCharacters@SubTypes"; // AntiSocial, not allowed for groups

    // PvP
    private const string Deathmatch = "Deathmatch@SubTypes"; // the first one
    private const string Asymmetric2Deathmatch = "Asymmetric2Deathmatch@SubTypes"; // VIP only
    private const string Asymmetric3Deathmatch = "Asymmetric3Deathmatch@SubTypes";
    private const string RankedCustom = "RankedCustom@SubTypes"; // Draft
    private const string Asymmetric2Draft = "Asymmetric2Draft@SubTypes";
    private const string TestAsymmetric = "TestAsymmetric@SubTypes"; // in no config: registered by a test

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly ReadHookAccountDao _accountDao = new(DB.CreateInMemory().AccountDao);
    private readonly FakeServerPool _servers = new() { Available = true };
    private readonly RecordingQueueHost _host = new();
    private readonly IGroupRegistry _groups;
    private readonly IQueuePriorityManager _priority;

    public MatchmakingQueueTest(ITestOutputHelper output) : base(output)
    {
        _groups = new GroupManager(new FakeSessionRegistry(), new RecordingClientNotifier(), _accountDao, _time);
        _priority = new QueuePriorityManager(_time);
    }

    private sealed class RecordingQueueHost : IQueueHost
    {
        // GroupsLeftQueueBefore: the groups the host had been told left the queue when the game was started
        public record StartedGame(
            List<MatchPlayerData> TeamA,
            List<MatchPlayerData> TeamB,
            GameType GameType,
            int SubTypeIndex,
            Dictionary<long, DateTime> QueueEntryTimes,
            List<long> GroupsLeftQueueBefore);

        public readonly List<StartedGame> StartedGames = [];
        public readonly List<(long GroupId, bool ResetReadyState)> SubTypeUpdates = [];
        public readonly List<long> GroupsLeftQueue = [];
        // Blocked from games or from the queue
        public readonly HashSet<long> BlockedFromMatch = [];

        public bool Enabled { get; set; } = true;

        public bool IsBlockedFromMatch(long accountId, GameType gameType) => BlockedFromMatch.Contains(accountId);

        public Task StartGameAsync(List<MatchPlayerData> teamA, List<MatchPlayerData> teamB, GameType gameType,
            List<GameSubType> gameSubTypes, int subTypeIndex, Dictionary<long, DateTime> queueEntryTimes)
        {
            StartedGames.Add(new StartedGame(teamA, teamB, gameType, subTypeIndex, queueEntryTimes, [..GroupsLeftQueue]));
            return Task.CompletedTask;
        }

        public void UpdateSelectedSubTypes(GroupInfo groupInfo, bool resetReadyStateIfUpdated = true)
        {
            SubTypeUpdates.Add((groupInfo.GroupId, resetReadyStateIfUpdated));
        }

        public void OnGroupLeftQueue(long groupId)
        {
            GroupsLeftQueue.Add(groupId);
        }
    }

    // The in-memory store, with a hook that runs once, on the next account read. The matchmakers read accounts
    // outside the group registry's lock, after the queue has read the queued groups and before it checks that a
    // match's groups are unchanged.
    private sealed class ReadHookAccountDao(AccountDao store) : AccountDao
    {
        public Action? OnNextRead { get; set; }

        public PersistedAccountData GetAccount(long accountId)
        {
            Action? onRead = OnNextRead;
            OnNextRead = null;
            onRead?.Invoke();
            return store.GetAccount(accountId);
        }

        public void CreateAccount(PersistedAccountData data) => store.CreateAccount(data);

        public void UpdateAccount(PersistedAccountData data) => store.UpdateAccount(data);
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private MatchmakingQueue CoopQueue() => MakeQueue(GameType.Coop, false);

    private MatchmakingQueue PvPQueue() => MakeQueue(GameType.PvP, true);

    private MatchmakingQueue MakeQueue(GameType gameType, bool isRanked)
    {
        return new MatchmakingQueue(gameType, isRanked, _host, _groups, _servers, _priority,
            new RecordingClientNotifier(), _accountDao, Mock.Of<MatchHistoryDao>(), _time);
    }

    private static int SubTypeIndex(MatchmakingQueue queue, string subType)
    {
        int index = queue.MatchmakingQueueInfo.GameConfig.SubTypes.FindIndex(st => st.LocalizedName == subType);
        Assert.True(index >= 0, $"{subType} is not in the {queue.GameType} queue");
        return index;
    }

    private static ushort Mask(MatchmakingQueue queue, params string[] subTypes)
    {
        return (ushort)subTypes.Aggregate(0, (mask, subType) => mask | (1 << SubTypeIndex(queue, subType)));
    }

    // A group led by the first player, the others joining in order, with accounts the matchmakers can read
    private GroupInfo MakeGroup(ushort subTypeMask, params long[] members)
    {
        foreach (long member in members)
        {
            _accountDao.CreateAccount(TestAccountHelper.MakeAccount(member, $"queue{member}", 1500, 0, "elo"));
        }
        _groups.CreateGroup(members[0]);
        long groupId = _groups.GetGroupID(members[0]);
        foreach (long member in members.Skip(1))
        {
            _groups.JoinGroup(groupId, member);
        }
        GroupInfo group = _groups.GetGroup(groupId);
        group.SubTypeMask = subTypeMask;
        return group;
    }

    private static void Enqueue(MatchmakingQueue queue, GroupInfo group)
    {
        queue.AddGroup(group.GroupId, out bool added);
        Assert.True(added);
    }

    private static DateTime QueueTime(MatchmakingQueue queue, GroupInfo group)
    {
        Assert.True(queue.GetQueueTime(group.GroupId, out DateTime queueTime));
        return queueTime;
    }

    // ---- AddGroup ----

    [Fact]
    public void AddGroup_StampsCurrentTime()
    {
        MatchmakingQueue queue = CoopQueue();
        GroupInfo group = MakeGroup(Mask(queue, CoopWithHumans), A);

        queue.AddGroup(group.GroupId, out bool added);

        Assert.True(added);
        Assert.Equal(Now, QueueTime(queue, group));
    }

    [Fact]
    public void AddGroup_FiltersSubTypesWithoutResettingReadyState()
    {
        MatchmakingQueue queue = CoopQueue();
        GroupInfo group = MakeGroup(Mask(queue, CoopWithHumans), A);

        Enqueue(queue, group);

        Assert.Equal(new[] { (group.GroupId, false) }, _host.SubTypeUpdates);
    }

    [Fact]
    public void AddGroup_AlreadyQueued_KeepsQueueTimeAndResetsReadyState()
    {
        MatchmakingQueue queue = CoopQueue();
        GroupInfo group = MakeGroup(Mask(queue, CoopWithHumans), A);
        Enqueue(queue, group);
        DateTime queued = Now;
        _time.Advance(TimeSpan.FromSeconds(10));
        _host.SubTypeUpdates.Clear();

        queue.AddGroup(group.GroupId, out bool added);

        Assert.False(added);
        Assert.Equal(queued, QueueTime(queue, group));
        Assert.Equal(new[] { (group.GroupId, false), (group.GroupId, true) }, _host.SubTypeUpdates);
    }

    [Fact]
    public void AddGroup_AllMembersCredited_KeepsCreditedTimeAndConsumesCredits()
    {
        MatchmakingQueue queue = CoopQueue();
        GroupInfo group = MakeGroup(Mask(queue, CoopWithHumans), A, B);
        DateTime credited = Now.AddMinutes(-1);
        _priority.GrantCredit(A, credited);
        _priority.GrantCredit(B, credited);

        Enqueue(queue, group);

        Assert.Equal(credited, QueueTime(queue, group));
        Assert.False(_priority.TryGetGroupQueueTime([A], out _));
        Assert.False(_priority.TryGetGroupQueueTime([B], out _));
    }

    [Fact]
    public void AddGroup_SomeMembersCredited_StampsCurrentTimeAndKeepsCredits()
    {
        MatchmakingQueue queue = CoopQueue();
        GroupInfo group = MakeGroup(Mask(queue, CoopWithHumans), A, B);
        DateTime credited = Now.AddMinutes(-1);
        _priority.GrantCredit(A, credited);

        Enqueue(queue, group);

        Assert.Equal(Now, QueueTime(queue, group));
        Assert.True(_priority.TryGetGroupQueueTime([A], out DateTime kept));
        Assert.Equal(credited, kept);
    }

    // ---- RemoveGroup, IsQueued, counts ----

    // The host is told only when the group was queued
    [Fact]
    public void RemoveGroup_LeavesQueueAndTellsHost()
    {
        MatchmakingQueue queue = CoopQueue();
        GroupInfo group = MakeGroup(Mask(queue, CoopWithHumans), A);
        Enqueue(queue, group);
        Assert.True(queue.IsQueued(group.GroupId));

        Assert.True(queue.RemoveGroup(group.GroupId));

        Assert.False(queue.IsQueued(group.GroupId));
        Assert.False(queue.RemoveGroup(group.GroupId));
        Assert.Equal(0, queue.GetPlayerCount());
        Assert.Equal(new[] { group.GroupId }, _host.GroupsLeftQueue);
    }

    [Fact]
    public void PlayerCounts_PerSubType()
    {
        MatchmakingQueue queue = CoopQueue();
        Enqueue(queue, MakeGroup(Mask(queue, CoopWithHumans), A, B));
        Enqueue(queue, MakeGroup(Mask(queue, CoopWithHumans, SingleGroupVsBots), C));

        Assert.Equal(3, queue.GetPlayerCount());
        Assert.Equal(3, queue.MatchmakingQueueInfo.QueuedPlayers);
        Assert.Equal(3, queue.GetRawPlayerCount(SubTypeIndex(queue, CoopWithHumans)));
        Assert.Equal(1, queue.GetRawPlayerCount(SubTypeIndex(queue, SingleGroupVsBots)));
        Assert.Equal(0, queue.GetRawPlayerCount(SubTypeIndex(queue, AllFourCharacters)));
    }

    // ---- Update ----

    // Against bots, the group that queued first plays; the one that queued after it waits.
    // The host is told the matched group left the queue before it is asked to start the game.
    [Fact]
    public void Update_StartsOneGameWithMatchedPlayersAndRemovesThem()
    {
        MatchmakingQueue queue = CoopQueue();
        GroupInfo first = MakeGroup(Mask(queue, SingleGroupVsBots), A, B);
        Enqueue(queue, first);
        DateTime firstQueued = Now;
        _time.Advance(TimeSpan.FromSeconds(10));
        GroupInfo second = MakeGroup(Mask(queue, SingleGroupVsBots), C);
        Enqueue(queue, second);

        queue.Update();

        RecordingQueueHost.StartedGame game = Assert.Single(_host.StartedGames);
        Assert.Equal(GameType.Coop, game.GameType);
        Assert.Equal(SubTypeIndex(queue, SingleGroupVsBots), game.SubTypeIndex);
        Assert.Equal(new[] { A, B }, game.TeamA.Select(player => player.AccountId).Order());
        Assert.Empty(game.TeamB);
        Assert.Equal(new[] { A, B }, game.QueueEntryTimes.Keys.Order());
        Assert.All(game.QueueEntryTimes.Values, queueTime => Assert.Equal(firstQueued, queueTime));
        Assert.False(queue.IsQueued(first.GroupId));
        Assert.True(queue.IsQueued(second.GroupId));
        Assert.Equal(new[] { first.GroupId }, game.GroupsLeftQueueBefore);
        Assert.Equal(new[] { first.GroupId }, _host.GroupsLeftQueue);
    }

    // The queue shuffles each team before handing it to the host, which keeps the order it is given
    // (MatchmakingManager.StartGameAsync). One order 30 times in a row would be a 1 in 2^29 chance.
    [Fact]
    public void Update_HandsTeamsShuffled()
    {
        MatchmakingQueue queue = CoopQueue();
        GroupInfo group = MakeGroup(Mask(queue, SingleGroupVsBots), A, B);
        HashSet<string> orders = [];

        for (int i = 0; i < 30 && orders.Count < 2; i++)
        {
            Enqueue(queue, group);
            queue.Update();

            RecordingQueueHost.StartedGame game = _host.StartedGames[^1];
            Assert.Equal(new[] { A, B }, game.TeamA.Select(player => player.AccountId).Order());
            Assert.Empty(game.TeamB);
            orders.Add(string.Join(",", game.TeamA.Select(player => player.AccountId)));
        }

        Assert.Equal(2, orders.Count);
    }

    // No game server executable is configured for tests, so the queue does not try to launch one either
    [Fact]
    public void Update_NoServerAvailable_StartsNothing()
    {
        _servers.Available = false;
        MatchmakingQueue queue = CoopQueue();
        GroupInfo group = MakeGroup(Mask(queue, SingleGroupVsBots), A);
        Enqueue(queue, group);

        queue.Update();

        Assert.Empty(_host.StartedGames);
        Assert.True(queue.IsQueued(group.GroupId));
        Assert.Empty(_host.GroupsLeftQueue);
        Assert.Equal(QueueStatus.AllServersBusy, queue.MatchmakingQueueInfo.QueueStatus);
    }

    [Fact]
    public void Update_HostDisabled_StartsNothing()
    {
        _host.Enabled = false;
        MatchmakingQueue queue = CoopQueue();
        GroupInfo group = MakeGroup(Mask(queue, SingleGroupVsBots), A);
        Enqueue(queue, group);

        queue.Update();

        Assert.Empty(_host.StartedGames);
        Assert.True(queue.IsQueued(group.GroupId));
        Assert.Empty(_host.GroupsLeftQueue);
    }

    // The group registry raises OnMembersChanged, which unqueues a changed group, after it releases its lock, so a
    // group disbanded while the matchmakers work is still queued when the queue checks the match. The check drops the
    // match: it only counts queued groups whose sub type mask includes the match's sub type, and a group that no
    // longer exists has an empty mask, so the missing group is never compared with the matched one.
    [Fact]
    public void Update_GroupDisbandedWhileMatching_StartsNothing()
    {
        MatchmakingQueue queue = CoopQueue();
        GroupInfo group = MakeGroup(Mask(queue, SingleGroupVsBots), A);
        Enqueue(queue, group);
        GroupInfo other = MakeGroup(Mask(queue, SingleGroupVsBots), B);
        _accountDao.OnNextRead = () => _groups.JoinGroup(other.GroupId, A);

        queue.Update();

        Assert.Null(_groups.GetGroup(group.GroupId));
        Assert.True(queue.IsQueued(group.GroupId));
        Assert.Empty(_host.StartedGames);
        Assert.Empty(_host.GroupsLeftQueue);
    }

    // The second group of the match leaves the queue after the check that its groups are unchanged, as a leave request
    // handled on another thread can, here on the match start's server check (set while the matchmakers read accounts,
    // after the queue status's check). The match is dropped, and the first group stays queued, not told it left.
    [Fact]
    public void Update_GroupLeavesQueueBeforeMatchStarts_StartsNothingAndKeepsTheOthersQueued()
    {
        MatchmakingQueue queue = CoopQueue();
        GroupInfo first = MakeGroup(Mask(queue, CoopWithHumans), A, B);
        Enqueue(queue, first);
        GroupInfo second = MakeGroup(Mask(queue, CoopWithHumans), C, D);
        Enqueue(queue, second);
        _accountDao.OnNextRead = () => _servers.OnNextCheck = () => queue.RemoveGroup(second.GroupId);

        queue.Update();

        Assert.Empty(_host.StartedGames);
        Assert.True(queue.IsQueued(first.GroupId));
        Assert.False(queue.IsQueued(second.GroupId));
        Assert.Equal([second.GroupId], _host.GroupsLeftQueue);
    }

    // In the server, GamesBlocked or QueueBlockApplied takes the player's group out of the queue right after the
    // block is stored; a match taken from the queue between the two still finds the block
    [Fact]
    public void Update_PlayerBlockedFromMatch_StartsNothingAndKeepsGroupQueued()
    {
        MatchmakingQueue queue = CoopQueue();
        GroupInfo group = MakeGroup(Mask(queue, SingleGroupVsBots), A, B);
        Enqueue(queue, group);
        _host.BlockedFromMatch.Add(B);

        queue.Update();

        Assert.Empty(_host.StartedGames);
        Assert.True(queue.IsQueued(group.GroupId));
        Assert.Empty(_host.GroupsLeftQueue);
    }

    // A sub type added to the files while the server runs has no matchmaker (they are built when the queue is): it is
    // skipped with one error, however many ticks, and the other sub types still match
    [Fact]
    public void Update_SubTypeWithoutMatchmaker_SkippedAndOthersStillMatch()
    {
        MatchmakingQueue queue = CoopQueue();
        string orphan = queue.MatchmakingQueueInfo.GameConfig.SubTypes
            .Select(subType => subType.LocalizedName)
            .First(name => name != SingleGroupVsBots);
        var matchmakers = (Dictionary<string, Matchmaker>)typeof(MatchmakingQueue)
            .GetField("Matchmakers", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(queue)!;
        Assert.True(matchmakers.Remove(orphan));
        Enqueue(queue, MakeGroup(Mask(queue, SingleGroupVsBots), A));

        using LogCapture logs = new();
        queue.Update();
        queue.Update();

        Assert.Single(_host.StartedGames);
        Assert.Single(logs.Errors(), e => e.RenderedMessage.Contains(orphan));
    }

    // ---- FilterSubTypeMask ----

    [Fact]
    public void FilterSubTypeMask_Group_RemovesSubTypesNotAllowedForGroups()
    {
        MatchmakingQueue queue = CoopQueue();
        GroupInfo group = MakeGroup(0, A, B);

        ushort mask = queue.FilterSubTypeMask(group, Mask(queue, CoopWithHumans, SingleGroupVsBots, AllFourCharacters));

        Assert.Equal(Mask(queue, CoopWithHumans, SingleGroupVsBots), mask);
    }

    [Fact]
    public void FilterSubTypeMask_Solo_KeepsSubTypesNotAllowedForGroups()
    {
        MatchmakingQueue queue = CoopQueue();
        GroupInfo group = MakeGroup(0, A);
        ushort selected = Mask(queue, CoopWithHumans, AllFourCharacters);

        Assert.Equal(selected, queue.FilterSubTypeMask(group, selected));
    }

    // In Coop, the fallback keeps whether the group chose to play alone (AntiSocial): SingleGroupVsBots, not
    // CoopWithHumans
    [Fact]
    public void FilterSubTypeMask_NothingLeftForGroup_FallsBackToSubTypeAllowedForGroups()
    {
        MatchmakingQueue queue = CoopQueue();
        GroupInfo group = MakeGroup(0, A, B);

        ushort mask = queue.FilterSubTypeMask(group, Mask(queue, AllFourCharacters));

        Assert.Equal(Mask(queue, SingleGroupVsBots), mask);
    }

    [Fact]
    public void FilterSubTypeMask_AsymmetricForNonVip_FallsBackToFirstSubType()
    {
        MatchmakingQueue queue = PvPQueue();
        GroupInfo group = MakeGroup(0, A);

        ushort mask = queue.FilterSubTypeMask(group, Mask(queue, Asymmetric2Deathmatch));

        Assert.Equal(Mask(queue, Deathmatch), mask);
    }

    [Fact]
    public void FilterSubTypeMask_AsymmetricForVip_Kept()
    {
        MatchmakingQueue queue = PvPQueue();
        GroupInfo group = MakeGroup(0, A);
        _accountDao.GetAccount(A).AccountComponent.SetIsVip(true);
        ushort selected = Mask(queue, Asymmetric2Deathmatch);

        Assert.Equal(selected, queue.FilterSubTypeMask(group, selected));
    }

    // ---- FindAsymmetricDescriptor ----

    [Fact]
    public void FindAsymmetricDescriptor_ByBaseAndCharacterCount()
    {
        MatchmakingQueue queue = PvPQueue();

        AsymmetricSubTypeDescriptor? descriptor = queue.FindAsymmetricDescriptor(Deathmatch, 2);

        Assert.NotNull(descriptor);
        Assert.Equal(Asymmetric2Deathmatch, descriptor.LocalizedName);
        Assert.Equal(SubTypeIndex(queue, Asymmetric2Deathmatch), descriptor.SubTypeIndex);
        Assert.Equal(SubTypeIndex(queue, Deathmatch), descriptor.BaseSubTypeIndex);
    }

    [Theory]
    [InlineData(Deathmatch, 1)] // the base sub type itself is not asymmetric
    [InlineData(Deathmatch, 5)]
    [InlineData(Asymmetric2Deathmatch, 2)]
    public void FindAsymmetricDescriptor_NoSuchSubType_Null(string baseSubType, int numControlledCharacters)
    {
        Assert.Null(PvPQueue().FindAsymmetricDescriptor(baseSubType, numControlledCharacters));
    }

    [Fact]
    public void FindAsymmetricDescriptor_OtherQueue_Null()
    {
        Assert.Null(CoopQueue().FindAsymmetricDescriptor(Deathmatch, 2));
    }

    // ---- RegisterAsymmetricSubType ----

    // Named like its base, GetConf would follow it to itself forever; named like another sub type, it would pass
    // that one off as asymmetric. Registered twice as on two ticks, logged once.
    [Theory]
    [InlineData(Deathmatch, Deathmatch)]
    [InlineData(Asymmetric2Deathmatch, RankedCustom)]
    public void RegisterAsymmetricSubType_NameTaken_IgnoredWithOneError(string name, string baseSubType)
    {
        MatchmakingQueue queue = PvPQueue();
        List<GameSubType> subTypes = queue.MatchmakingQueueInfo.GameConfig.SubTypes.ToList();
        Dictionary<string, AsymmetricSubTypeDescriptor> descriptors = new();
        int count = subTypes.Count;
        AsymmetricSubTypeConfig config = new()
        {
            LocalizedName = name,
            BaseSubTypeName = baseSubType,
            NumControlledCharacters = 2,
        };

        using LogCapture logs = new();
        queue.RegisterAsymmetricSubType(subTypes, descriptors, config);
        queue.RegisterAsymmetricSubType(subTypes, descriptors, config);

        Assert.Equal(count, subTypes.Count);
        Assert.Empty(descriptors);
        Assert.Single(logs.Errors(), e => e.RenderedMessage.Contains($"Cannot register asymmetric subtype {name}"));
    }

    // After an asymmetric sub type of Deathmatch for 2 characters: one based on it would start its games as an
    // asymmetric sub type, and another for Deathmatch and 2 characters could not be told apart from it. Registered
    // twice as on two ticks, logged once; the first one stays.
    [Theory]
    [InlineData(TestAsymmetric, 3)]
    [InlineData(Deathmatch, 2)]
    public void RegisterAsymmetricSubType_ClashesWithAsymmetricSubType_IgnoredWithOneError(
        string baseSubType,
        int numControlledCharacters)
    {
        const string name = "TestAsymmetricClash@SubTypes";
        MatchmakingQueue queue = PvPQueue();
        List<GameSubType> subTypes = queue.MatchmakingQueueInfo.GameConfig.SubTypes.ToList();
        Dictionary<string, AsymmetricSubTypeDescriptor> descriptors = new();
        queue.RegisterAsymmetricSubType(subTypes, descriptors, new AsymmetricSubTypeConfig
        {
            LocalizedName = TestAsymmetric,
            BaseSubTypeName = Deathmatch,
            NumControlledCharacters = 2,
        });
        int count = subTypes.Count;
        AsymmetricSubTypeConfig config = new()
        {
            LocalizedName = name,
            BaseSubTypeName = baseSubType,
            NumControlledCharacters = numControlledCharacters,
        };

        using LogCapture logs = new();
        queue.RegisterAsymmetricSubType(subTypes, descriptors, config);
        queue.RegisterAsymmetricSubType(subTypes, descriptors, config);

        Assert.Equal(count, subTypes.Count);
        Assert.Equal(TestAsymmetric, Assert.Single(descriptors).Key);
        Assert.Single(logs.Errors(), e => e.RenderedMessage.Contains($"Cannot register asymmetric subtype {name}"));
    }

    // One character would be recorded like a base filler's games, none would take no slot, and five fit in no team
    // of Deathmatch (4). PvP's AllFourCharacters has bots, which the game would add on top of the players. Registered
    // twice as on two ticks, logged once.
    [Theory]
    [InlineData(Deathmatch, 1)]
    [InlineData(Deathmatch, 0)]
    [InlineData(Deathmatch, -1)]
    [InlineData(Deathmatch, 5)]
    [InlineData(AllFourCharacters, 2)]
    public void RegisterAsymmetricSubType_Misconfigured_IgnoredWithOneError(
        string baseSubType,
        int numControlledCharacters)
    {
        MatchmakingQueue queue = PvPQueue();
        List<GameSubType> subTypes = queue.MatchmakingQueueInfo.GameConfig.SubTypes.ToList();
        Dictionary<string, AsymmetricSubTypeDescriptor> descriptors = new();
        int count = subTypes.Count;
        AsymmetricSubTypeConfig config = new()
        {
            LocalizedName = TestAsymmetric,
            BaseSubTypeName = baseSubType,
            NumControlledCharacters = numControlledCharacters,
        };

        using LogCapture logs = new();
        queue.RegisterAsymmetricSubType(subTypes, descriptors, config);
        queue.RegisterAsymmetricSubType(subTypes, descriptors, config);

        Assert.Equal(count, subTypes.Count);
        Assert.Empty(descriptors);
        Assert.Single(logs.Errors(),
            e => e.RenderedMessage.Contains($"Cannot register asymmetric subtype {TestAsymmetric}"));
    }

    // A player controlling a whole team fits
    [Fact]
    public void RegisterAsymmetricSubType_AsManyCharactersAsATeam_Registered()
    {
        MatchmakingQueue queue = PvPQueue();
        List<GameSubType> subTypes = queue.MatchmakingQueueInfo.GameConfig.SubTypes.ToList();
        Dictionary<string, AsymmetricSubTypeDescriptor> descriptors = new();

        queue.RegisterAsymmetricSubType(subTypes, descriptors, new AsymmetricSubTypeConfig
        {
            LocalizedName = TestAsymmetric,
            BaseSubTypeName = Deathmatch,
            NumControlledCharacters = 4,
        });

        Assert.Equal(TestAsymmetric, Assert.Single(descriptors).Key);
        Assert.Equal(TestAsymmetric, subTypes[^1].LocalizedName);
    }

    // An entry with no name, or a null one in the file, is ignored, not thrown on: that would stop the queue's update
    // on every tick, and its construction
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void RegisterAsymmetricSubType_NoName_IgnoredWithOneError(string? name)
    {
        MatchmakingQueue queue = PvPQueue();
        List<GameSubType> subTypes = queue.MatchmakingQueueInfo.GameConfig.SubTypes.ToList();
        Dictionary<string, AsymmetricSubTypeDescriptor> descriptors = new();
        int count = subTypes.Count;
        AsymmetricSubTypeConfig config = new()
        {
            LocalizedName = name,
            BaseSubTypeName = Deathmatch,
            NumControlledCharacters = 2,
        };

        using LogCapture logs = new();
        queue.RegisterAsymmetricSubType(subTypes, descriptors, config);
        queue.RegisterAsymmetricSubType(subTypes, descriptors, config);
        queue.RegisterAsymmetricSubType(subTypes, descriptors, null!);

        Assert.Equal(count, subTypes.Count);
        Assert.Empty(descriptors);
        Assert.Equal(2, logs.Errors().Count(e => e.RenderedMessage.Contains("Cannot register an asymmetric subtype")));
    }

    // ---- Asymmetric matchmaking ----

    // The config is reloaded on every tick; the first asymmetric sub type of a base keeps matching the base's pool.
    // Each one used to see its own copy from the previous tick and step down, so the pool went round to the next one
    // and, a tick in four, to none.
    [Theory]
    [InlineData(Deathmatch, Asymmetric2Deathmatch)]
    [InlineData(RankedCustom, Asymmetric2Draft)]
    public void Update_FirstAsymmetricSubTypeKeepsMatchmaking(string baseSubType, string expectedOwner)
    {
        MatchmakingQueue queue = PvPQueue();

        AssertOwner();
        for (int tick = 0; tick < 4; tick++)
        {
            queue.Update();
            AssertOwner();
        }

        void AssertOwner()
        {
            List<string> owners = Enumerable.Range(2, 3)
                .Select(numControlledCharacters => queue.FindAsymmetricDescriptor(baseSubType, numControlledCharacters))
                .Where(descriptor => descriptor is { SkipMatchmaking: false })
                .Select(descriptor => descriptor!.LocalizedName)
                .ToList();
            Assert.Equal(expectedOwner, Assert.Single(owners));
        }
    }

    // Asymmetric2Deathmatch matches the pool, in which the player is rated as the sub type they queued for, starting
    // from the base's Elo, not from the game type's (the Elo from before each sub type had its own)
    [Fact]
    public void Update_SeedsAsymmetricPlayersEloUnderTheirOwnSubTypeFromTheBase()
    {
        MatchmakingQueue queue = PvPQueue();
        GroupInfo group = MakeGroup(Mask(queue, Asymmetric3Deathmatch), A);
        PersistedAccountData account = _accountDao.GetAccount(A);
        account.ExperienceComponent.EloValues.UpdateElo("PvP", 1700, 3);
        account.ExperienceComponent.EloValues.UpdateElo($"PvP${Deathmatch}", 1800, 4);
        _accountDao.UpdateAccount(account);
        Enqueue(queue, group);

        queue.Update();

        Dictionary<string, EloDatum> eloValues = _accountDao.GetAccount(A).ExperienceComponent.EloValues.Values;
        Assert.Equal($"PvP${Asymmetric3Deathmatch}", Assert.Single(eloValues.Keys, key => key.Contains("Asymmetric")));
        Assert.Equal(1800, eloValues[$"PvP${Asymmetric3Deathmatch}"].Elo);
    }

    // ---- GetConf ----

    // Holds until the queue's next update, which reloads the config from the file
    private static void SetConf(MatchmakingQueue queue, MatchmakingConfigBundle conf)
    {
        typeof(MatchmakingQueue)
            .GetField("Conf", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(queue, conf);
    }

    [Fact]
    public void GetConf_AsymmetricSubType_InheritsBaseSubTypes()
    {
        MatchmakingQueue queue = PvPQueue();
        MatchmakingConfiguration deathmatchConf = new();
        SetConf(queue, new MatchmakingConfigBundle { subTypes = { [Deathmatch] = deathmatchConf } });

        Assert.Same(deathmatchConf, queue.GetConf(Asymmetric2Deathmatch));
    }

    [Fact]
    public void GetConf_AsymmetricSubTypeWithItsOwn_UsesItsOwn()
    {
        MatchmakingQueue queue = PvPQueue();
        MatchmakingConfiguration asymmetricConf = new();
        SetConf(queue, new MatchmakingConfigBundle
        {
            subTypes = { [Deathmatch] = new MatchmakingConfiguration(), [Asymmetric2Deathmatch] = asymmetricConf }
        });

        Assert.Same(asymmetricConf, queue.GetConf(Asymmetric2Deathmatch));
    }

    [Fact]
    public void GetConf_NeitherHasItsOwn_Default()
    {
        MatchmakingQueue queue = PvPQueue();
        MatchmakingConfigBundle bundle = new();
        SetConf(queue, bundle);

        Assert.Same(bundle.Default, queue.GetConf(Asymmetric2Deathmatch));
    }

    // ---- Metrics ----

    [Fact]
    public void CollectMetrics_SetsQueueSizePerSubTypeAndTotal()
    {
        MatchmakingQueue queue = CoopQueue();
        Enqueue(queue, MakeGroup(Mask(queue, CoopWithHumans), A, B));
        Enqueue(queue, MakeGroup(Mask(queue, CoopWithHumans, SingleGroupVsBots), C));

        queue.CollectMetrics();

        Assert.Equal(3, CoopQueueSize(CoopWithHumans));
        Assert.Equal(1, CoopQueueSize(SingleGroupVsBots));
        Assert.Equal(0, CoopQueueSize(AllFourCharacters));
        Assert.Equal(3, CoopQueueSize("Total"));
    }

    // The gauge is process-wide; only this class collects the queue metrics in tests
    private static double CoopQueueSize(string subType)
    {
        return MatchmakingQueue.QueueSize.WithLabels(nameof(GameType.Coop), subType).Value;
    }
}
