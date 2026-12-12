using System.Security.Claims;
using CentralServer.LobbyServer.Chat;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;
using static CentralServer.ApiServer.TournamentController;

namespace Tests;

/// <summary>
/// Tests for the admin API's tournament handlers, called directly with a <see cref="TournamentManager"/> of the test's
/// own over in-memory DAOs. What the manager does is <see cref="TournamentManagerTest"/>'s; these test what the API
/// takes and answers. A service token with a webhook is stored, so that the test can make a service's tournament.
/// </summary>
public class TournamentControllerTest : EvosTest
{
    private static readonly long AdminId = TestIds.Next();
    private static readonly ClaimsPrincipal Admin = new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.Name, "admin"),
        new Claim(ClaimTypes.NameIdentifier, AdminId.ToString()),
    ]));
    private static readonly ServiceTokenOwner Bracket = new("bracket id", "Bracket");

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly AccountDao _accounts;
    private readonly TournamentManager _tournaments;

    public TournamentControllerTest(ITestOutputHelper output) : base(output)
    {
        DB db = DB.CreateInMemory();
        _accounts = db.AccountDao;
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(AdminId, "admin", 1500, 0, ""));
        db.ServiceTokenDao.Insert(new ServiceTokenDao.ServiceToken
        {
            Id = Bracket.Id,
            Name = Bracket.Name,
            Secret = "secret",
            Scopes = [ServiceScope.Players],
            Renewable = false,
            LifetimeDays = 30,
            CreatedAt = Now,
            CreatedByAccountId = AdminId,
            ExpiresAt = Now.AddDays(30),
            WebhookUrl = "https://bracket.example/webhook",
            WebhookSalt = "salt",
        });
        _tournaments = new TournamentManager(db.MiscDao, db.ServiceTokenDao, _time);
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private IResult Create(string? name) =>
        CreateTournament(new TournamentRequest { name = name }, Admin, _tournaments, _accounts);

    private TournamentModel CreateSpringCup() => Answered<TournamentModel>(Create("Spring Cup"));

    // As a service creates one on the service API
    private Tournament CreateServices()
    {
        TournamentResult result = _tournaments.Create("Spring Cup", Bracket);
        Assert.True(result.Succeeded, result.Message);
        return result.Tournament!;
    }

    private List<TournamentModel> List() =>
        Answered<TournamentsResponse>(GetTournaments(Admin, _tournaments, _accounts)).tournaments;

    private IResult Get(Guid id) => GetTournament(id, Admin, _tournaments, _accounts);

    private IResult Rename(Guid id, string? name) =>
        RenameTournament(id, new TournamentRequest { name = name }, Admin, _tournaments, _accounts);

    private IResult End(Guid id) => EndTournament(id, Admin, _tournaments, _accounts);

    private static T Answered<T>(IResult result) => Assert.IsType<Ok<T>>(result).Value!;

    // The refusal and its kind
    private static TournamentErrorModel Refusal<TResult>(IResult result, TournamentError kind)
        where TResult : IValueHttpResult<TournamentErrorModel>
    {
        TournamentErrorModel body = Assert.IsType<TResult>(result).Value!;
        Assert.Equal(kind.ToString(), body.error);
        Assert.NotNull(body.message);
        return body;
    }

    [Fact]
    public void GetTournaments_None()
    {
        Assert.Empty(List());
    }

    [Fact]
    public void CreateTournament_TheAdminsTournament()
    {
        TournamentModel tournament = Answered<TournamentModel>(Create(" Spring Cup "));

        Assert.NotEqual(Guid.Empty, tournament.id);
        Assert.Equal("Spring Cup", tournament.name);
        Assert.Equal(Now, tournament.createdAt);
        Assert.Equal((AdminId, $"admin#{AdminId}"), (tournament.createdByAccountId, tournament.createdByHandle));
        Assert.Null(tournament.owner);
        Assert.Equivalent(tournament, Assert.Single(List()), strict: true);
        Assert.Equivalent(tournament, Answered<TournamentModel>(Get(tournament.id)), strict: true);
    }

    [Fact]
    public void ServicesTournament_ShownWithItsToken()
    {
        Tournament created = CreateServices();

        TournamentModel tournament = Answered<TournamentModel>(Get(created.Id));

        Assert.Equal(created.Id, tournament.id);
        Assert.Equal(("bracket id", "Bracket"), (tournament.owner!.id, tournament.owner.name));
        Assert.Null(tournament.createdByAccountId);
        Assert.Null(tournament.createdByHandle);
        Assert.Equivalent(tournament, Assert.Single(List()), strict: true);
    }

    [Fact]
    public void CreateTournament_AWrongName_BadRequest()
    {
        Refusal<BadRequest<TournamentErrorModel>>(Create(null), TournamentError.InvalidRequest);
        Refusal<BadRequest<TournamentErrorModel>>(Create(" "), TournamentError.InvalidRequest);
        Refusal<BadRequest<TournamentErrorModel>>(
            Create(new string('a', TournamentManager.MaxNameLength + 1)), TournamentError.InvalidRequest);
        Assert.Empty(List());
    }

    // Whoever created the one there is
    [Fact]
    public void CreateTournament_WhileOneExists_Conflict()
    {
        CreateServices();

        Refusal<Conflict<TournamentErrorModel>>(Create("Summer Cup"), TournamentError.TournamentExists);
        Assert.Equal("Spring Cup", Assert.Single(List()).name);
    }

    [Fact]
    public void GetTournament_NoSuchTournament_NotFound()
    {
        CreateSpringCup();

        Refusal<NotFound<TournamentErrorModel>>(Get(Guid.NewGuid()), TournamentError.NotFound);
    }

    [Fact]
    public void RenameTournament_TheAdminsOrAServices()
    {
        TournamentModel admins = CreateSpringCup();
        TournamentModel renamed = Answered<TournamentModel>(Rename(admins.id, " Spring Cup 2026 "));
        Assert.Equal("Spring Cup 2026", renamed.name);
        Assert.Equal((admins.id, admins.createdAt, admins.createdByAccountId),
            (renamed.id, renamed.createdAt, renamed.createdByAccountId));
        Assert.Equivalent(renamed, Answered<TournamentModel>(Get(admins.id)), strict: true);
        End(admins.id);

        Tournament services = CreateServices();
        TournamentModel renamedServices = Answered<TournamentModel>(Rename(services.Id, "Summer Cup"));
        Assert.Equal("Summer Cup", renamedServices.name);
        Assert.Equal("bracket id", renamedServices.owner!.id);
    }

    [Fact]
    public void RenameTournament_Refused()
    {
        TournamentModel tournament = CreateSpringCup();

        Refusal<NotFound<TournamentErrorModel>>(Rename(Guid.NewGuid(), "Summer Cup"), TournamentError.NotFound);
        Refusal<BadRequest<TournamentErrorModel>>(Rename(tournament.id, ""), TournamentError.InvalidRequest);
        Assert.Equal("Spring Cup", Assert.Single(List()).name);
    }

    [Fact]
    public void EndTournament_TheAdminsOrAServices()
    {
        TournamentModel admins = CreateSpringCup();
        TournamentModel ended = Answered<TournamentModel>(End(admins.id));
        Assert.Equivalent(admins, ended, strict: true);
        Assert.Empty(List());
        Refusal<NotFound<TournamentErrorModel>>(Get(admins.id), TournamentError.NotFound);
        Refusal<NotFound<TournamentErrorModel>>(End(admins.id), TournamentError.NotFound);

        Tournament services = CreateServices();
        Assert.Equal(services.Id, Answered<TournamentModel>(End(services.Id)).id);
        Assert.Empty(List());
    }

    [Fact]
    public void NotAnAdmin_Unauthorized()
    {
        TournamentModel tournament = CreateSpringCup();
        ClaimsPrincipal anonymous = new(new ClaimsIdentity());
        TournamentRequest request = new() { name = "Summer Cup" };

        Assert.IsType<UnauthorizedHttpResult>(GetTournaments(anonymous, _tournaments, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(GetTournament(tournament.id, anonymous, _tournaments, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(CreateTournament(request, anonymous, _tournaments, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(
            RenameTournament(tournament.id, request, anonymous, _tournaments, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(EndTournament(tournament.id, anonymous, _tournaments, _accounts));
        Assert.Equivalent(tournament, Assert.Single(List()), strict: true);
    }
}
