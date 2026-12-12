using System.Security.Claims;
using CentralServer.ApiServer;
using CentralServer.LobbyServer.Chat;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;
using static CentralServer.ApiServer.ServiceApiTournamentController;
// The admin API's models, which the service API shares; its handlers have the same names as the service API's
using TournamentModel = CentralServer.ApiServer.TournamentController.TournamentModel;
using TournamentRequest = CentralServer.ApiServer.TournamentController.TournamentRequest;
using TournamentsResponse = CentralServer.ApiServer.TournamentController.TournamentsResponse;

namespace Tests;

/// <summary>
/// Tests for the service API's tournament handlers, called directly with a <see cref="TournamentManager"/> of the
/// test's own over in-memory DAOs, as <see cref="TournamentControllerTest"/> calls the admin's: whose tournament a
/// token sees and changes, and what it is answered. Two tokens with webhooks are stored, and one without. That the
/// routes take the Tournament scope is <see cref="ServiceApiServerTest"/>'s.
/// </summary>
public class ServiceApiTournamentControllerTest : EvosTest
{
    private const long AdminId = 7;

    private static readonly ClaimsPrincipal Site = Token("site id", "site");
    private static readonly ClaimsPrincipal Other = Token("other id", "other");
    private static readonly ClaimsPrincipal NoHook = Token("no hook id", "no hook");

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly AccountDao _accounts;
    private readonly TournamentManager _tournaments;

    public ServiceApiTournamentControllerTest(ITestOutputHelper output) : base(output)
    {
        DB db = DB.CreateInMemory();
        _accounts = db.AccountDao;
        foreach ((ClaimsPrincipal token, string? webhookUrl) in new[]
                 {
                     (Site, "https://site.example/webhook"), (Other, "https://other.example/webhook"), (NoHook, null),
                 })
        {
            db.ServiceTokenDao.Insert(new ServiceTokenDao.ServiceToken
            {
                Id = token.FindFirstValue(ClaimTypes.NameIdentifier)!,
                Name = token.FindFirstValue(ClaimTypes.Name)!,
                Secret = "secret",
                Scopes = [ServiceScope.Tournament],
                Renewable = false,
                LifetimeDays = 30,
                CreatedAt = Now,
                CreatedByAccountId = AdminId,
                ExpiresAt = Now.AddDays(30),
                WebhookUrl = webhookUrl,
                WebhookSalt = webhookUrl is null ? null : "salt",
            });
        }
        _tournaments = new TournamentManager(db.MiscDao, db.ServiceTokenDao, _time);
    }

    // A request as a token with the Tournament scope makes it
    private static ClaimsPrincipal Token(string id, string name) => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.NameIdentifier, id),
        new Claim(ClaimTypes.Name, name),
        new Claim(ServiceApiAuthorization.ScopeClaim, nameof(ServiceScope.Tournament)),
    ], ServiceApiAuthenticationHandler.SchemeName));

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private IResult Create(ClaimsPrincipal token, string? name = "Spring Cup") =>
        CreateTournament(new TournamentRequest { name = name }, token, _tournaments, _accounts);

    private TournamentModel CreateSites() => Answered<TournamentModel>(Create(Site));

    private List<TournamentModel> List(ClaimsPrincipal token) =>
        Answered<TournamentsResponse>(ListTournaments(token, _tournaments, _accounts)).tournaments;

    private IResult Get(Guid id, ClaimsPrincipal token) => GetTournament(id, token, _tournaments, _accounts);

    private IResult Rename(Guid id, ClaimsPrincipal token, string? name = "Summer Cup") =>
        RenameTournament(id, new TournamentRequest { name = name }, token, _tournaments, _accounts);

    private IResult End(Guid id, ClaimsPrincipal token) => EndTournament(id, token, _tournaments, _accounts);

    private static T Answered<T>(IResult result) => Assert.IsType<Ok<T>>(result).Value!;

    // The refusal and its kind, as the admin API answers it, with the service API's body
    private static ServiceApiErrorModel Refusal<TResult>(IResult result, TournamentError kind)
        where TResult : IValueHttpResult<ServiceApiErrorModel>
    {
        ServiceApiErrorModel body = Assert.IsType<TResult>(result).Value!;
        Assert.Equal(kind.ToString(), body.error);
        Assert.NotNull(body.message);
        return body;
    }

    [Fact]
    public void Create_TheTokensTournament()
    {
        TournamentModel tournament = Answered<TournamentModel>(Create(Site, " Spring Cup "));

        Assert.Equal("Spring Cup", tournament.name);
        Assert.Equal(Now, tournament.createdAt);
        Assert.Equal(("site id", "site"), (tournament.owner!.id, tournament.owner.name));
        Assert.Null(tournament.createdByAccountId);
        Assert.Null(tournament.createdByHandle);
        Assert.Equivalent(tournament, Assert.Single(List(Site)), strict: true);
        Assert.Equivalent(tournament, Answered<TournamentModel>(Get(tournament.id, Site)), strict: true);
        Assert.Equal(new ServiceTokenOwner("site id", "site"), _tournaments.Get()!.Owner);
    }

    [Fact]
    public void Create_Refused()
    {
        Refusal<BadRequest<ServiceApiErrorModel>>(Create(Site, " "), TournamentError.InvalidRequest);
        Refusal<BadRequest<ServiceApiErrorModel>>(
            Create(Site, new string('a', TournamentManager.MaxNameLength + 1)), TournamentError.InvalidRequest);
        Refusal<Conflict<ServiceApiErrorModel>>(Create(NoHook), TournamentError.NoWebhook);
        Assert.Null(_tournaments.Get());
    }

    // Whoever created the one there is, which the token does not see
    [Fact]
    public void Create_WhileATournamentExists_Conflict()
    {
        _tournaments.Create("Admin Cup", AdminId);

        Refusal<Conflict<ServiceApiErrorModel>>(Create(Site), TournamentError.TournamentExists);
        Assert.Empty(List(Site));

        _tournaments.End(_tournaments.Get()!.Id);
        CreateSites();
        Refusal<Conflict<ServiceApiErrorModel>>(Create(Other), TournamentError.TournamentExists);
        Refusal<Conflict<ServiceApiErrorModel>>(Create(Site), TournamentError.TournamentExists);
    }

    [Fact]
    public void List_NoneYet()
    {
        Assert.Empty(List(Site));
    }

    [Fact]
    public void Rename_TheTokensOwn()
    {
        TournamentModel created = CreateSites();

        TournamentModel renamed = Answered<TournamentModel>(Rename(created.id, Site, " Summer Cup "));

        Assert.Equal("Summer Cup", renamed.name);
        Assert.Equal((created.id, created.createdAt), (renamed.id, renamed.createdAt));
        Assert.Equal("Summer Cup", _tournaments.Get()!.Name);
        Refusal<BadRequest<ServiceApiErrorModel>>(Rename(created.id, Site, ""), TournamentError.InvalidRequest);
    }

    [Fact]
    public void End_TheTokensOwn()
    {
        TournamentModel created = CreateSites();

        TournamentModel ended = Answered<TournamentModel>(End(created.id, Site));

        Assert.Equivalent(created, ended, strict: true);
        Assert.Null(_tournaments.Get());
        Assert.Empty(List(Site));
        Refusal<NotFound<ServiceApiErrorModel>>(End(created.id, Site), TournamentError.NotFound);
    }

    // As if it did not exist: not listed, a 404 to read, rename or end, and left as it is
    [Fact]
    public void AnotherTokensOrAnAdminsTournament_NotFound()
    {
        TournamentModel sites = CreateSites();
        AssertNotTheTokens(sites.id, Other);
        Assert.Equal("Spring Cup", _tournaments.Get()!.Name);

        _tournaments.End(sites.id);
        Tournament admins = _tournaments.Create("Admin Cup", AdminId).Tournament!;
        AssertNotTheTokens(admins.Id, Site);
        Assert.Equal(admins, _tournaments.Get());
    }

    private void AssertNotTheTokens(Guid id, ClaimsPrincipal token)
    {
        Assert.Empty(List(token));
        Refusal<NotFound<ServiceApiErrorModel>>(Get(id, token), TournamentError.NotFound);
        Refusal<NotFound<ServiceApiErrorModel>>(Rename(id, token), TournamentError.NotFound);
        Refusal<NotFound<ServiceApiErrorModel>>(End(id, token), TournamentError.NotFound);
    }

    [Fact]
    public void NoSuchTournament_NotFound()
    {
        CreateSites();

        Refusal<NotFound<ServiceApiErrorModel>>(Get(Guid.NewGuid(), Site), TournamentError.NotFound);
        Refusal<NotFound<ServiceApiErrorModel>>(Rename(Guid.NewGuid(), Site), TournamentError.NotFound);
        Refusal<NotFound<ServiceApiErrorModel>>(End(Guid.NewGuid(), Site), TournamentError.NotFound);
    }

    [Fact]
    public void NoTokensIdentity_Unauthorized()
    {
        TournamentModel tournament = CreateSites();
        ClaimsPrincipal anonymous = new(new ClaimsIdentity());
        TournamentRequest request = new() { name = "Summer Cup" };

        Assert.IsType<UnauthorizedHttpResult>(ListTournaments(anonymous, _tournaments, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(GetTournament(tournament.id, anonymous, _tournaments, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(CreateTournament(request, anonymous, _tournaments, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(
            RenameTournament(tournament.id, request, anonymous, _tournaments, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(EndTournament(tournament.id, anonymous, _tournaments, _accounts));
        Assert.Equal("Spring Cup", _tournaments.Get()!.Name);
    }
}
