using System.Security.Claims;
using CentralServer.ApiServer;
using CentralServer.LobbyServer.Chat;
using CentralServer.LobbyServer.Group;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;
using static CentralServer.ApiServer.ServiceApiMapPickBanController;
// The admin API's models, which the service API shares; its handlers have the same names as the service API's
using MapPickBanModel = CentralServer.ApiServer.MapPickBanController.MapPickBanModel;
using MapPickBansResponse = CentralServer.ApiServer.MapPickBanController.MapPickBansResponse;
using MapPickBanSettingsResponse = CentralServer.ApiServer.MapPickBanController.MapPickBanSettingsResponse;
using StartMapPickBanRequest = CentralServer.ApiServer.MapPickBanController.StartMapPickBanRequest;

namespace Tests;

/// <summary>
/// Tests for the service API's map pick/ban handlers, called directly with a <see cref="MapPickBanManager"/> of the
/// test's own, as <see cref="MapPickBanControllerTest"/> calls the admin's: whose sessions a token sees and aborts, and
/// what it is answered. That the routes take the MapPickBan scope is <see cref="ServiceApiServerTest"/>'s.
/// </summary>
public class ServiceApiMapPickBanControllerTest : EvosTest
{
    private const string Bot = "Maps";

    private static readonly ClaimsPrincipal Site = Token("site id", "site");
    private static readonly ClaimsPrincipal Other = Token("other id", "other");
    private static readonly long AdminId = TestIds.Next();

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly AccountDao _accounts = DB.CreateInMemory().AccountDao;
    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingChatBotPlatform _chat = new();
    private readonly MapPickBanManager _pickBans;

    public ServiceApiMapPickBanControllerTest(ITestOutputHelper output) : base(output)
    {
        RecordingClientNotifier notifier = new();
        _pickBans = new MapPickBanManager(
            _accounts, _sessions, new GroupManager(_sessions, notifier, _accounts, _time), notifier, _chat, _time);
    }

    // A request as a token with the MapPickBan scope makes it
    private static ClaimsPrincipal Token(string id, string name) => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.NameIdentifier, id),
        new Claim(ClaimTypes.Name, name),
        new Claim(ServiceApiAuthorization.ScopeClaim, nameof(ServiceScope.MapPickBan)),
    ], ServiceApiAuthenticationHandler.SchemeName));

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    // A new player, online unless told otherwise
    private long Player(bool online = true)
    {
        long accountId = TestIds.Next();
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(accountId, $"captain{accountId}", 1500, 0, ""));
        if (online)
        {
            _sessions.StartSession(accountId);
        }
        return accountId;
    }

    private static StartMapPickBanRequest Request(long captainA, long captainB, int pickCount = 3) =>
        new() { captainAAccountId = captainA, captainBAccountId = captainB, pickCount = pickCount };

    private IResult Start(ClaimsPrincipal token, StartMapPickBanRequest request) =>
        StartSession(request, token, _pickBans, _accounts);

    // A session of two new captains
    private MapPickBanModel StartNew(ClaimsPrincipal token) =>
        Answered<MapPickBanModel>(Start(token, Request(Player(), Player())));

    private Guid StartAdmins() => _pickBans.Start(Player(), Player(), 3, null, null, AdminId).Session!.Id;

    private List<Guid> List(ClaimsPrincipal token) =>
        Answered<MapPickBansResponse>(ListSessions(token, _pickBans, _accounts)).sessions.Select(s => s.id).ToList();

    private IResult Get(Guid id, ClaimsPrincipal token) => GetSession(id, token, _pickBans, _accounts);

    private IResult Abort(Guid id, ClaimsPrincipal token) => AbortSession(id, token, _pickBans, _accounts);

    private static T Answered<T>(IResult result) => Assert.IsType<Ok<T>>(result).Value!;

    // The refusal and its kind
    private static ServiceApiErrorModel Refusal<TResult>(IResult result, MapPickBanError kind)
        where TResult : IValueHttpResult<ServiceApiErrorModel>
    {
        ServiceApiErrorModel body = Assert.IsType<TResult>(result).Value!;
        Assert.Equal(kind.ToString(), body.error);
        return body;
    }

    // ---- Whose sessions ----

    [Fact]
    public void StartSession_TheCallingTokensSession()
    {
        long a = Player();
        long b = Player();
        string[] maps = MapPickBanManager.DefaultPool.Reverse().ToArray();
        StartMapPickBanRequest request = Request(a, b, 5);
        request.maps = maps.ToList();
        request.stepTimeSeconds = 90;

        MapPickBanModel session = Answered<MapPickBanModel>(Start(Site, request));

        Assert.Equal((a, $"captain{a}#{a}"), (session.captainAAccountId, session.captainAHandle));
        Assert.Equal(b, session.captainBAccountId);
        Assert.Equal(5, session.pickCount);
        Assert.Equal(maps, session.pool.Select(map => map.name));
        Assert.Equal(90, session.stepTimeSeconds);
        Assert.Null(session.startedByAccountId);
        Assert.Null(session.startedByHandle);
        Assert.Equal(("site id", "site"), (session.owner!.id, session.owner.name));
        Assert.Equal(Now, session.startedAt);
        Assert.Equal(MapPickBanState.InProgress, session.state);
        Assert.Equal(a, session.currentCaptainAccountId);
        Assert.Equal(Now.AddSeconds(90), session.stepDeadline);
        Assert.Equal([session.id], List(Site));
        Assert.Equivalent(session, Answered<MapPickBanModel>(Get(session.id, Site)), strict: true);
        // Run as an admin's is
        Assert.Equal(a, Assert.Single(_chat.Whispers).AccountId);
        Assert.True(_chat.Answers(Bot, b, "?"));
    }

    [Fact]
    public void ListSessions_OnlyTheTokensOwn_NewestFirst()
    {
        MapPickBanModel first = StartNew(Site);
        _time.Advance(TimeSpan.FromSeconds(1));
        StartNew(Other);
        StartAdmins();
        _time.Advance(TimeSpan.FromSeconds(1));
        MapPickBanModel second = StartNew(Site);

        Assert.Equal([second.id, first.id], List(Site));
        Assert.Equal(4, _pickBans.GetSessions().Count);
    }

    // As if it did not exist: the token learns nothing of the others' sessions, and aborts none
    [Fact]
    public void OthersSessions_NotFound_AndLeftAlone()
    {
        Guid others = StartNew(Other).id;
        Guid admins = StartAdmins();

        foreach (Guid id in new[] { others, admins })
        {
            Refusal<NotFound<ServiceApiErrorModel>>(Get(id, Site), MapPickBanError.NotFound);
            Refusal<NotFound<ServiceApiErrorModel>>(Abort(id, Site), MapPickBanError.NotFound);
            Assert.Equal(MapPickBanState.InProgress, _pickBans.GetSession(id)!.State);
        }
        Assert.Empty(List(Site));
    }

    [Fact]
    public void NoSuchSession_NotFound()
    {
        Guid unknown = Guid.NewGuid();

        Assert.Equal($"No map pick/ban session {unknown}",
            Refusal<NotFound<ServiceApiErrorModel>>(Get(unknown, Site), MapPickBanError.NotFound).message);
        Refusal<NotFound<ServiceApiErrorModel>>(Abort(unknown, Site), MapPickBanError.NotFound);
    }

    [Fact]
    public void NoTokensIdentity_Unauthorized()
    {
        ClaimsPrincipal anonymous = new(new ClaimsIdentity());
        Guid id = StartNew(Site).id;

        Assert.IsType<UnauthorizedHttpResult>(ListSessions(anonymous, _pickBans, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(GetSettings(anonymous));
        Assert.IsType<UnauthorizedHttpResult>(Get(id, anonymous));
        Assert.IsType<UnauthorizedHttpResult>(Start(anonymous, Request(Player(), Player())));
        Assert.IsType<UnauthorizedHttpResult>(Abort(id, anonymous));
        Assert.Single(_pickBans.GetSessions());
    }

    // ---- What a token is answered ----

    [Fact]
    public void AbortSession_TheTokensOwn()
    {
        MapPickBanModel started = StartNew(Site);

        MapPickBanModel aborted = Answered<MapPickBanModel>(Abort(started.id, Site));

        Assert.Equal(MapPickBanState.Aborted, aborted.state);
        Assert.Equal(Now, aborted.finishedAt);
        Assert.Null(aborted.currentCaptainAccountId);
        Assert.Equivalent(aborted, Answered<MapPickBanModel>(Get(started.id, Site)), strict: true);
        Refusal<Conflict<ServiceApiErrorModel>>(Abort(started.id, Site), MapPickBanError.NotInProgress);
    }

    // As the admin API answers them, with the service API's body
    [Fact]
    public void StartSession_Refusals_AsTheAdminApiAnswersThem()
    {
        long a = Player();
        long b = Player();
        long busy = Player();
        long unknown = TestIds.Next();
        _pickBans.Start(busy, Player(), 3, null, null, AdminId);

        Refusal<BadRequest<ServiceApiErrorModel>>(Start(Site, Request(a, b, 2)), MapPickBanError.InvalidRequest);
        Assert.Equal($"No player {unknown}",
            Refusal<BadRequest<ServiceApiErrorModel>>(Start(Site, Request(a, unknown)), MapPickBanError.UnknownPlayer)
                .message);
        Refusal<Conflict<ServiceApiErrorModel>>(
            Start(Site, Request(a, Player(online: false))), MapPickBanError.CaptainOffline);
        // A captain in another session, an admin's here
        Refusal<Conflict<ServiceApiErrorModel>>(Start(Site, Request(a, busy)), MapPickBanError.CaptainBusy);
        Assert.Empty(List(Site));
    }

    [Fact]
    public void GetSettings_AsTheAdminApi()
    {
        MapPickBanSettingsResponse settings = Answered<MapPickBanSettingsResponse>(GetSettings(Site));

        Assert.Equivalent(MapPickBanController.Settings(), settings, strict: true);
        Assert.Equal(MapPickBanManager.DefaultPool, settings.defaultPool);
    }

    [Fact]
    public void FinishedSession_ShownForADay()
    {
        Guid id = StartNew(Site).id;
        Abort(id, Site);

        _time.Advance(MapPickBanManager.FinishedLifetime);
        Assert.Equal(MapPickBanState.Aborted, Answered<MapPickBanModel>(Get(id, Site)).state);
        _time.Advance(TimeSpan.FromSeconds(1));

        Refusal<NotFound<ServiceApiErrorModel>>(Get(id, Site), MapPickBanError.NotFound);
        Assert.Empty(List(Site));
    }
}
