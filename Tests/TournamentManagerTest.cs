using CentralServer.LobbyServer.Chat;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="TournamentManager"/>, each on a manager of its own over in-memory DAOs, whose saves and deletes
/// the test can make fail (<see cref="FailingMiscDao"/>). A service token with a webhook and one without are stored.
/// </summary>
public class TournamentManagerTest : EvosTest
{
    private const long Admin = 7;
    private static readonly ServiceTokenOwner Bracket = new("bracket id", "Bracket");
    private static readonly ServiceTokenOwner NoHook = new("no hook id", "No hook");

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly FailingMiscDao _misc;
    private readonly ServiceTokenDao _tokens;
    private readonly TournamentManager _manager;

    public TournamentManagerTest(ITestOutputHelper output) : base(output)
    {
        DB db = DB.CreateInMemory();
        _misc = new FailingMiscDao(db.MiscDao);
        _tokens = db.ServiceTokenDao;
        _tokens.Insert(Token(Bracket, "https://bracket.example/webhook"));
        _tokens.Insert(Token(NoHook, null));
        _manager = NewManager();
    }

    /// <summary>The DAO it wraps, whose saves and deletes throw while <see cref="Failing"/> is set.</summary>
    private sealed class FailingMiscDao(MiscDao dao) : MiscDao
    {
        public bool Failing { get; set; }

        public MiscDao.Entry GetEntry(string key) => dao.GetEntry(key);

        public void SaveEntry(MiscDao.Entry entry)
        {
            ThrowIfFailing();
            dao.SaveEntry(entry);
        }

        public void DeleteEntry(string key)
        {
            ThrowIfFailing();
            dao.DeleteEntry(key);
        }

        private void ThrowIfFailing()
        {
            if (Failing)
            {
                throw new IOException("The database is down");
            }
        }
    }

    private ServiceTokenDao.ServiceToken Token(ServiceTokenOwner owner, string? webhookUrl) => new()
    {
        Id = owner.Id,
        Name = owner.Name,
        Secret = "secret",
        Scopes = [ServiceScope.Players],
        Renewable = false,
        LifetimeDays = 30,
        CreatedAt = Now,
        CreatedByAccountId = Admin,
        ExpiresAt = Now.AddDays(30),
        WebhookUrl = webhookUrl,
        WebhookSalt = webhookUrl is null ? null : "salt",
    };

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    // As at a restart: it loads the tournament the store has
    private TournamentManager NewManager() => new(_misc, _tokens, _time);

    private Tournament Create(string name = "Spring Cup", ServiceTokenOwner? owner = null)
    {
        TournamentResult result = owner is null ? _manager.Create(name, Admin) : _manager.Create(name, owner);
        Assert.True(result.Succeeded, result.Message);
        return result.Tournament!;
    }

    private static TournamentError Error(TournamentResult result)
    {
        Assert.Null(result.Tournament);
        Assert.NotNull(result.Message);
        return result.Error;
    }

    [Fact]
    public void Get_NoTournament_Null()
    {
        Assert.Null(_manager.Get());
        Assert.Null(_manager.Get(Guid.NewGuid()));
    }

    [Fact]
    public void Create_ByAnAdmin()
    {
        Tournament tournament = Create(" Spring Cup\n");

        Assert.NotEqual(Guid.Empty, tournament.Id);
        Assert.Equal("Spring Cup", tournament.Name);
        Assert.Equal(Now, tournament.CreatedAt);
        Assert.Null(tournament.Owner);
        Assert.Equal(Admin, tournament.CreatedByAccountId);
        Assert.Equal(tournament, _manager.Get());
        Assert.Equal(tournament, _manager.Get(tournament.Id));
        Assert.Null(_manager.Get(Guid.NewGuid()));
    }

    [Fact]
    public void Create_ByAService_TheTokensTournament()
    {
        Tournament tournament = Create(owner: Bracket);

        Assert.Equal(Bracket, tournament.Owner);
        Assert.Null(tournament.CreatedByAccountId);
        Assert.Equal(tournament, _manager.Get());
    }

    [Fact]
    public void Create_ByATokenWithNoWebhook_Refused()
    {
        Assert.Equal(TournamentError.NoWebhook, Error(_manager.Create("Spring Cup", NoHook)));
        Assert.Equal(TournamentError.NoWebhook, Error(_manager.Create("Spring Cup", new ServiceTokenOwner("x", "Gone"))));

        Assert.Null(_manager.Get());
        Assert.Null(NewManager().Get());
    }

    [Fact]
    public void Create_RefusesAWrongName()
    {
        Assert.Equal(TournamentError.InvalidRequest, Error(_manager.Create(null, Admin)));
        Assert.Equal(TournamentError.InvalidRequest, Error(_manager.Create(" \n ", Admin)));
        Assert.Equal(TournamentError.InvalidRequest,
            Error(_manager.Create(new string('a', TournamentManager.MaxNameLength + 1), Admin)));
        Assert.Equal(TournamentError.InvalidRequest, Error(_manager.Create("", Bracket)));
        Assert.Null(_manager.Get());

        Create(new string('a', TournamentManager.MaxNameLength));
    }

    // Whoever created the one there is
    [Fact]
    public void Create_OneAtATime()
    {
        Tournament first = Create(owner: Bracket);

        Assert.Equal(TournamentError.TournamentExists, Error(_manager.Create("Summer Cup", Admin)));
        Assert.Equal(TournamentError.TournamentExists, Error(_manager.Create("Summer Cup", Bracket)));
        Assert.Equal(first, _manager.Get());
    }

    // The request, then the token, then the other tournament
    [Fact]
    public void Create_TheRefusalsInOrder()
    {
        Create(owner: Bracket);

        Assert.Equal(TournamentError.InvalidRequest, Error(_manager.Create(" ", NoHook)));
        Assert.Equal(TournamentError.NoWebhook, Error(_manager.Create("Summer Cup", NoHook)));
    }

    [Fact]
    public void Rename_KeepsTheRest()
    {
        Tournament tournament = Create(owner: Bracket);
        _time.Advance(TimeSpan.FromMinutes(1));

        TournamentResult result = _manager.Rename(tournament.Id, " Spring Cup 2026 ");

        Assert.True(result.Succeeded, result.Message);
        Tournament renamed = tournament with { Name = "Spring Cup 2026" };
        Assert.Equal(renamed, result.Tournament);
        Assert.Equal(renamed, _manager.Get());
        Assert.Equal(renamed, NewManager().Get());
    }

    [Fact]
    public void Rename_Refused()
    {
        Tournament tournament = Create();

        Assert.Equal(TournamentError.NotFound, Error(_manager.Rename(Guid.NewGuid(), "Summer Cup")));
        Assert.Equal(TournamentError.InvalidRequest, Error(_manager.Rename(tournament.Id, " ")));
        Assert.Equal(TournamentError.InvalidRequest,
            Error(_manager.Rename(tournament.Id, new string('a', TournamentManager.MaxNameLength + 1))));
        Assert.Equal(tournament, _manager.Get());
    }

    [Fact]
    public void End_DeletesIt()
    {
        Tournament tournament = Create(owner: Bracket);

        TournamentResult result = _manager.End(tournament.Id);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(tournament, result.Tournament);
        Assert.Null(_manager.Get());
        Assert.Null(NewManager().Get());
        Assert.Equal(TournamentError.NotFound, Error(_manager.End(tournament.Id)));
        // The next may be created
        Create("Summer Cup");
    }

    [Fact]
    public void End_NoSuchTournament_Refused()
    {
        Tournament tournament = Create();

        Assert.Equal(TournamentError.NotFound, Error(_manager.End(Guid.NewGuid())));
        Assert.Equal(tournament, _manager.Get());
    }

    // Once, with the tournament as it was; for a service's or an admin's, which a handler tells apart
    [Fact]
    public void End_Ended()
    {
        List<Tournament> ended = [];
        _manager.Ended += ended.Add;
        Tournament services = Create(owner: Bracket);
        _manager.Rename(services.Id, "Spring Cup 2026");

        _manager.End(services.Id);
        _manager.End(services.Id);
        Tournament admins = Create("Summer Cup");
        _manager.End(Guid.NewGuid());
        _manager.End(admins.Id);

        Assert.Equal([services with { Name = "Spring Cup 2026" }, admins], ended);
    }

    // A handler may call out, the manager included, from another thread
    [Fact]
    public void Ended_OutsideTheLock()
    {
        Tournament tournament = Create(owner: Bracket);
        bool managerFree = false;
        _manager.Ended += _ => managerFree = Task.Run(() => _manager.Get()).Wait(TimeSpan.FromSeconds(10));

        _manager.End(tournament.Id);

        Assert.True(managerFree);
    }

    [Fact]
    public void Ended_HandlerFails_LoggedAndTheEndStands()
    {
        Tournament tournament = Create(owner: Bracket);
        _manager.Ended += _ => throw new InvalidOperationException("handler failed");
        using LogCapture logs = new();

        TournamentResult result = _manager.End(tournament.Id);

        Assert.True(result.Succeeded, result.Message);
        Assert.Null(_manager.Get());
        Assert.Contains(logs.Mentioning(tournament.Id.ToString()), e => e.ExceptionObject?.Message == "handler failed");
    }

    [Fact]
    public void KeptAcrossARestart()
    {
        Tournament tournament = Create(owner: Bracket);

        TournamentManager restarted = NewManager();

        Assert.Equal(tournament, restarted.Get());
        Assert.Equal(TournamentError.TournamentExists, Error(restarted.Create("Summer Cup", Admin)));
    }

    [Fact]
    public void AFailedSave_ChangesNothing()
    {
        _misc.Failing = true;
        Assert.Throws<IOException>(() => _manager.Create("Spring Cup", Admin));
        Assert.Null(_manager.Get());

        _misc.Failing = false;
        Tournament tournament = Create();
        _misc.Failing = true;
        Assert.Throws<IOException>(() => _manager.Rename(tournament.Id, "Summer Cup"));
        Assert.Throws<IOException>(() => _manager.End(tournament.Id));

        Assert.Equal(tournament, _manager.Get());
        Assert.Equal(tournament, NewManager().Get());
    }
}
