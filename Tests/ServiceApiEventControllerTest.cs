using System.Security.Claims;
using System.Text.Json;
using CentralServer.ApiServer;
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
using static CentralServer.ApiServer.ServiceApiEventController;
// The admin API's models, which the service API shares; its handlers have the same names as the service API's
using CreateEventRequest = CentralServer.ApiServer.MatchEventController.CreateEventRequest;
using EventModel = CentralServer.ApiServer.MatchEventController.EventModel;
using EventPlayerRequestModel = CentralServer.ApiServer.MatchEventController.EventPlayerRequestModel;
using EventsResponse = CentralServer.ApiServer.MatchEventController.EventsResponse;
using EventSubTypesResponse = CentralServer.ApiServer.MatchEventController.EventSubTypesResponse;
using StartMatchRequest = CentralServer.ApiServer.MatchEventController.StartMatchRequest;

namespace Tests;

/// <summary>
/// Tests for the service API's match event handlers, called directly with a <see cref="MatchEventManager"/> of the
/// test's own, as <see cref="MatchEventControllerTest"/> calls the admin's: whose events a token sees and runs, and what
/// it is answered. That the routes take the Events scope is <see cref="ServiceApiServerTest"/>'s.
/// </summary>
public class ServiceApiEventControllerTest : EvosTest
{
    private const string Deathmatch = "Deathmatch@SubTypes";
    private const string AllFourCharacters = "AllFourCharacters@SubTypes"; // one player a team

    private static readonly ClaimsPrincipal Site = Token("site id", "site");
    private static readonly ClaimsPrincipal Other = Token("other id", "other");

    private readonly long[] A = [TestIds.Next(), TestIds.Next(), TestIds.Next(), TestIds.Next()];
    private readonly long[] B = [TestIds.Next(), TestIds.Next(), TestIds.Next(), TestIds.Next()];

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly AccountDao _accounts = DB.CreateInMemory().AccountDao;
    private readonly FakeSessionRegistry _sessions = new();
    private readonly MatchEventManager _events;

    // The parameters of the matches started, oldest first
    private readonly List<MatchParameters> _started = [];

    public ServiceApiEventControllerTest(ITestOutputHelper output) : base(output)
    {
        foreach (long accountId in A.Concat(B))
        {
            _accounts.CreateAccount(TestAccountHelper.MakeAccount(accountId, $"svc{accountId}", 1500, 0, ""));
        }

        RecordingClientNotifier notifier = new();
        IGroupRegistry groups = new GroupManager(_sessions, notifier, _accounts, _time);
        MatchmakingQueue queue = new(GameType.PvP, true, new SubTypeCatalog(TestSubTypeFiles.Repository()),
            new IdleQueueHost(), groups,
            new FakeServerPool { Available = true }, new QueuePriorityManager(_time), notifier, _accounts,
            Mock.Of<MatchHistoryDao>(), _time);
        var matchmaking = new Mock<IMatchmakingManager>();
        matchmaking.Setup(m => m.GetQueue(GameType.PvP)).Returns(queue);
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

    // A request as a token with the Events scope makes it
    private static ClaimsPrincipal Token(string id, string name) => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.NameIdentifier, id),
        new Claim(ClaimTypes.Name, name),
        new Claim(ServiceApiAuthorization.ScopeClaim, nameof(ServiceScope.Events)),
    ], ServiceApiAuthenticationHandler.SchemeName));

    private static List<EventPlayerRequestModel> Team(params long[] accountIds) =>
        accountIds.Select(id => new EventPlayerRequestModel { accountId = id }).ToList();

    private EventModel CreateDeathmatch(ClaimsPrincipal token) =>
        Answered<EventModel>(CreateEvent(
            new CreateEventRequest { name = "service event", subType = Deathmatch, teamA = Team(A), teamB = Team(B) },
            token, _events));

    // One player a team, so that each test has players enough for several events
    private EventModel CreateOneOnOne(ClaimsPrincipal token, long a, long b) =>
        Answered<EventModel>(CreateEvent(
            new CreateEventRequest { name = $"{a} vs {b}", subType = AllFourCharacters, teamA = Team(a), teamB = Team(b) },
            token, _events));

    private Guid CreateAdminsEvent(long a, long b) =>
        _events.CreateEvent("admin's event", AllFourCharacters, [new EventPlayerRequest(a, [])],
            [new EventPlayerRequest(b, [])]).Status!.Id;

    private void LogInEveryone()
    {
        foreach (long accountId in A.Concat(B))
        {
            _sessions.StartSession(accountId);
        }
    }

    private static T Answered<T>(IResult result) => Assert.IsType<Ok<T>>(result).Value!;

    // The refusal and its kind
    private static ServiceApiErrorModel Refusal<TResult>(IResult result, MatchEventError kind)
        where TResult : IValueHttpResult<ServiceApiErrorModel>
    {
        ServiceApiErrorModel body = Assert.IsType<TResult>(result).Value!;
        Assert.Equal(kind.ToString(), body.error);
        return body;
    }

    // ---- Whose events ----

    [Fact]
    public void CreateEvent_TheCallingTokensEvent()
    {
        EventModel ev = CreateDeathmatch(Site);

        Assert.Equal("Pending", ev.state);
        Assert.Equal(("site id", "site"), (ev.owner!.id, ev.owner.name));
        Assert.Equal(new ServiceTokenOwner("site id", "site"), _events.GetStatus(ev.id)!.Owner);
        Assert.Equal([ev.id], Answered<EventsResponse>(ListEvents(Site, _events)).events.Select(e => e.id));
        Assert.Equal(ev.id, Answered<EventModel>(GetEvent(ev.id, Site, _events)).id);
    }

    [Fact]
    public void ListEvents_OnlyTheTokensOwn()
    {
        EventModel first = CreateOneOnOne(Site, A[0], B[0]);
        CreateOneOnOne(Other, A[1], B[1]);
        CreateAdminsEvent(A[2], B[2]);
        EventModel second = CreateOneOnOne(Site, A[3], B[3]);

        Assert.Equal([first.id, second.id], Answered<EventsResponse>(ListEvents(Site, _events)).events.Select(e => e.id));
        Assert.Equal(4, _events.GetEvents().Count);
    }

    // As if it did not exist: the token learns nothing of the others' events, and changes none
    [Fact]
    public void OthersEvents_NotFound_AndLeftAlone()
    {
        LogInEveryone();
        Guid others = CreateOneOnOne(Other, A[0], B[0]).id;
        Guid admins = CreateAdminsEvent(A[1], B[1]);
        Guid active = CreateOneOnOne(Other, A[2], B[2]).id;
        Assert.True(_events.ActivateEvent(active).Succeeded);

        foreach (Guid id in new[] { others, admins, active })
        {
            Refusal<NotFound<ServiceApiErrorModel>>(GetEvent(id, Site, _events), MatchEventError.NotFound);
            Refusal<NotFound<ServiceApiErrorModel>>(ActivateEvent(id, Site, _events), MatchEventError.NotFound);
            Refusal<NotFound<ServiceApiErrorModel>>(StartMatch(id, null, Site, _events), MatchEventError.NotFound);
            Refusal<NotFound<ServiceApiErrorModel>>(CompleteEvent(id, Site, _events), MatchEventError.NotFound);
            Refusal<NotFound<ServiceApiErrorModel>>(CancelEvent(id, Site, _events), MatchEventError.NotFound);
        }

        Assert.Empty(Answered<EventsResponse>(ListEvents(Site, _events)).events);
        Assert.Equal(MatchEventState.Pending, _events.GetStatus(others)!.State);
        Assert.Equal(MatchEventState.Pending, _events.GetStatus(admins)!.State);
        Assert.Equal(MatchEventState.Active, _events.GetStatus(active)!.State);
        Assert.Empty(_started);
    }

    [Fact]
    public void NoSuchEvent_NotFound()
    {
        Guid unknown = Guid.NewGuid();

        Assert.Contains(unknown.ToString(),
            Refusal<NotFound<ServiceApiErrorModel>>(GetEvent(unknown, Site, _events), MatchEventError.NotFound).message);
        Refusal<NotFound<ServiceApiErrorModel>>(ActivateEvent(unknown, Site, _events), MatchEventError.NotFound);
        Refusal<NotFound<ServiceApiErrorModel>>(StartMatch(unknown, null, Site, _events), MatchEventError.NotFound);
        Refusal<NotFound<ServiceApiErrorModel>>(CompleteEvent(unknown, Site, _events), MatchEventError.NotFound);
        Refusal<NotFound<ServiceApiErrorModel>>(CancelEvent(unknown, Site, _events), MatchEventError.NotFound);
    }

    // The scope's policy lets only a token through; without one, nothing is answered
    [Fact]
    public void NoToken_Unauthorized()
    {
        ClaimsPrincipal anonymous = new(new ClaimsIdentity());
        Guid id = CreateDeathmatch(Site).id;

        Assert.IsType<UnauthorizedHttpResult>(ListEvents(anonymous, _events));
        Assert.IsType<UnauthorizedHttpResult>(GetEvent(id, anonymous, _events));
        Assert.IsType<UnauthorizedHttpResult>(CreateEvent(
            new CreateEventRequest { name = "x", subType = Deathmatch, teamA = Team(A), teamB = Team(B) }, anonymous,
            _events));
        Assert.IsType<UnauthorizedHttpResult>(ActivateEvent(id, anonymous, _events));
        Assert.IsType<UnauthorizedHttpResult>(StartMatch(id, null, anonymous, _events));
        Assert.IsType<UnauthorizedHttpResult>(CompleteEvent(id, anonymous, _events));
        Assert.IsType<UnauthorizedHttpResult>(CancelEvent(id, anonymous, _events));
        Assert.Equal(MatchEventState.Pending, _events.GetStatus(id)!.State);
    }

    // ---- Running its own ----

    [Fact]
    public void OwnEvent_ActivatedStartedAndCancelled()
    {
        LogInEveryone();
        Guid id = CreateDeathmatch(Site).id;

        Assert.Equal("Active", Answered<EventModel>(ActivateEvent(id, Site, _events)).state);

        EventModel started = Answered<EventModel>(StartMatch(id, null, Site, _events));
        Assert.Equal("InProgress", started.state);
        Assert.Equal("InProgress", Assert.Single(started.matches).outcome);
        MatchParameters parameters = Assert.Single(_started);
        Assert.True(parameters.SkipEloUpdate);
        Assert.Null(parameters.PreselectedMap);

        EventModel cancelled = Answered<EventModel>(CancelEvent(id, Site, _events));
        Assert.Equal("Cancelled", cancelled.state);
        Assert.Equal("NoResult", Assert.Single(cancelled.matches).outcome);
        Assert.Equal("site id", cancelled.owner!.id);
    }

    [Fact]
    public void OwnEvent_StartedOnAMapOfThePool()
    {
        LogInEveryone();
        Guid id = CreateDeathmatch(Site).id;
        ActivateEvent(id, Site, _events);
        string map = Answered<EventSubTypesResponse>(GetSubTypes(_events)).subTypes
            .Single(st => st.name == Deathmatch).maps[0].name;

        Answered<EventModel>(StartMatch(id, new StartMatchRequest { map = map }, Site, _events));

        Assert.Equal(map, Assert.Single(_started).PreselectedMap);
    }

    [Fact]
    public void OwnEvent_Completed()
    {
        Guid id = CreateDeathmatch(Site).id;
        ActivateEvent(id, Site, _events);

        Assert.Equal("Completed", Answered<EventModel>(CompleteEvent(id, Site, _events)).state);
    }

    // ---- Answers ----

    // The admin API's answers, with the service API's body
    [Fact]
    public void Refusals_AsTheAdminApisWithTheServiceApisBody()
    {
        IResult unknownCharacter = CreateEvent(new CreateEventRequest
        {
            name = "service event",
            subType = Deathmatch,
            teamA = [new EventPlayerRequestModel { accountId = A[0], characters = ["archer"] }, ..Team(A[1], A[2], A[3])],
            teamB = Team(B),
        }, Site, _events);
        Assert.Contains("Unknown character archer",
            Refusal<BadRequest<ServiceApiErrorModel>>(unknownCharacter, MatchEventError.InvalidRequest).message);
        Refusal<BadRequest<ServiceApiErrorModel>>(CreateEvent(new CreateEventRequest(), Site, _events),
            MatchEventError.InvalidRequest);

        Guid id = CreateDeathmatch(Site).id;
        Assert.Contains("Pending",
            Refusal<Conflict<ServiceApiErrorModel>>(CompleteEvent(id, Site, _events), MatchEventError.WrongState).message);

        // In another token's event: busy, whoever's event it is
        IResult busy = CreateEvent(
            new CreateEventRequest { name = "second", subType = AllFourCharacters, teamA = Team(A[0]), teamB = Team(B[0]) },
            Other, _events);
        Refusal<Conflict<ServiceApiErrorModel>>(busy, MatchEventError.PlayerInAnotherEvent);

        ActivateEvent(id, Site, _events);
        Refusal<Conflict<ServiceApiErrorModel>>(StartMatch(id, null, Site, _events), MatchEventError.PlayerOffline);
        Refusal<BadRequest<ServiceApiErrorModel>>(
            StartMatch(id, new StartMatchRequest { map = "NoSuchMap" }, Site, _events), MatchEventError.InvalidRequest);
    }

    [Fact]
    public void GetSubTypes_AsTheAdminApis()
    {
        ClaimsPrincipal admin = new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "admin"),
            new Claim(ClaimTypes.NameIdentifier, "1"),
        ]));

        EventSubTypesResponse service = Answered<EventSubTypesResponse>(GetSubTypes(_events));

        Assert.Contains(service.subTypes, st => st.name == Deathmatch);
        Assert.Equal(
            JsonSerializer.Serialize(Answered<EventSubTypesResponse>(MatchEventController.GetSubTypes(admin, _events))),
            JsonSerializer.Serialize(service));
    }
}
