using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Event;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.Constants.Enums;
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
/// Tests for <see cref="MatchEventManager"/>, each on a manager of its own with a group manager and blocks of its own.
/// The sub types are the repository's (<see cref="TestSubTypeFiles.Catalog"/>). Players are online once the test starts
/// their session. A match starts as a game with no server that runs nothing (<see cref="EventGame"/>), as the
/// matchmaking fake returns it; the test plays the game's part, until its end. That a real game's start comes back
/// called off for a player who is offline is <see cref="StartFlowTest"/>'s.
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
    private readonly SavingAccountDao _accounts = new(EvoS.Framework.DataAccess.DB.CreateInMemory().AccountDao);
    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingClientNotifier _notifier = new();
    private readonly Mock<IGameRegistry> _games = new();
    private readonly IGroupRegistry _groups;
    private readonly GameTypeAvailabilityManager _availability;
    private readonly SubTypeCatalog _subTypes = TestSubTypeFiles.Catalog();
    private readonly MatchEventManager _manager;

    // The matches the matchmaking fake started, oldest first
    private readonly List<StartedMatch> _started = [];

    // The game the matchmaking fake starts next; null for no game server free
    private Func<EventGame?> NextGame { get; set; } = () => new EventGame();

    private sealed record StartedMatch(
        List<MatchPlayerData> TeamA,
        List<MatchPlayerData> TeamB,
        GameType GameType,
        List<GameSubType> SubTypes,
        int SubTypeIndex,
        MatchParameters Parameters,
        EventGame? Game);

    public MatchEventManagerTest(ITestOutputHelper output) : base(output)
    {
        foreach (long accountId in A.Concat(B).Append(Outsider))
        {
            PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"event{accountId}", 1500, 0, "");
            account.CharacterData = Characters.ToDictionary(c => c, c => new PersistedCharacterData(c));
            _accounts.CreateAccount(account);
        }

        _groups = new GroupManager(_sessions, _notifier, _accounts, _time);
        _availability = new GameTypeAvailabilityManager(_notifier, _subTypes);
        var matchmaking = new Mock<IMatchmakingManager>();
        matchmaking
            .Setup(m => m.StartGame(
                It.IsAny<List<MatchPlayerData>>(),
                It.IsAny<List<MatchPlayerData>>(),
                It.IsAny<GameType>(),
                It.IsAny<List<GameSubType>>(),
                It.IsAny<SubTypeSnapshot>(),
                It.IsAny<int>(),
                It.IsAny<MatchParameters>()))
            .Returns((List<MatchPlayerData> teamA, List<MatchPlayerData> teamB, GameType gameType,
                List<GameSubType> subTypes, SubTypeSnapshot _, int subTypeIndex, MatchParameters parameters) =>
            {
                EventGame? game = NextGame();
                _started.Add(new StartedMatch(teamA, teamB, gameType, subTypes, subTypeIndex, parameters, game));
                return game!;
            });
        _manager = new MatchEventManager(_sessions, _groups, _games.Object, matchmaking.Object, _availability, _subTypes,
            _notifier, _accounts, _time);
    }

    // The in-memory accounts, recording the ones saved
    private sealed class SavingAccountDao(AccountDao accounts) : AccountDao
    {
        public List<long> Saved { get; } = [];

        public PersistedAccountData GetAccount(long accountId) => accounts.GetAccount(accountId);

        public void CreateAccount(PersistedAccountData data) => accounts.CreateAccount(data);

        public bool TryUpdate(long accountId, AccountParts parts, Func<PersistedAccountData, bool> change,
            out PersistedAccountData account, CharacterType? character = null)
        {
            bool saved = accounts.TryUpdate(accountId, parts, change, out account, character);
            if (saved)
            {
                Saved.Add(accountId);
            }
            return saved;
        }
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

    // The event's match being played, every player online
    private (MatchEventStatus Event, EventGame Game) StartMatch()
    {
        StartSessions(A.Concat(B));
        MatchEventStatus ev = CreateActive();
        MatchEventResult result = _manager.StartMatch(ev.Id);
        Assert.True(result.Succeeded, result.Message);
        return (ev, _started[^1].Game!);
    }

    private EventMatch LastMatch(Guid eventId) => _manager.GetStatus(eventId)!.Matches[^1];

    private GameSubType QueueSubType(string name) =>
        _subTypes.Get(GameType.PvP).SubTypes.Single(st => st.LocalizedName == name);

    private RecordingClientConnection Connection(long accountId) =>
        (RecordingClientConnection)_sessions.GetClientConnection(accountId)!;

    // What the event selected for the player, as their client was told
    private List<CharacterType> CharactersSelectedFor(long accountId) => _notifier.Sent
        .Where(sent => sent.AccountId == accountId)
        .Select(sent => sent.Message)
        .OfType<ForcedCharacterChangeFromServerNotification>()
        .Select(notification => notification.ChararacterInfo.CharacterType)
        .ToList();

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
        Assert.Null(ev.Owner);
        Assert.Null(ev.FinishedAt);
        Assert.All(A.Concat(B), id => Assert.Empty(_availability.GetBlocks(id)));
        Assert.All(A.Concat(B), id => Assert.Equal(groupsBefore[id], _groups.GetGroupID(id)));
        Assert.Equal([ev.Id], _manager.GetEvents().Select(e => e.Id));
    }

    // The manager only keeps it: whose an event is matters to the service API alone
    [Fact]
    public void Create_ByAServiceToken_TheTokensForGood()
    {
        StartSessions(A.Concat(B));
        ServiceTokenOwner token = new("token id", "tournament site");

        MatchEventResult result = _manager.CreateEvent("service event", Deathmatch, Team(A), Team(B), token);

        Assert.True(result.Succeeded, result.Message);
        Guid id = result.Status!.Id;
        Assert.Equal(token, result.Status.Owner);
        Assert.True(_manager.ActivateEvent(id).Succeeded);
        Assert.True(_manager.StartMatch(id).Succeeded);
        Assert.True(_manager.CancelEvent(id).Succeeded);
        Assert.Equal(token, _manager.GetStatus(id)!.Owner);
        Assert.Equal(token, Assert.Single(_manager.GetEvents()).Owner);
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
    public void Create_PlayerInAnotherEvent_RefusedNamingThem()
    {
        MatchEventStatus first = Create("first");

        MatchEventResult result = _manager.CreateEvent("second", AllFourCharacters, Team(Outsider), Team(B[0]));

        Assert.Equal(MatchEventError.PlayerInAnotherEvent, result.Error);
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
    public void Activate_Twice_RefusedAndNothingChanges()
    {
        StartSessions(A.Concat(B));
        MatchEventStatus ev = CreateActive();
        _notifier.ClearRecorded();

        MatchEventResult result = _manager.ActivateEvent(ev.Id);

        Assert.Equal(MatchEventError.WrongState, result.Error);
        Assert.Contains("Active", result.Message);
        Assert.Empty(_notifier.SystemMessageTexts);
        Assert.Empty(_notifier.GroupRefreshes);
    }

    [Fact]
    public void UnknownEvent_NotFound()
    {
        Guid unknown = Guid.NewGuid();

        Assert.Equal(MatchEventError.NotFound, _manager.ActivateEvent(unknown).Error);
        Assert.Equal(MatchEventError.NotFound, _manager.StartMatch(unknown).Error);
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
    public void Complete_Pending_Refused()
    {
        MatchEventStatus ev = Create();

        Assert.Equal(MatchEventError.WrongState, _manager.CompleteEvent(ev.Id).Error);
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
    public void Finished_FinishedAgain_RefusedAndTheNewerEventStands(MatchEventState finishedAs)
    {
        StartSessions(A.Concat(B));
        MatchEventStatus first = CreateActive();
        Assert.True((finishedAs == MatchEventState.Completed
            ? _manager.CompleteEvent(first.Id)
            : _manager.CancelEvent(first.Id)).Succeeded);
        MatchEventStatus second = CreateActive();

        Assert.Equal(MatchEventError.WrongState, _manager.CompleteEvent(first.Id).Error);
        Assert.Equal(MatchEventError.WrongState, _manager.CancelEvent(first.Id).Error);
        Assert.Equal(MatchEventError.WrongState, _manager.ActivateEvent(first.Id).Error);

        Assert.Equal(finishedAs, StateOf(first.Id));
        Assert.Equal(MatchEventState.Active, StateOf(second.Id));
        Assert.All(A.Concat(B), id => AssertBlockedBy(second, id));
        Assert.Equal(MatchEventError.PlayerInAnotherEvent, _manager.CreateEvent("third", Deathmatch, Team(A), Team(B)).Error);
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

    // ---- Characters ----

    // The client shows them, the group updates carry them, and the account keeps them as if the player had picked them
    [Fact]
    public void Activate_GivenCharacters_SelectedForThePlayers()
    {
        StartSessions(A.Concat(B));
        MatchEventStatus ev = _manager.CreateEvent("characters", Deathmatch,
            [new(A[0], [CharacterType.Archer]), ..Team(A[1], A[2], A[3])],
            [new(B[0], Characters[..4])]).Status!;

        _manager.ActivateEvent(ev.Id);

        Assert.Equal(CharacterType.Archer, _accounts.GetAccount(A[0]).AccountComponent.LastCharacter);
        AccountComponent controlling = _accounts.GetAccount(B[0]).AccountComponent;
        Assert.Equal(Characters[0], controlling.LastCharacter);
        Assert.Equal(Characters[1..4], controlling.LastRemoteCharacters.Take(3));
        Assert.Equal([A[0], B[0]], _accounts.Saved.Order());
        Assert.Equal([CharacterType.Archer], CharactersSelectedFor(A[0]));
        Assert.Equal([Characters[0]], CharactersSelectedFor(B[0]));
        Assert.Contains(_notifier.Sent, sent =>
            sent.AccountId == A[0] && sent.Message is PlayerAccountDataUpdateNotification);
        Assert.Contains((A[0], false), _notifier.GroupRefreshes);
        // Given none: they play what they have selected
        Assert.Empty(CharactersSelectedFor(A[1]));
        Assert.Equal(CharacterType.PendingWillFill, _accounts.GetAccount(A[1]).AccountComponent.LastCharacter);
    }

    [Fact]
    public void Activate_GivenCharactersAlreadySelected_NothingSent()
    {
        StartSessions(A.Concat(B));
        _accounts.GetAccount(A[0]).AccountComponent.LastCharacter = CharacterType.Archer;
        MatchEventStatus ev = _manager.CreateEvent("characters", Deathmatch,
            [new(A[0], [CharacterType.Archer]), ..Team(A[1], A[2], A[3])], Team(B)).Status!;

        _manager.ActivateEvent(ev.Id);

        Assert.Empty(_accounts.Saved);
        Assert.DoesNotContain(_notifier.Sent, sent => sent.AccountId == A[0]);
    }

    [Fact]
    public void Start_PlayerPickedAnotherCharacter_GivenOneSelectedAgain()
    {
        StartSessions(A.Concat(B));
        MatchEventStatus ev = _manager.CreateEvent("characters", Deathmatch,
            [new(A[0], [CharacterType.Archer]), ..Team(A[1], A[2], A[3])], Team(B)).Status!;
        _manager.ActivateEvent(ev.Id);
        _accounts.GetAccount(A[0]).AccountComponent.LastCharacter = CharacterType.Spark;
        _notifier.ClearRecorded();

        Assert.True(_manager.StartMatch(ev.Id).Succeeded);

        Assert.Equal(CharacterType.Archer, _accounts.GetAccount(A[0]).AccountComponent.LastCharacter);
        Assert.Equal([CharacterType.Archer], CharactersSelectedFor(A[0]));
    }

    // ---- Matches ----

    [Fact]
    public void Start_Active_InProgressWithTheTeamsInOrderAndUnrated()
    {
        StartSessions(A.Concat(B));
        MatchEventStatus ev = CreateActive();

        MatchEventResult result = _manager.StartMatch(ev.Id);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(MatchEventState.InProgress, result.Status!.State);
        StartedMatch started = Assert.Single(_started);
        Assert.Equal(A, started.TeamA.Select(p => p.AccountId));
        Assert.Equal(B, started.TeamB.Select(p => p.AccountId));
        Assert.Equal(GameType.PvP, started.GameType);
        Assert.Equal([Deathmatch], started.SubTypes.Select(st => st.LocalizedName));
        Assert.NotSame(QueueSubType(Deathmatch), started.SubTypes[0]);
        Assert.Equal(0, started.SubTypeIndex);
        Assert.True(started.Parameters.SkipEloUpdate);
        Assert.True(started.Parameters.SkipQueuePenalties);
        Assert.Null(started.Parameters.PreselectedMap);

        EventMatch match = Assert.Single(result.Status.Matches);
        Assert.Equal(EventMatchOutcome.InProgress, match.Outcome);
        Assert.Equal(started.Game!.ProcessCode, match.ProcessCode);
        Assert.Equal(EventGame.TestMap, match.Map);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, match.StartedAt);
        Assert.Null(match.EndedAt);
        Assert.Equal(GameStatus.FreelancerSelecting, match.GameStatus);
        Assert.All(A.Concat(B), id => AssertBlockedBy(ev, id));
    }

    [Fact]
    public void Start_PlayersGivenCharactersOrNone_PlayThemOrTheirSelection()
    {
        StartSessions(A.Concat(B));
        _accounts.GetAccount(A[1]).AccountComponent.LastCharacter = CharacterType.Spark;
        MatchEventStatus ev = _manager.CreateEvent("characters", Deathmatch,
            [new(A[0], [CharacterType.Archer]), ..Team(A[1], A[2], A[3])],
            [new(B[0], Characters[..4])]).Status!;
        _manager.ActivateEvent(ev.Id);

        Assert.True(_manager.StartMatch(ev.Id).Succeeded);

        StartedMatch started = Assert.Single(_started);
        Assert.Equal([CharacterType.Archer], started.TeamA[0].SelectedCharacters);
        Assert.Equal([CharacterType.Spark], started.TeamA[1].SelectedCharacters);
        Assert.Equal(Characters[..4], started.TeamB[0].SelectedCharacters);
        // Played as the base; the player controlling all four has the asymmetric sub type, and its Elo
        Assert.Equal([Deathmatch, Asymmetric4Deathmatch], started.SubTypes.Select(st => st.LocalizedName));
        Assert.Equal(0, started.SubTypeIndex);
        Assert.Equal(0, started.TeamA[0].SubTypeIndex);
        Assert.Equal(1, started.TeamB[0].SubTypeIndex);
        Assert.Equal(Elo.GetEloKey(GameType.PvP, started.SubTypes[1]), started.TeamB[0].EloKey);
    }

    [Fact]
    public void Start_MapOfThePool_PlayedOn()
    {
        StartSessions(A.Concat(B));
        MatchEventStatus ev = CreateActive();
        string map = QueueSubType(Deathmatch).GameMapConfigs.First(conf => conf.IsActive).Map;

        Assert.True(_manager.StartMatch(ev.Id, map).Succeeded);

        Assert.Equal(map, Assert.Single(_started).Parameters.PreselectedMap);
    }

    [Theory]
    [InlineData("NoSuchMap")]
    [InlineData("")]
    public void Start_MapNotOfThePool_InvalidAndNothingStarted(string map)
    {
        StartSessions(A.Concat(B));
        MatchEventStatus ev = CreateActive();

        MatchEventResult result = _manager.StartMatch(ev.Id, map);

        Assert.Equal(MatchEventError.InvalidRequest, result.Error);
        Assert.Contains($"{map} is not a map", result.Message);
        Assert.Empty(_started);
        Assert.Equal(MatchEventState.Active, StateOf(ev.Id));
    }

    [Fact]
    public void Start_PlayerOffline_RefusedNamingThem()
    {
        StartSessions(A.Concat(B).Where(id => id != B[2]));
        MatchEventStatus ev = CreateActive();

        MatchEventResult result = _manager.StartMatch(ev.Id);

        Assert.Equal(MatchEventError.PlayerOffline, result.Error);
        Assert.Contains(Handle(B[2]), result.Message);
        Assert.DoesNotContain(Handle(B[1]), result.Message);
        Assert.Empty(_started);
        Assert.Equal(MatchEventState.Active, StateOf(ev.Id));
    }

    // A block leaves a player in the game they are in: online, as their connection has it, or as the registry has it
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Start_PlayerInAGame_RefusedNamingThem(bool foundByTheRegistry)
    {
        StartSessions(A.Concat(B));
        MatchEventStatus ev = CreateActive();
        if (foundByTheRegistry)
        {
            _games.Setup(g => g.GetGameWithPlayer(B[2])).Returns(new EventGame());
        }
        else
        {
            Connection(B[2]).InGame = true;
        }

        MatchEventResult result = _manager.StartMatch(ev.Id);

        Assert.Equal(MatchEventError.PlayerInGame, result.Error);
        Assert.Contains(Handle(B[2]), result.Message);
        Assert.Empty(_started);
        Assert.Equal(MatchEventState.Active, StateOf(ev.Id));
    }

    [Fact]
    public void Start_NoGameServer_RefusedAndStillActive()
    {
        StartSessions(A.Concat(B));
        MatchEventStatus ev = CreateActive();
        NextGame = () => null;

        MatchEventResult result = _manager.StartMatch(ev.Id);

        Assert.Equal(MatchEventError.NoGameServer, result.Error);
        Assert.Equal(MatchEventState.Active, StateOf(ev.Id));
        Assert.Empty(_manager.GetStatus(ev.Id)!.Matches);
    }

    [Fact]
    public void Start_CalledOffAsItStarts_RefusedAndStillActive()
    {
        StartSessions(A.Concat(B));
        MatchEventStatus ev = CreateActive();
        NextGame = () =>
        {
            EventGame game = new();
            game.Cancel();
            return game;
        };

        MatchEventResult result = _manager.StartMatch(ev.Id);

        Assert.Equal(MatchEventError.MatchCalledOff, result.Error);
        Assert.Contains("called off", result.Message);
        Assert.Equal(MatchEventState.Active, StateOf(ev.Id));
        Assert.Empty(_manager.GetStatus(ev.Id)!.Matches);

        NextGame = () => new EventGame();
        Assert.True(_manager.StartMatch(ev.Id).Succeeded);
    }

    [Theory]
    [InlineData(MatchEventState.Pending)]
    [InlineData(MatchEventState.InProgress)]
    [InlineData(MatchEventState.Completed)]
    [InlineData(MatchEventState.Cancelled)]
    public void Start_NotActive_RefusedAndNothingStarted(MatchEventState state)
    {
        StartSessions(A.Concat(B));
        MatchEventStatus ev = Create();
        if (state != MatchEventState.Pending)
        {
            _manager.ActivateEvent(ev.Id);
        }
        switch (state)
        {
            case MatchEventState.InProgress:
                _manager.StartMatch(ev.Id);
                break;
            case MatchEventState.Completed:
                _manager.CompleteEvent(ev.Id);
                break;
            case MatchEventState.Cancelled:
                _manager.CancelEvent(ev.Id);
                break;
        }
        int started = _started.Count;

        MatchEventResult result = _manager.StartMatch(ev.Id);

        Assert.Equal(MatchEventError.WrongState, result.Error);
        Assert.Contains(state.ToString(), result.Message);
        Assert.Equal(started, _started.Count);
        Assert.Equal(state, StateOf(ev.Id));
    }

    [Fact]
    public void InProgress_ScoreShownAsItIsPlayed()
    {
        (MatchEventStatus ev, EventGame game) = StartMatch();
        game.SetStatus(GameStatus.Started);
        game.GameMetrics.CurrentTurn = 7;
        game.GameMetrics.TeamAPoints = 3;
        game.GameMetrics.TeamBPoints = 1;

        EventMatch match = LastMatch(ev.Id);

        Assert.Equal(EventMatchOutcome.InProgress, match.Outcome);
        Assert.Equal(GameStatus.Started, match.GameStatus);
        Assert.Equal((7, 3, 1), (match.Turns, match.TeamAPoints, match.TeamBPoints));
    }

    [Fact]
    public void MatchWon_ActiveAgainWithTheResult_AndTheNextMatchCanStart()
    {
        (MatchEventStatus ev, EventGame game) = StartMatch();
        game.GameMetrics.CurrentTurn = 14;
        _time.Advance(TimeSpan.FromMinutes(20));

        game.End(GameResult.TeamBWon, teamAPoints: 4, teamBPoints: 5, turns: 15);

        MatchEventStatus status = _manager.GetStatus(ev.Id)!;
        Assert.Equal(MatchEventState.Active, status.State);
        EventMatch match = Assert.Single(status.Matches);
        Assert.Equal(EventMatchOutcome.TeamBWon, match.Outcome);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, match.EndedAt);
        Assert.Null(match.GameStatus);
        Assert.Equal((15, 4, 5), (match.Turns, match.TeamAPoints, match.TeamBPoints));
        Assert.All(A.Concat(B), id => AssertBlockedBy(ev, id));

        MatchEventResult next = _manager.StartMatch(ev.Id);
        Assert.True(next.Succeeded, next.Message);
        Assert.Equal(
            [EventMatchOutcome.TeamBWon, EventMatchOutcome.InProgress],
            next.Status!.Matches.Select(m => m.Outcome));
    }

    [Theory]
    [InlineData(GameResult.TeamAWon, EventMatchOutcome.TeamAWon)]
    [InlineData(GameResult.TieGame, EventMatchOutcome.Tie)]
    [InlineData(GameResult.NoResult, EventMatchOutcome.NoResult)]
    [InlineData(null, EventMatchOutcome.NoResult)] // the game server was lost
    public void MatchOver_RecordedAsItEnded(GameResult? result, EventMatchOutcome outcome)
    {
        (MatchEventStatus ev, EventGame game) = StartMatch();
        game.GameMetrics.CurrentTurn = 9;

        game.End(result, turns: 10);

        Assert.Equal(MatchEventState.Active, StateOf(ev.Id));
        Assert.Equal(outcome, LastMatch(ev.Id).Outcome);
        // As last reported if the server sent no summary
        Assert.Equal(result is null ? 9 : 10, LastMatch(ev.Id).Turns);
    }

    // A dodge, a player who left or went offline, or a lost game server, in the draft or the loadout selection
    [Fact]
    public void MatchCalledOff_ActiveAgainAndRecordedCancelled()
    {
        (MatchEventStatus ev, EventGame game) = StartMatch();
        _time.Advance(TimeSpan.FromSeconds(30));

        game.Cancel();

        Assert.Equal(MatchEventState.Active, StateOf(ev.Id));
        EventMatch match = LastMatch(ev.Id);
        Assert.Equal(EventMatchOutcome.Cancelled, match.Outcome);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, match.EndedAt);
    }

    [Fact]
    public void Cancel_InProgress_EndsTheGameWithNoResultAndFreesThePlayers()
    {
        (MatchEventStatus ev, EventGame game) = StartMatch();
        game.SetStatus(GameStatus.Started);

        MatchEventResult result = _manager.CancelEvent(ev.Id);

        Assert.True(result.Succeeded);
        Assert.Equal(MatchEventState.Cancelled, result.Status!.State);
        Assert.Equal(EventMatchOutcome.NoResult, Assert.Single(result.Status.Matches).Outcome);
        Assert.All(A.Concat(B), id => Assert.Empty(_availability.GetBlocks(id)));
        Assert.Contains(_notifier.SystemMessageTexts, message =>
            message.AccountId == A[0] && message.Text.Contains("match ended with no result"));

        // The game server ends it as a tie, which the game takes for no result as an admin asked for none
        game.End(GameResult.TieGame);
        Assert.False(game.HasResult);
        Assert.Equal(MatchEventState.Cancelled, StateOf(ev.Id));
        Assert.Equal(EventMatchOutcome.NoResult, LastMatch(ev.Id).Outcome);
    }

    [Fact]
    public void Complete_InProgress_RefusedAndTheMatchGoesOn()
    {
        (MatchEventStatus ev, EventGame game) = StartMatch();

        MatchEventResult result = _manager.CompleteEvent(ev.Id);

        Assert.Equal(MatchEventError.WrongState, result.Error);
        Assert.Contains("InProgress", result.Message);
        Assert.All(A.Concat(B), id => AssertBlockedBy(ev, id));

        game.End(GameResult.TeamAWon);
        Assert.True(_manager.CompleteEvent(ev.Id).Succeeded);
    }

    [Fact]
    public void InProgress_PlayerLogsInAgain_BackInTheTeamsGroup()
    {
        StartMatch();

        _sessions.EndSession(A[1]);
        LogIn(A[1]);

        AssertGroupedAndLedBy(A);
    }

    // ---- Telling of the ends ----

    // Records what the manager raises, in order
    private List<(string What, MatchEventStatus Status)> RecordEnds()
    {
        List<(string, MatchEventStatus)> raised = [];
        _manager.MatchEnded += status => raised.Add(("match ended", status));
        _manager.EventFinished += status => raised.Add(("finished", status));
        return raised;
    }

    public enum MatchEnd { Won, ServerLost, CalledOff }

    [Theory]
    [InlineData(MatchEnd.Won, EventMatchOutcome.TeamAWon)]
    [InlineData(MatchEnd.ServerLost, EventMatchOutcome.NoResult)]
    [InlineData(MatchEnd.CalledOff, EventMatchOutcome.Cancelled)]
    public void MatchOver_MatchEndedWithTheEventAsTheEndLeftIt(MatchEnd end, EventMatchOutcome outcome)
    {
        (MatchEventStatus ev, EventGame game) = StartMatch();
        List<(string What, MatchEventStatus Status)> raised = RecordEnds();
        _time.Advance(TimeSpan.FromMinutes(5));

        switch (end)
        {
            case MatchEnd.Won: game.End(GameResult.TeamAWon); break;
            case MatchEnd.ServerLost: game.End(null); break;
            case MatchEnd.CalledOff: game.Cancel(); break;
        }

        (string what, MatchEventStatus status) = Assert.Single(raised);
        Assert.Equal("match ended", what);
        Assert.Equal(ev.Id, status.Id);
        Assert.Equal(MatchEventState.Active, status.State);
        EventMatch match = Assert.Single(status.Matches);
        Assert.Equal(outcome, match.Outcome);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, match.EndedAt);
    }

    [Fact]
    public void SecondMatchOver_TheLastMatchIsTheOneThatEnded()
    {
        (MatchEventStatus ev, EventGame first) = StartMatch();
        first.End(GameResult.TeamAWon);
        Assert.True(_manager.StartMatch(ev.Id).Succeeded);
        List<(string What, MatchEventStatus Status)> raised = RecordEnds();

        _started[^1].Game!.End(GameResult.TeamBWon);

        Assert.Equal(
            [EventMatchOutcome.TeamAWon, EventMatchOutcome.TeamBWon],
            Assert.Single(raised).Status.Matches.Select(m => m.Outcome));
    }

    [Fact]
    public void Cancel_InProgress_MatchEndedThenFinished()
    {
        (MatchEventStatus ev, EventGame game) = StartMatch();
        List<(string What, MatchEventStatus Status)> raised = RecordEnds();
        _time.Advance(TimeSpan.FromMinutes(5));

        _manager.CancelEvent(ev.Id);
        // The game's end afterwards tells of nothing more
        game.End(GameResult.TieGame);

        Assert.Equal(["match ended", "finished"], raised.Select(r => r.What));
        Assert.All(raised, r =>
        {
            Assert.Equal(MatchEventState.Cancelled, r.Status.State);
            Assert.Equal(_time.GetUtcNow().UtcDateTime, r.Status.FinishedAt);
            EventMatch match = Assert.Single(r.Status.Matches);
            Assert.Equal(EventMatchOutcome.NoResult, match.Outcome);
            Assert.Equal(_time.GetUtcNow().UtcDateTime, match.EndedAt);
        });
    }

    [Theory]
    [InlineData(MatchEventState.Pending, MatchEventState.Cancelled)]
    [InlineData(MatchEventState.Active, MatchEventState.Cancelled)]
    [InlineData(MatchEventState.Active, MatchEventState.Completed)]
    public void Finished_NoMatchPlayed_EventFinishedOnly(MatchEventState from, MatchEventState to)
    {
        MatchEventStatus ev = from == MatchEventState.Active ? CreateActive() : Create();
        List<(string What, MatchEventStatus Status)> raised = RecordEnds();

        Assert.True((to == MatchEventState.Completed ? _manager.CompleteEvent(ev.Id) : _manager.CancelEvent(ev.Id)).Succeeded);

        (string what, MatchEventStatus status) = Assert.Single(raised);
        Assert.Equal("finished", what);
        Assert.Equal(to, status.State);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, status.FinishedAt);
    }

    [Fact]
    public void Refused_NothingRaised()
    {
        MatchEventStatus ev = Create();
        List<(string What, MatchEventStatus Status)> raised = RecordEnds();

        Assert.False(_manager.CompleteEvent(ev.Id).Succeeded);
        Assert.False(_manager.CancelEvent(Guid.NewGuid()).Succeeded);
        _manager.ActivateEvent(ev.Id);
        StartSessions(A.Concat(B));
        NextGame = () =>
        {
            EventGame game = new();
            game.Cancel();
            return game;
        };
        Assert.Equal(MatchEventError.MatchCalledOff, _manager.StartMatch(ev.Id).Error);
        Assert.Empty(raised);
        _manager.CancelEvent(ev.Id);
        raised.Clear();

        Assert.False(_manager.CancelEvent(ev.Id).Succeeded);
        Assert.False(_manager.CompleteEvent(ev.Id).Succeeded);

        Assert.Empty(raised);
    }

    // A handler may call out, the manager included, from another thread
    [Fact]
    public void Raised_OutsideTheLock()
    {
        (MatchEventStatus ev, EventGame game) = StartMatch();
        List<bool> managerFree = [];
        void CallIn(MatchEventStatus _) =>
            managerFree.Add(Task.Run(() => _manager.GetEvents()).Wait(TimeSpan.FromSeconds(10)));
        _manager.MatchEnded += CallIn;
        _manager.EventFinished += CallIn;

        game.End(GameResult.TeamAWon);
        _manager.CompleteEvent(ev.Id);

        Assert.Equal([true, true], managerFree);
    }

    [Fact]
    public void HandlerFails_LoggedAndTheChangeStands()
    {
        MatchEventStatus ev = CreateActive();
        _manager.EventFinished += _ => throw new InvalidOperationException("handler failed");
        List<(string What, MatchEventStatus Status)> raised = RecordEnds();
        using LogCapture logs = new();

        MatchEventResult result = _manager.CompleteEvent(ev.Id);

        Assert.True(result.Succeeded);
        Assert.Equal(MatchEventState.Completed, StateOf(ev.Id));
        Assert.Single(raised);
        Assert.Contains(logs.Mentioning(ev.Id.ToString()), e => e.ExceptionObject?.Message == "handler failed");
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
}
