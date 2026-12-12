using System.Security.Claims;
using System.Text.Json;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Chat;
using CentralServer.LobbyServer.Group;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;
using static CentralServer.ApiServer.MapPickBanController;

namespace Tests;

/// <summary>
/// Tests for the admin API's map pick/ban handlers, called directly with a <see cref="MapPickBanManager"/> of the
/// test's own, whose captains are online. What the manager does is <see cref="MapPickBanManagerTest"/>'s; these test
/// what the API takes and answers.
/// </summary>
public class MapPickBanControllerTest : EvosTest
{
    private const string Bot = "Maps";

    private static readonly long AdminId = TestIds.Next();
    private static readonly ClaimsPrincipal Admin = new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.Name, "admin"),
        new Claim(ClaimTypes.NameIdentifier, AdminId.ToString()),
    ]));

    private readonly long A = TestIds.Next();
    private readonly long B = TestIds.Next();

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly AccountDao _accounts = DB.CreateInMemory().AccountDao;
    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingChatBotPlatform _chat = new();
    private readonly MapPickBanManager _pickBans;

    public MapPickBanControllerTest(ITestOutputHelper output) : base(output)
    {
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(AdminId, "admin", 1500, 0, ""));
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(A, "alpha", 1500, 0, ""));
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(B, "bravo", 1500, 0, ""));
        RecordingClientNotifier notifier = new();
        _pickBans = new MapPickBanManager(
            _accounts, _sessions, new GroupManager(_sessions, notifier, _accounts, _time), notifier, _chat, _time);
        _sessions.StartSession(A);
        _sessions.StartSession(B);
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private IResult Start(StartMapPickBanRequest request) => StartSession(request, Admin, _pickBans, _accounts);

    private StartMapPickBanRequest Request(int pickCount = 3) =>
        new() { captainAAccountId = A, captainBAccountId = B, pickCount = pickCount };

    private MapPickBanModel StartThree() => Answered<MapPickBanModel>(Start(Request()));

    private MapPickBansResponse List() => Answered<MapPickBansResponse>(GetSessions(Admin, _pickBans, _accounts));

    private IResult Get(Guid id) => GetSession(id, Admin, _pickBans, _accounts);

    private IResult Abort(Guid id) => AbortSession(id, Admin, _pickBans, _accounts);

    private static T Answered<T>(IResult result) => Assert.IsType<Ok<T>>(result).Value!;

    // The refusal and its kind
    private static MapPickBanErrorModel Refusal<TResult>(IResult result, MapPickBanError kind)
        where TResult : IValueHttpResult<MapPickBanErrorModel>
    {
        MapPickBanErrorModel body = Assert.IsType<TResult>(result).Value!;
        Assert.Equal(kind.ToString(), body.error);
        return body;
    }

    [Fact]
    public void GetSessions_NoneYet()
    {
        Assert.Empty(List().sessions);
    }

    [Fact]
    public void GetSettings_OfANewSession()
    {
        MapPickBanSettingsResponse settings = Answered<MapPickBanSettingsResponse>(GetSettings(Admin));

        Assert.Equal([1, 3, 5], settings.pickCounts);
        Assert.Equal(7, settings.poolSize);
        Assert.Equal(MapPickBanManager.DefaultPool, settings.defaultPool);
        Assert.Equal(8, settings.maps.Count);
        Assert.Contains(settings.maps, map => map.name == "Casino01_Deathmatch" && map.displayName == "Hexcelence");
        Assert.All(settings.defaultPool, name => Assert.Contains(settings.maps, map => map.name == name));
        Assert.Equal(120, settings.defaultStepTimeSeconds);
        Assert.Equal(30, settings.minStepTimeSeconds);
        Assert.Equal(600, settings.maxStepTimeSeconds);
    }

    [Fact]
    public void StartSession_TheSession()
    {
        MapPickBanModel session = StartThree();

        Assert.NotEqual(Guid.Empty, session.id);
        Assert.Equal((A, $"alpha#{A}"), (session.captainAAccountId, session.captainAHandle));
        Assert.Equal((B, $"bravo#{B}"), (session.captainBAccountId, session.captainBHandle));
        Assert.Equal(3, session.pickCount);
        Assert.Equal(MapPickBanManager.DefaultPool, session.pool.Select(map => map.name));
        Assert.Equal("Flyway Freighter", session.pool[0].displayName);
        Assert.Equal(120, session.stepTimeSeconds);
        Assert.Equal((AdminId, $"admin#{AdminId}"), (session.startedByAccountId, session.startedByHandle));
        Assert.Null(session.owner);
        Assert.Equal(Now, session.startedAt);
        Assert.Equal(MapPickBanState.InProgress, session.state);
        Assert.Empty(session.choices);
        Assert.Equal(6, session.totalSteps);
        Assert.Equal(A, session.currentCaptainAccountId);
        Assert.Equal(MapPickBanAction.Ban, session.currentAction);
        Assert.Equal(Now.AddMinutes(2), session.stepDeadline);
        Assert.Empty(session.result);
        Assert.Null(session.finishedAt);

        Assert.Equivalent(session, Assert.Single(List().sessions), strict: true);
        Assert.Equivalent(session, Answered<MapPickBanModel>(Get(session.id)), strict: true);
        Assert.True(_chat.Answers(Bot, A, "?"));
    }

    // An admin sees a service's session with its token, and aborts it as any other
    [Fact]
    public void ServicesSession_ShownWithItsToken()
    {
        Guid id = _pickBans.Start(A, B, 3, null, null, new ServiceTokenOwner("token id", "site")).Session!.Id;

        MapPickBanModel listed = Assert.Single(List().sessions);
        Assert.Null(listed.startedByAccountId);
        Assert.Null(listed.startedByHandle);
        Assert.Equal(("token id", "site"), (listed.owner!.id, listed.owner.name));
        Assert.Equivalent(listed, Answered<MapPickBanModel>(Get(id)), strict: true);
        Assert.Equal(MapPickBanState.Aborted, Answered<MapPickBanModel>(Abort(id)).state);
    }

    [Fact]
    public void StartSession_TakesThePoolAndTheStepTimeInSeconds()
    {
        List<string> maps = MapPickBanManager.DefaultPool.Reverse().ToList();

        MapPickBanModel session = Answered<MapPickBanModel>(Start(new StartMapPickBanRequest
        {
            captainAAccountId = A, captainBAccountId = B, pickCount = 1, maps = maps, stepTimeSeconds = 45,
        }));

        Assert.Equal(maps, session.pool.Select(map => map.name));
        Assert.Equal(45, session.stepTimeSeconds);
        Assert.Equal(Now.AddSeconds(45), session.stepDeadline);
    }

    [Fact]
    public void StartSession_AWrongRequestOrAnUnknownPlayer_BadRequest()
    {
        Refusal<BadRequest<MapPickBanErrorModel>>(Start(Request(2)), MapPickBanError.InvalidRequest);
        Refusal<BadRequest<MapPickBanErrorModel>>(
            Start(new StartMapPickBanRequest { captainAAccountId = A, captainBAccountId = B, pickCount = 3, maps = [] }),
            MapPickBanError.InvalidRequest);
        Refusal<BadRequest<MapPickBanErrorModel>>(
            Start(new StartMapPickBanRequest
                { captainAAccountId = A, captainBAccountId = B, pickCount = 3, stepTimeSeconds = 0 }),
            MapPickBanError.InvalidRequest);
        MapPickBanErrorModel unknown = Refusal<BadRequest<MapPickBanErrorModel>>(
            Start(new StartMapPickBanRequest { captainAAccountId = A, captainBAccountId = 1, pickCount = 3 }),
            MapPickBanError.UnknownPlayer);

        Assert.Equal("No player 1", unknown.message);
        Assert.Empty(List().sessions);
    }

    [Fact]
    public void StartSession_AnOfflineOrBusyCaptain_Conflict()
    {
        long offline = TestIds.Next();
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(offline, "charlie", 1500, 0, ""));

        MapPickBanErrorModel refusal = Refusal<Conflict<MapPickBanErrorModel>>(
            Start(new StartMapPickBanRequest { captainAAccountId = offline, captainBAccountId = A, pickCount = 3 }),
            MapPickBanError.CaptainOffline);
        StartThree();
        Refusal<Conflict<MapPickBanErrorModel>>(Start(Request()), MapPickBanError.CaptainBusy);

        Assert.Equal($"charlie#{offline} is not online", refusal.message);
        Assert.Single(List().sessions);
    }

    [Fact]
    public void GetSession_TheChoicesAndTheResult()
    {
        MapPickBanModel started = StartThree();
        foreach (long captain in new[] { A, B, A, B, A })
        {
            _chat.WhisperToBot(captain, Bot, "1");
        }
        _time.Advance(TimeSpan.FromMinutes(2));
        _pickBans.ProcessDue();

        MapPickBanModel session = Answered<MapPickBanModel>(Get(started.id));

        Assert.Equal(MapPickBanState.Completed, session.state);
        Assert.Equal(6, session.choices.Count);
        Assert.Equal(
            [MapPickBanAction.Ban, MapPickBanAction.Ban, MapPickBanAction.Pick, MapPickBanAction.Pick,
                MapPickBanAction.Ban, MapPickBanAction.Ban],
            session.choices.Select(choice => choice.action));
        Assert.Equal([A, B, A, B, A, B], session.choices.Select(choice => choice.captainAccountId));
        Assert.Equal(("Casino01_Deathmatch", "Hexcelence"), (session.choices[1].map.name, session.choices[1].map.displayName));
        Assert.Equal([false, false, false, false, false, true], session.choices.Select(choice => choice.random));
        Assert.Equal(Now, session.choices[^1].at);
        Assert.Null(session.currentCaptainAccountId);
        Assert.Null(session.currentAction);
        Assert.Null(session.stepDeadline);
        Assert.Equal(3, session.result.Count);
        Assert.Equal(session.choices[2].map.name, session.result[0].name);
        Assert.Equal(Now, session.finishedAt);
    }

    [Fact]
    public void GetSession_NoSuchSession_NotFound()
    {
        Refusal<NotFound<MapPickBanErrorModel>>(Get(Guid.NewGuid()), MapPickBanError.NotFound);
    }

    [Fact]
    public void AbortSession_TheSessionAborted()
    {
        MapPickBanModel started = StartThree();
        _time.Advance(TimeSpan.FromSeconds(10));

        MapPickBanModel aborted = Answered<MapPickBanModel>(Abort(started.id));

        Assert.Equal(started.id, aborted.id);
        Assert.Equal(MapPickBanState.Aborted, aborted.state);
        Assert.Equal(Now, aborted.finishedAt);
        Assert.Null(aborted.currentCaptainAccountId);
        Assert.Empty(aborted.result);
        Assert.Equivalent(aborted, Answered<MapPickBanModel>(Get(started.id)), strict: true);
        Assert.False(_chat.Answers(Bot, A, "?"));
    }

    [Fact]
    public void AbortSession_Twice_Conflict()
    {
        MapPickBanModel started = StartThree();
        Abort(started.id);

        Refusal<Conflict<MapPickBanErrorModel>>(Abort(started.id), MapPickBanError.NotInProgress);
    }

    [Fact]
    public void AbortSession_NoSuchSession_NotFound()
    {
        Refusal<NotFound<MapPickBanErrorModel>>(Abort(Guid.NewGuid()), MapPickBanError.NotFound);
    }

    [Fact]
    public void MapPickBanModel_EnumsAreSentByName()
    {
        MapPickBanModel started = StartThree();
        _chat.WhisperToBot(A, Bot, "1");
        MapPickBanModel session = Answered<MapPickBanModel>(Get(started.id));
        MapPickBanModel aborted = Answered<MapPickBanModel>(Abort(started.id));

        string json = JsonSerializer.Serialize(session, JsonSerializerOptions.Web);
        string abortedJson = JsonSerializer.Serialize(aborted, JsonSerializerOptions.Web);

        Assert.Contains("\"state\":\"InProgress\"", json);
        Assert.Contains("\"currentAction\":\"Ban\"", json);
        Assert.Contains("\"action\":\"Ban\"", json);
        Assert.Contains("\"state\":\"Aborted\"", abortedJson);
        Assert.Contains("\"currentAction\":null", abortedJson);
    }

    // A day after it finished, a session is gone
    [Fact]
    public void FinishedSession_GoneAfterADay()
    {
        MapPickBanModel started = StartThree();
        Abort(started.id);

        _time.Advance(MapPickBanManager.FinishedLifetime + TimeSpan.FromSeconds(1));

        Assert.Empty(List().sessions);
        Refusal<NotFound<MapPickBanErrorModel>>(Get(started.id), MapPickBanError.NotFound);
        Refusal<NotFound<MapPickBanErrorModel>>(Abort(started.id), MapPickBanError.NotFound);
    }

    [Fact]
    public void NotAnAdmin_Unauthorized()
    {
        ClaimsPrincipal anonymous = new(new ClaimsIdentity());
        MapPickBanModel started = StartThree();

        Assert.IsType<UnauthorizedHttpResult>(GetSessions(anonymous, _pickBans, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(GetSettings(anonymous));
        Assert.IsType<UnauthorizedHttpResult>(GetSession(started.id, anonymous, _pickBans, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(StartSession(Request(), anonymous, _pickBans, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(AbortSession(started.id, anonymous, _pickBans, _accounts));

        Assert.Equal(MapPickBanState.InProgress, Assert.Single(List().sessions).state);
    }
}
