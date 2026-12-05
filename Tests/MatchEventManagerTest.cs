using CentralServer.LobbyServer.Event;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="MatchEventManager"/>, each on a manager of its own with a group manager, blocks and a PvP queue
/// of its own. The sub types are the repository's (Config/GameSubTypes). Players are online once the test starts
/// their session.
/// </summary>
public class MatchEventManagerTest : EvosTest
{
    private const string Deathmatch = "Deathmatch@SubTypes"; // 4v4, no bots
    private const string AllFourCharacters = "AllFourCharacters@SubTypes"; // one player a team, who controls 3 bots
    private const string Asymmetric2Deathmatch = "Asymmetric2Deathmatch@SubTypes";
    private const string Asymmetric4Deathmatch = "Asymmetric4Deathmatch@SubTypes";

    private const DisableFlags EventFlags = DisableFlags.Games | DisableFlags.GroupManagement;

    private static readonly CharacterType[] Characters =
    [
        CharacterType.Scoundrel, CharacterType.Archer, CharacterType.Gremlins, CharacterType.Manta,
        CharacterType.Spark, CharacterType.Tracker, CharacterType.Claymore, CharacterType.Sensei,
    ];

    // Two full Deathmatch teams, the first player of each its captain
    private readonly long[] A = [TestIds.Next(), TestIds.Next(), TestIds.Next(), TestIds.Next()];
    private readonly long[] B = [TestIds.Next(), TestIds.Next(), TestIds.Next(), TestIds.Next()];
    private readonly long Outsider = TestIds.Next();

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly AccountDao _accounts = EvoS.Framework.DataAccess.DB.CreateInMemory().AccountDao;
    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingClientNotifier _notifier = new();
    private readonly IGroupRegistry _groups;
    private readonly GameTypeAvailabilityManager _availability;
    private readonly MatchEventManager _manager;

    public MatchEventManagerTest(ITestOutputHelper output) : base(output)
    {
        foreach (long accountId in A.Concat(B).Append(Outsider))
        {
            _accounts.CreateAccount(TestAccountHelper.MakeAccount(accountId, $"event{accountId}", 1500, 0, ""));
        }

        _groups = new GroupManager(_sessions, _notifier, _accounts, _time);
        _availability = new GameTypeAvailabilityManager(_notifier);
        var queue = new MatchmakingQueue(GameType.PvP, true, new IdleQueueHost(), _groups,
            new FakeServerPool { Available = true }, new QueuePriorityManager(_time), _notifier, _accounts,
            Mock.Of<MatchHistoryDao>(), _time);
        var matchmaking = new Mock<IMatchmakingManager>();
        matchmaking.Setup(m => m.GetQueue(GameType.PvP)).Returns(queue);
        _manager = new MatchEventManager(_sessions, _groups, matchmaking.Object, _availability, _notifier, _accounts,
            _time);
    }

    private static string Handle(long accountId) => $"event{accountId}#{accountId}";

    private static List<EventPlayerRequest> Team(params long[] accountIds) =>
        accountIds.Select(id => new EventPlayerRequest(id, [])).ToList();

    private MatchEventStatus Create(string name = "test event")
    {
        MatchEventResult result = _manager.CreateEvent(name, Deathmatch, Team(A), Team(B));
        Assert.True(result.Succeeded, result.Message);
        return result.Status!;
    }

    private MatchEventStatus CreateActive()
    {
        MatchEventStatus ev = Create();
        Assert.True(_manager.ActivateEvent(ev.Id).Succeeded);
        return ev;
    }

    private void AssertInvalid(MatchEventResult result, string messagePart)
    {
        Assert.Equal(MatchEventError.InvalidRequest, result.Error);
        Assert.Contains(messagePart, result.Message);
        Assert.Null(result.Status);
        Assert.Empty(_manager.GetEvents());
    }

    // The client has logged in: its session started and it was sent LobbyServerReadyNotification
    private void LogIn(long accountId)
    {
        _sessions.OnPlayerReady(_sessions.StartSession(accountId));
    }

    private void StartSessions(IEnumerable<long> accountIds)
    {
        foreach (long accountId in accountIds)
        {
            _sessions.StartSession(accountId);
        }
    }

    private MatchEventState StateOf(Guid eventId) => _manager.GetStatus(eventId)!.State;

    private void AssertBlockedBy(MatchEventStatus ev, long accountId)
    {
        GameTypeAvailabilityManager.BlockInfo block = Assert.Single(_availability.GetBlocks(accountId));
        Assert.Equal($"MatchEvent:{ev.Id}", block.Source);
        Assert.Equal(EventFlags, block.Flags);
        Assert.Contains(ev.Name, block.Reason);
    }

    // The players are in one group, which the first leads, with no one else in it
    private void AssertGroupedAndLedBy(params long[] accountIds)
    {
        GroupInfo group = _groups.GetPlayerGroup(accountIds[0]);
        Assert.Equal(accountIds.Order(), group.Members.Order());
        Assert.Equal(accountIds[0], group.Leader);
    }

    // ---- Creating ----

    [Fact]
    public void Create_Pending_PlayersHeldToNothing()
    {
        StartSessions(A.Concat(B));
        Dictionary<long, long> groupsBefore = A.Concat(B).ToDictionary(id => id, id => _groups.GetGroupID(id));

        MatchEventStatus ev = Create();

        Assert.Equal(MatchEventState.Pending, ev.State);
        Assert.Equal("test event", ev.Name);
        Assert.Equal([Deathmatch], ev.SubTypes);
        Assert.Equal(A, ev.TeamA.Select(p => p.AccountId));
        Assert.Equal(B, ev.TeamB.Select(p => p.AccountId));
        Assert.Equal(Handle(A[0]), ev.TeamA[0].Handle);
        Assert.All(ev.TeamA.Concat(ev.TeamB), p => Assert.Equal(0, p.SubTypeIndex));
        Assert.Equal(_time.GetUtcNow().UtcDateTime, ev.CreatedAt);
        Assert.Null(ev.FinishedAt);
        Assert.All(A.Concat(B), id => Assert.Empty(_availability.GetBlocks(id)));
        Assert.All(A.Concat(B), id => Assert.Equal(groupsBefore[id], _groups.GetGroupID(id)));
        Assert.Equal([ev.Id], _manager.GetEvents().Select(e => e.Id));
    }

    [Fact]
    public void Create_PlayersGivenSeveralCharacters_PlayAsymmetricSubTypes()
    {
        // Team A: one player controlling all four; team B: two players controlling two each
        MatchEventResult result = _manager.CreateEvent("asymmetric", Deathmatch,
            [new EventPlayerRequest(A[0], Characters[..4])],
            [new EventPlayerRequest(B[0], Characters[4..6]), new EventPlayerRequest(B[1], Characters[6..8])]);

        Assert.True(result.Succeeded, result.Message);
        MatchEventStatus ev = result.Status!;
        Assert.Equal([Deathmatch, Asymmetric4Deathmatch, Asymmetric2Deathmatch], ev.SubTypes);
        Assert.Equal(1, ev.TeamA[0].SubTypeIndex);
        Assert.Equal(Characters[..4], ev.TeamA[0].Characters);
        Assert.All(ev.TeamB, p => Assert.Equal(2, p.SubTypeIndex));
    }

    [Fact]
    public void Create_ControlAllBotsSubType_OnePlayerATeam()
    {
        MatchEventResult result = _manager.CreateEvent("duel", AllFourCharacters, Team(A[0]), Team(B[0]));

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal([AllFourCharacters], result.Status!.SubTypes);
    }

    [Fact]
    public void Create_NoName_Invalid()
    {
        AssertInvalid(_manager.CreateEvent(" ", Deathmatch, Team(A), Team(B)), "name");
    }

    [Theory]
    [InlineData("NoSuchSubType@SubTypes")]
    [InlineData(Asymmetric2Deathmatch)] // the players' given characters pick an asymmetric one
    [InlineData("")]
    public void Create_NotABaseSubTypeOfTheQueue_Invalid(string subType)
    {
        AssertInvalid(_manager.CreateEvent("test event", subType, Team(A), Team(B)), "sub type");
    }

    [Fact]
    public void Create_EmptyTeam_Invalid()
    {
        AssertInvalid(_manager.CreateEvent("test event", Deathmatch, Team(A), []), "Team B has no players");
    }

    [Fact]
    public void Create_PlayerTwiceInATeam_Invalid()
    {
        AssertInvalid(_manager.CreateEvent("test event", Deathmatch, Team(A[0], A[1], A[2], A[0]), Team(B)),
            A[0].ToString());
    }

    [Fact]
    public void Create_PlayerInBothTeams_Invalid()
    {
        AssertInvalid(_manager.CreateEvent("test event", Deathmatch, Team(A), Team(B[0], B[1], B[2], A[3])),
            A[3].ToString());
    }

    [Fact]
    public void Create_UnknownPlayer_Invalid()
    {
        long unknown = TestIds.Next();

        AssertInvalid(_manager.CreateEvent("test event", Deathmatch, Team(A[0], A[1], A[2], unknown), Team(B)),
            unknown.ToString());
    }

    [Theory]
    [InlineData(CharacterType.None)]
    [InlineData(CharacterType.PendingWillFill)]
    [InlineData(CharacterType.PunchingDummy)]
    [InlineData(CharacterType.TestFreelancer1)]
    public void Create_CharacterNotPlayable_Invalid(CharacterType character)
    {
        List<EventPlayerRequest> teamA = [new(A[0], [character]), ..Team(A[1], A[2], A[3])];

        AssertInvalid(_manager.CreateEvent("test event", Deathmatch, teamA, Team(B)), character.ToString());
    }

    [Fact]
    public void Create_MoreCharactersThanAnySubTypeHasAPlayerControl_Invalid()
    {
        // Five: the asymmetric sub types go up to four
        AssertInvalid(
            _manager.CreateEvent("test event", AllFourCharacters, [new(A[0], Characters[..5])], Team(B[0])),
            "5 characters");
    }

    [Fact]
    public void Create_CharacterTwiceInATeam_Invalid()
    {
        List<EventPlayerRequest> teamA =
        [
            new(A[0], [CharacterType.Scoundrel]), new(A[1], [CharacterType.Archer, CharacterType.Scoundrel]),
            new(A[2], []),
        ];

        AssertInvalid(_manager.CreateEvent("test event", Deathmatch, teamA, Team(B)), "Scoundrel");
    }

    [Fact]
    public void Create_TwiceInTheOtherTeam_Allowed()
    {
        List<EventPlayerRequest> teamA = [new(A[0], [CharacterType.Scoundrel]), ..Team(A[1], A[2], A[3])];
        List<EventPlayerRequest> teamB = [new(B[0], [CharacterType.Scoundrel]), ..Team(B[1], B[2], B[3])];

        Assert.True(_manager.CreateEvent("mirror", Deathmatch, teamA, teamB).Succeeded);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public void Create_TeamDoesNotFillTheSubType_Invalid(int characters)
    {
        // Four players, the first controlling the rest of the characters
        int first = characters - 3;
        List<EventPlayerRequest> teamA = [new(A[0], Characters[..first]), ..Team(A[1], A[2], A[3])];
        if (first == 0)
        {
            teamA = Team(A[0], A[1], A[2]);
        }

        AssertInvalid(_manager.CreateEvent("test event", Deathmatch, teamA, Team(B)),
            $"Team A has {characters} characters");
    }

    [Fact]
    public void Create_PlayerInAnotherEvent_ConflictNamingThem()
    {
        MatchEventStatus first = Create("first");

        MatchEventResult result = _manager.CreateEvent("second", AllFourCharacters, Team(Outsider), Team(B[0]));

        Assert.Equal(MatchEventError.Conflict, result.Error);
        Assert.Contains(Handle(B[0]), result.Message);
        Assert.Contains("first", result.Message);
        Assert.DoesNotContain(Handle(Outsider), result.Message);
        Assert.Equal([first.Id], _manager.GetEvents().Select(e => e.Id));
    }

    // ---- Activating ----

    [Fact]
    public void Activate_BlocksThePlayersAndGroupsEachTeam()
    {
        StartSessions(A.Concat(B).Append(Outsider));
        MatchEventStatus ev = Create();

        MatchEventResult result = _manager.ActivateEvent(ev.Id);

        Assert.True(result.Succeeded);
        Assert.Equal(MatchEventState.Active, result.Status!.State);
        Assert.All(A.Concat(B), id => AssertBlockedBy(ev, id));
        Assert.Empty(_availability.GetBlocks(Outsider));
        AssertGroupedAndLedBy(A);
        AssertGroupedAndLedBy(B);
        Assert.Equal([Outsider], _groups.GetPlayerGroup(Outsider).Members);
        Assert.All(A.Concat(B), id => Assert.Contains(_notifier.SystemMessageTexts,
            message => message.AccountId == id && message.Text.Contains("test event")));
    }

    [Fact]
    public void Activate_ATeamPlayerGroupedWithAnOutsider_MovedIntoTheTeamsGroup()
    {
        StartSessions(A.Concat(B).Append(Outsider));
        _groups.JoinGroup(_groups.GetGroupID(Outsider), A[0]);
        _groups.JoinGroup(_groups.GetGroupID(Outsider), A[1]);

        _manager.ActivateEvent(Create().Id);

        AssertGroupedAndLedBy(A);
        Assert.Equal([Outsider], _groups.GetPlayerGroup(Outsider).Members);
    }

    [Fact]
    public void Activate_TeamAlreadyGroupedUnderAnotherLeader_KeepsTheGroupAndPromotesTheCaptain()
    {
        StartSessions(A.Concat(B));
        long groupId = _groups.GetGroupID(A[3]);
        foreach (long accountId in A[..3])
        {
            _groups.JoinGroup(groupId, accountId);
        }

        _manager.ActivateEvent(Create().Id);

        Assert.Equal(groupId, _groups.GetGroupID(A[0]));
        AssertGroupedAndLedBy(A);
    }

    [Fact]
    public void Activate_CaptainOffline_GroupedWithoutThemAndLedByThemOnceTheyLogIn()
    {
        StartSessions(A[1..].Concat(B));
        _manager.ActivateEvent(Create().Id);
        AssertGroupedAndLedBy(A[1..]);

        LogIn(A[0]);

        AssertGroupedAndLedBy(A);
    }

    [Fact]
    public void Activate_WholeTeamOffline_GroupFormedAsTheyLogIn()
    {
        StartSessions(B);
        MatchEventStatus ev = CreateActive();
        Assert.All(A, id => AssertBlockedBy(ev, id));

        LogIn(A[2]);
        AssertGroupedAndLedBy(A[2]);
        LogIn(A[1]);
        LogIn(A[0]);

        AssertGroupedAndLedBy(A[0], A[1], A[2]);
        AssertGroupedAndLedBy(B);
    }

    [Fact]
    public void Activate_PlayerLogsInAgain_BackInTheTeamsGroup()
    {
        StartSessions(A.Concat(B));
        CreateActive();

        _sessions.EndSession(A[1]);
        AssertGroupedAndLedBy(A[0], A[2], A[3]);
        LogIn(A[1]);

        AssertGroupedAndLedBy(A);
    }

    [Fact]
    public void Pending_PlayerLogsIn_NotGrouped()
    {
        StartSessions(A[1..]);
        Create();

        LogIn(A[0]);

        Assert.Equal([A[0]], _groups.GetPlayerGroup(A[0]).Members);
    }

    [Fact]
    public void Activate_Twice_ConflictAndNothingChanges()
    {
        StartSessions(A.Concat(B));
        MatchEventStatus ev = CreateActive();
        _notifier.ClearRecorded();

        MatchEventResult result = _manager.ActivateEvent(ev.Id);

        Assert.Equal(MatchEventError.Conflict, result.Error);
        Assert.Contains("Active", result.Message);
        Assert.Empty(_notifier.SystemMessageTexts);
        Assert.Empty(_notifier.GroupRefreshes);
    }

    [Fact]
    public void UnknownEvent_NotFound()
    {
        Guid unknown = Guid.NewGuid();

        Assert.Equal(MatchEventError.NotFound, _manager.ActivateEvent(unknown).Error);
        Assert.Equal(MatchEventError.NotFound, _manager.CompleteEvent(unknown).Error);
        Assert.Equal(MatchEventError.NotFound, _manager.CancelEvent(unknown).Error);
        Assert.Null(_manager.GetStatus(unknown));
    }

    // ---- Completing and cancelling ----

    [Fact]
    public void Complete_Active_LiftsTheBlocksAndFreesThePlayers()
    {
        StartSessions(A.Concat(B));
        MatchEventStatus ev = CreateActive();
        _time.Advance(TimeSpan.FromHours(1));

        MatchEventResult result = _manager.CompleteEvent(ev.Id);

        Assert.True(result.Succeeded);
        Assert.Equal(MatchEventState.Completed, result.Status!.State);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, result.Status.FinishedAt);
        Assert.All(A.Concat(B), id => Assert.Empty(_availability.GetBlocks(id)));
        Assert.True(_manager.CreateEvent("next", Deathmatch, Team(A), Team(B)).Succeeded);
    }

    [Fact]
    public void Complete_Pending_Conflict()
    {
        MatchEventStatus ev = Create();

        Assert.Equal(MatchEventError.Conflict, _manager.CompleteEvent(ev.Id).Error);
        Assert.Equal(MatchEventState.Pending, StateOf(ev.Id));
    }

    [Fact]
    public void Cancel_Pending_Cancelled()
    {
        MatchEventStatus ev = Create();

        MatchEventResult result = _manager.CancelEvent(ev.Id);

        Assert.True(result.Succeeded);
        Assert.Equal(MatchEventState.Cancelled, result.Status!.State);
        Assert.NotNull(result.Status.FinishedAt);
        Assert.True(_manager.CreateEvent("next", Deathmatch, Team(A), Team(B)).Succeeded);
    }

    [Fact]
    public void Cancel_Active_LiftsTheBlocks()
    {
        StartSessions(A.Concat(B));
        MatchEventStatus ev = CreateActive();

        Assert.True(_manager.CancelEvent(ev.Id).Succeeded);

        Assert.Equal(MatchEventState.Cancelled, StateOf(ev.Id));
        Assert.All(A.Concat(B), id => Assert.Empty(_availability.GetBlocks(id)));
    }

    // A finished event's players may be in a newer one, which finishing it again would have freed them from
    [Theory]
    [InlineData(MatchEventState.Completed)]
    [InlineData(MatchEventState.Cancelled)]
    public void Finished_FinishedAgain_ConflictAndTheNewerEventStands(MatchEventState finishedAs)
    {
        StartSessions(A.Concat(B));
        MatchEventStatus first = CreateActive();
        Assert.True((finishedAs == MatchEventState.Completed
            ? _manager.CompleteEvent(first.Id)
            : _manager.CancelEvent(first.Id)).Succeeded);
        MatchEventStatus second = CreateActive();

        Assert.Equal(MatchEventError.Conflict, _manager.CompleteEvent(first.Id).Error);
        Assert.Equal(MatchEventError.Conflict, _manager.CancelEvent(first.Id).Error);
        Assert.Equal(MatchEventError.Conflict, _manager.ActivateEvent(first.Id).Error);

        Assert.Equal(finishedAs, StateOf(first.Id));
        Assert.Equal(MatchEventState.Active, StateOf(second.Id));
        Assert.All(A.Concat(B), id => AssertBlockedBy(second, id));
        Assert.Equal(MatchEventError.Conflict, _manager.CreateEvent("third", Deathmatch, Team(A), Team(B)).Error);
    }

    [Fact]
    public void Finished_PlayerLogsIn_NotGrouped()
    {
        StartSessions(A[1..].Concat(B));
        MatchEventStatus ev = CreateActive();
        _manager.CancelEvent(ev.Id);

        LogIn(A[0]);

        Assert.Equal([A[0]], _groups.GetPlayerGroup(A[0]).Members);
    }

    // ---- Listing ----

    [Fact]
    public void Finished_ListedForADay()
    {
        MatchEventStatus finished = _manager.CreateEvent("finished", AllFourCharacters, Team(A[0]), Team(B[0])).Status!;
        _time.Advance(TimeSpan.FromSeconds(1));
        MatchEventStatus pending = _manager.CreateEvent("pending", AllFourCharacters, Team(A[1]), Team(B[1])).Status!;
        _manager.CancelEvent(finished.Id);

        _time.Advance(MatchEventManager.FinishedEventLifetime - TimeSpan.FromSeconds(1));
        Assert.Equal([finished.Id, pending.Id], _manager.GetEvents().Select(e => e.Id));
        Assert.NotNull(_manager.GetStatus(finished.Id));

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([pending.Id], _manager.GetEvents().Select(e => e.Id));
        Assert.Null(_manager.GetStatus(finished.Id));
        Assert.Equal(MatchEventError.NotFound, _manager.CancelEvent(finished.Id).Error);
        Assert.NotNull(_manager.GetStatus(pending.Id));
    }

    // IQueueHost is internal, which Moq cannot proxy
    private sealed class IdleQueueHost : IQueueHost
    {
        public bool Enabled => false;

        public Task StartGameAsync(List<MatchPlayerData> teamA, List<MatchPlayerData> teamB, GameType gameType,
            List<GameSubType> gameSubTypes, int subTypeIndex, Dictionary<long, DateTime> queueEntryTimes) =>
            throw new InvalidOperationException("The queue does not start games in these tests");

        public bool IsBlockedFromMatch(long accountId, GameType gameType) => false;

        public void UpdateSelectedSubTypes(GroupInfo groupInfo, bool resetReadyStateIfUpdated = true)
        {
        }

        public void OnGroupLeftQueue(long groupId)
        {
        }
    }
}
