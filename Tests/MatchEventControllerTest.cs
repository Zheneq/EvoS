using System.Security.Claims;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Event;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;
using static CentralServer.ApiServer.MatchEventController;

namespace Tests;

/// <summary>
/// Tests for the admin API's match event handlers, called directly with a <see cref="MatchEventManager"/> of the
/// test's own, on the repository's PvP sub types (Config/GameSubTypes). A match starts as an <see cref="EventGame"/>.
/// What the manager does is <see cref="MatchEventManagerTest"/>'s; these test what the API takes and answers.
/// </summary>
public class MatchEventControllerTest : EvosTest
{
    private const string Deathmatch = "Deathmatch@SubTypes";
    private const string AllFourCharacters = "AllFourCharacters@SubTypes";
    private const string Asymmetric4Deathmatch = "Asymmetric4Deathmatch@SubTypes";

    private static readonly ClaimsPrincipal Admin = new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.Name, "admin"),
        new Claim(ClaimTypes.NameIdentifier, "1"),
    ]));

    private readonly long[] A = [TestIds.Next(), TestIds.Next(), TestIds.Next(), TestIds.Next()];
    private readonly long[] B = [TestIds.Next(), TestIds.Next(), TestIds.Next(), TestIds.Next()];

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly AccountDao _accounts = DB.CreateInMemory().AccountDao;
    private readonly FakeSessionRegistry _sessions = new();
    private readonly MatchmakingQueue _queue;
    private readonly MatchEventManager _events;

    // The parameters of the matches started, oldest first
    private readonly List<MatchParameters> _started = [];

    public MatchEventControllerTest(ITestOutputHelper output) : base(output)
    {
        foreach (long accountId in A.Concat(B))
        {
            _accounts.CreateAccount(TestAccountHelper.MakeAccount(accountId, $"api{accountId}", 1500, 0, ""));
        }

        RecordingClientNotifier notifier = new();
        IGroupRegistry groups = new GroupManager(_sessions, notifier, _accounts, _time);
        _queue = new MatchmakingQueue(GameType.PvP, true, new SubTypeCatalog(TestSubTypeFiles.Repository()),
            new IdleQueueHost(), groups,
            new FakeServerPool { Available = true }, new QueuePriorityManager(_time), notifier, _accounts,
            Mock.Of<MatchHistoryDao>(), _time);
        var matchmaking = new Mock<IMatchmakingManager>();
        matchmaking.Setup(m => m.GetQueue(GameType.PvP)).Returns(_queue);
        matchmaking
            .Setup(m => m.StartGame(
                It.IsAny<List<MatchPlayerData>>(),
                It.IsAny<List<MatchPlayerData>>(),
                It.IsAny<GameType>(),
                It.IsAny<List<GameSubType>>(),
                It.IsAny<int>(),
                It.IsAny<MatchParameters>()))
            .Returns((List<MatchPlayerData> _, List<MatchPlayerData> _, GameType _, List<GameSubType> _, int _,
                MatchParameters parameters) =>
            {
                _started.Add(parameters);
                return new EventGame();
            });
        _events = new MatchEventManager(_sessions, groups, Mock.Of<IGameRegistry>(), matchmaking.Object,
            new GameTypeAvailabilityManager(notifier), notifier, _accounts, _time);
    }

    private static string Handle(long accountId) => $"api{accountId}#{accountId}";

    private static List<EventPlayerRequestModel> Team(params long[] accountIds) =>
        accountIds.Select(id => new EventPlayerRequestModel { accountId = id }).ToList();

    private IResult Create(CreateEventRequest request) => CreateEvent(request, Admin, _events);

    private EventModel CreatePending()
    {
        IResult result = Create(new CreateEventRequest
        {
            name = "api event", subType = Deathmatch, teamA = Team(A), teamB = Team(B),
        });
        return Assert.IsType<Ok<EventModel>>(result).Value!;
    }

    private void LogInEveryone()
    {
        foreach (long accountId in A.Concat(B))
        {
            _sessions.StartSession(accountId);
        }
    }

    private static T Answered<T>(IResult result) => Assert.IsType<Ok<T>>(result).Value!;

    // The refusal and its kind
    private static EventErrorModel Refusal<TResult>(IResult result, MatchEventError kind)
        where TResult : IValueHttpResult<EventErrorModel>
    {
        EventErrorModel body = Assert.IsType<TResult>(result).Value!;
        Assert.Equal(kind.ToString(), body.error);
        return body;
    }

    // ---- Creating and listing ----

    [Fact]
    public void CreateEvent_TheEventAsTheManagerHasIt()
    {
        IResult result = Create(new CreateEventRequest
        {
            name = "api event",
            subType = Deathmatch,
            teamA =
            [
                new EventPlayerRequestModel { accountId = A[0], characters = ["Archer"] },
                ..Team(A[1], A[2], A[3]),
            ],
            teamB =
            [
                new EventPlayerRequestModel { accountId = B[0], characters = ["Scoundrel", "Archer", "Gremlins", "Manta"] },
            ],
        });

        EventModel ev = Answered<EventModel>(result);
        Assert.Equal("api event", ev.name);
        Assert.Equal("Pending", ev.state);
        Assert.Equal(Deathmatch, ev.subType);
        Assert.Equal(A, ev.teamA.Select(p => p.accountId));
        Assert.Equal(Handle(A[0]), ev.teamA[0].handle);
        Assert.Equal(["Archer"], ev.teamA[0].characters);
        Assert.Empty(ev.teamA[1].characters);
        Assert.All(ev.teamA, p => Assert.Equal(Deathmatch, p.subType));
        EventPlayerModel controlling = Assert.Single(ev.teamB);
        Assert.Equal(["Scoundrel", "Archer", "Gremlins", "Manta"], controlling.characters);
        Assert.Equal(Asymmetric4Deathmatch, controlling.subType);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, ev.createdAt);
        Assert.Null(ev.owner);
        Assert.Null(ev.finishedAt);
        Assert.Empty(ev.matches);

        Assert.Equal([ev.id], Answered<EventsResponse>(ListEvents(Admin, _events)).events.Select(e => e.id));
        Assert.Equal(ev.id, Answered<EventModel>(GetEvent(ev.id, Admin, _events)).id);
    }

    // An admin sees and runs every event, a service's too
    [Fact]
    public void ServicesEvent_ListedWithItsToken_AndRunByAnAdmin()
    {
        Guid id = _events.CreateEvent("service event", Deathmatch,
            A.Select(a => new EventPlayerRequest(a, [])).ToList(),
            B.Select(b => new EventPlayerRequest(b, [])).ToList(),
            new ServiceTokenOwner("token id", "tournament site")).Status!.Id;

        EventModel listed = Assert.Single(Answered<EventsResponse>(ListEvents(Admin, _events)).events);
        Assert.Equal(id, listed.id);
        Assert.Equal(("token id", "tournament site"), (listed.owner!.id, listed.owner.name));
        Assert.Equal("token id", Answered<EventModel>(GetEvent(id, Admin, _events)).owner!.id);
        Assert.Equal("Active", Answered<EventModel>(ActivateEvent(id, Admin, _events)).state);
        Assert.Equal("Cancelled", Answered<EventModel>(CancelEvent(id, Admin, _events)).state);
    }

    // Only a CharacterType by its name: not a number, another case, or several at once
    [Theory]
    [InlineData("3")]
    [InlineData("archer")]
    [InlineData(" Archer")]
    [InlineData("Archer,Scoundrel")]
    [InlineData("NoSuchFreelancer")]
    [InlineData("")]
    public void CreateEvent_CharacterNotByItsName_BadRequest(string character)
    {
        IResult result = Create(new CreateEventRequest
        {
            name = "api event",
            subType = Deathmatch,
            teamA = [new EventPlayerRequestModel { accountId = A[0], characters = [character] }, ..Team(A[1], A[2], A[3])],
            teamB = Team(B),
        });

        Assert.Contains($"Unknown character {character}", Refusal<BadRequest<EventErrorModel>>(result, MatchEventError.InvalidRequest).message);
        Assert.Empty(_events.GetEvents());
    }

    // As JSON can have it: `[null, ...]`
    [Fact]
    public void CreateEvent_NullPlayer_BadRequest()
    {
        IResult result = Create(new CreateEventRequest
        {
            name = "api event",
            subType = Deathmatch,
            teamA = Team(A),
            teamB = [..Team(B[0], B[1], B[2]), null!],
        });

        Assert.Equal("A team has a player that is null",
            Refusal<BadRequest<EventErrorModel>>(result, MatchEventError.InvalidRequest).message);
        Assert.Empty(_events.GetEvents());
    }

    // A name the manager refuses: one that is not a character to play
    [Fact]
    public void CreateEvent_CharacterNotPlayable_BadRequest()
    {
        IResult result = Create(new CreateEventRequest
        {
            name = "api event",
            subType = Deathmatch,
            teamA = [new EventPlayerRequestModel { accountId = A[0], characters = ["PunchingDummy"] }, ..Team(A[1], A[2], A[3])],
            teamB = Team(B),
        });

        Assert.Contains("PunchingDummy", Refusal<BadRequest<EventErrorModel>>(result, MatchEventError.InvalidRequest).message);
    }

    [Fact]
    public void CreateEvent_NothingGiven_BadRequest()
    {
        Refusal<BadRequest<EventErrorModel>>(Create(new CreateEventRequest()), MatchEventError.InvalidRequest);
    }

    [Fact]
    public void CreateEvent_PlayersInAnotherEvent_Conflict()
    {
        CreatePending();

        IResult result = Create(new CreateEventRequest
        {
            name = "second", subType = AllFourCharacters, teamA = Team(A[0]), teamB = Team(B[0]),
        });

        Assert.Contains(Handle(A[0]), Refusal<Conflict<EventErrorModel>>(result, MatchEventError.PlayerInAnotherEvent).message);
    }

    [Fact]
    public void NoSuchEvent_NotFound()
    {
        Guid unknown = Guid.NewGuid();

        Refusal<NotFound<EventErrorModel>>(GetEvent(unknown, Admin, _events), MatchEventError.NotFound);
        Refusal<NotFound<EventErrorModel>>(ActivateEvent(unknown, Admin, _events), MatchEventError.NotFound);
        Refusal<NotFound<EventErrorModel>>(StartMatch(unknown, null, Admin, _events), MatchEventError.NotFound);
        Refusal<NotFound<EventErrorModel>>(CompleteEvent(unknown, Admin, _events), MatchEventError.NotFound);
        Refusal<NotFound<EventErrorModel>>(CancelEvent(unknown, Admin, _events), MatchEventError.NotFound);
    }

    // ---- Taking an event through its states ----

    [Fact]
    public void ActivateStartCancel_AnsweredWithTheEvent()
    {
        LogInEveryone();
        EventModel ev = CreatePending();

        Assert.Equal("Active", Answered<EventModel>(ActivateEvent(ev.id, Admin, _events)).state);

        EventModel started = Answered<EventModel>(StartMatch(ev.id, null, Admin, _events));
        Assert.Equal("InProgress", started.state);
        EventMatchModel match = Assert.Single(started.matches);
        Assert.Equal("InProgress", match.outcome);
        Assert.Equal(EventGame.TestMap, match.map);
        Assert.Equal("FreelancerSelecting", match.gameStatus);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, match.startedAt);
        Assert.Null(match.endedAt);
        Assert.Null(Assert.Single(_started).PreselectedMap);

        EventModel cancelled = Answered<EventModel>(CancelEvent(ev.id, Admin, _events));
        Assert.Equal("Cancelled", cancelled.state);
        Assert.Equal("NoResult", Assert.Single(cancelled.matches).outcome);
        Assert.Null(cancelled.matches[0].gameStatus);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, cancelled.finishedAt);
    }

    [Fact]
    public void Complete_Active_Completed()
    {
        EventModel ev = CreatePending();
        ActivateEvent(ev.id, Admin, _events);

        Assert.Equal("Completed", Answered<EventModel>(CompleteEvent(ev.id, Admin, _events)).state);
    }

    [Fact]
    public void Complete_Pending_ConflictForTheState()
    {
        EventModel ev = CreatePending();

        Assert.Contains("Pending", Refusal<Conflict<EventErrorModel>>(CompleteEvent(ev.id, Admin, _events), MatchEventError.WrongState).message);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData(" ", null)]
    [InlineData("pool", "pool")] // the sub type's first active map
    public void StartMatch_Map_PlayedOnItOrOneFromThePool(string? given, string? played)
    {
        LogInEveryone();
        EventModel ev = CreatePending();
        ActivateEvent(ev.id, Admin, _events);
        string poolMap = _queue.MatchmakingQueueInfo.GameConfig.SubTypes
            .Single(st => st.LocalizedName == Deathmatch).GameMapConfigs.First(conf => conf.IsActive).Map;

        IResult result = StartMatch(ev.id, new StartMatchRequest { map = given == "pool" ? poolMap : given }, Admin, _events);

        Answered<EventModel>(result);
        Assert.Equal(played == "pool" ? poolMap : null, Assert.Single(_started).PreselectedMap);
    }

    [Fact]
    public void StartMatch_MapNotOfThePool_BadRequest()
    {
        LogInEveryone();
        EventModel ev = CreatePending();
        ActivateEvent(ev.id, Admin, _events);

        IResult result = StartMatch(ev.id, new StartMatchRequest { map = "NoSuchMap" }, Admin, _events);

        Refusal<BadRequest<EventErrorModel>>(result, MatchEventError.InvalidRequest);
        Assert.Empty(_started);
    }

    [Fact]
    public void StartMatch_PlayerOffline_ConflictNamingThem()
    {
        EventModel ev = CreatePending();
        ActivateEvent(ev.id, Admin, _events);

        IResult result = StartMatch(ev.id, null, Admin, _events);

        Assert.Contains(Handle(A[0]), Refusal<Conflict<EventErrorModel>>(result, MatchEventError.PlayerOffline).message);
    }

    // ---- Sub types ----

    [Fact]
    public void GetSubTypes_TheQueuesBaseSubTypes_WithTheirTeamsAndMaps()
    {
        List<EventSubTypeModel> subTypes = Answered<EventSubTypesResponse>(GetSubTypes(Admin, _events)).subTypes;

        EventSubTypeModel deathmatch = subTypes.Single(st => st.name == Deathmatch);
        Assert.Equal((4, 4), (deathmatch.teamACharacters, deathmatch.teamBCharacters));
        Assert.Equal([1, 2, 3, 4], deathmatch.charactersPerPlayer);
        GameSubType queued = _queue.MatchmakingQueueInfo.GameConfig.SubTypes.Single(st => st.LocalizedName == Deathmatch);
        Assert.Equal(
            queued.GameMapConfigs.Where(conf => conf.IsActive).Select(conf => conf.Map),
            deathmatch.maps.Select(map => map.name));
        Assert.All(deathmatch.maps, map => Assert.Equal(Maps.GetMapName.GetValueOrDefault(map.name, map.name), map.displayName));

        EventSubTypeModel allFour = subTypes.Single(st => st.name == AllFourCharacters);
        Assert.Equal((1, 1), (allFour.teamACharacters, allFour.teamBCharacters));
        Assert.Equal([1], allFour.charactersPerPlayer);

        Assert.DoesNotContain(subTypes, st => st.name.StartsWith("Asymmetric"));
    }

    // ---- Answers ----

    // Every refusal the manager has is answered: 400 for the request, 404 for the event, 409 for not now
    [Fact]
    public void Refused_EveryKind_Answered()
    {
        foreach (MatchEventError kind in Enum.GetValues<MatchEventError>().Where(kind => kind != MatchEventError.None))
        {
            int expected = kind switch
            {
                MatchEventError.InvalidRequest => StatusCodes.Status400BadRequest,
                MatchEventError.NotFound => StatusCodes.Status404NotFound,
                _ => StatusCodes.Status409Conflict,
            };

            IResult result = Refused(kind, "why");

            Assert.Equal(expected, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
            EventErrorModel body = Assert.IsType<EventErrorModel>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
            Assert.Equal(("why", kind.ToString()), (body.message, body.error));
        }
    }
}
