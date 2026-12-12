#nullable enable
using System;
using System.Threading;
using EvoS.Framework;
using EvoS.Framework.DataAccess.Daos;
using log4net;

namespace CentralServer.LobbyServer.Chat;

/// <summary>
/// The tournament as the lobby keeps it: no more than the <c>Tournament</c> bot needs to send players' commands to
/// whoever runs it.
/// </summary>
/// <param name="Owner">The service token that created it, which its commands go to; null for an admin's</param>
/// <param name="CreatedByAccountId">The admin who created it to try the bot out; null for a service's</param>
public sealed record Tournament(
    Guid Id,
    string Name,
    DateTime CreatedAt,
    ServiceTokenOwner? Owner,
    long? CreatedByAccountId);

/// <summary>Why an operation on the tournament did nothing.</summary>
public enum TournamentError
{
    None,
    InvalidRequest,   // no name, or one too long
    NotFound,         // no tournament of that id
    TournamentExists, // a tournament exists already, whoever created it: one at a time
    NoWebhook,        // the service token has no webhook URL, which the tournament's commands would go to
}

/// <summary>What an operation on the tournament did: the tournament after it, or why it did nothing.</summary>
public sealed record TournamentResult(Tournament? Tournament, TournamentError Error, string? Message)
{
    public bool Succeeded => Error == TournamentError.None;

    internal static TournamentResult Of(Tournament tournament) => new(tournament, TournamentError.None, null);

    internal static TournamentResult Fail(TournamentError error, string message) => new(null, error, message);
}

/// <summary>
/// The tournament the <c>Tournament</c> chat bot takes players' commands for, one at a time. A service creates it on
/// the service API, and the commands go to the service, which runs the tournament: the lobby knows only its name and
/// whose it is. An admin may create one to try the bot out. Renaming it is allowed, and ending it deletes it. It is
/// stored (<see cref="MiscDao.TournamentEntry"/>), so it lasts across restarts; each change is saved before it is
/// taken, so one whose save fails changes nothing. It tells of each end (<see cref="Ended"/>) for the service API's
/// webhooks.
/// </summary>
public sealed class TournamentManager(MiscDao misc, ServiceTokenDao tokens, TimeProvider time)
{
    private static readonly ILog log = LogManager.GetLogger(typeof(TournamentManager));

    private const string EntryKey = "ActiveTournament";

    public const int MaxNameLength = 100;

    // Every change is made under it, its save included, so that two cannot cross
    private readonly Lock _lock = new();
    private Tournament? _tournament = Load(misc);

    /// <summary>
    /// The tournament was ended, by an admin or the service that created it. The argument is the tournament as it was.
    /// Raised once the manager's lock is released, so that a handler may call out.
    /// </summary>
    public event Action<Tournament> Ended = delegate { };

    /// <summary>The tournament; null if there is none.</summary>
    public Tournament? Get()
    {
        lock (_lock)
        {
            return _tournament;
        }
    }

    /// <summary>The tournament, if it has that id; null otherwise.</summary>
    public Tournament? Get(Guid id)
    {
        lock (_lock)
        {
            return _tournament?.Id == id ? _tournament : null;
        }
    }

    /// <summary>Creates a tournament for an admin to try the bot out: its commands go nowhere.</summary>
    public TournamentResult Create(string? name, long adminAccountId)
    {
        return Create(name, null, adminAccountId);
    }

    /// <summary>Creates a service's tournament, whose commands go to the token's webhook, which it must have.</summary>
    public TournamentResult Create(string? name, ServiceTokenOwner owner)
    {
        return Create(name, owner, null);
    }

    // The request, then the token, then whether another tournament exists
    private TournamentResult Create(string? name, ServiceTokenOwner? owner, long? adminAccountId)
    {
        if (RefuseName(name, out string trimmed) is { } refused)
        {
            return refused;
        }
        if (owner is not null && tokens.Find(owner.Id)?.WebhookUrl is null)
        {
            return TournamentResult.Fail(
                TournamentError.NoWebhook,
                "The service token has no webhook URL, which the tournament's commands would go to");
        }
        lock (_lock)
        {
            if (_tournament is not null)
            {
                return TournamentResult.Fail(
                    TournamentError.TournamentExists,
                    "A tournament exists already: one runs at a time");
            }
            Tournament tournament = new(Guid.NewGuid(), trimmed, time.GetUtcNow().UtcDateTime, owner, adminAccountId);
            Save(tournament);
            _tournament = tournament;
            log.Info($"Tournament {tournament.Id} '{tournament.Name}' created by {Who(tournament)}");
            return TournamentResult.Of(tournament);
        }
    }

    public TournamentResult Rename(Guid id, string? name)
    {
        if (RefuseName(name, out string trimmed) is { } refused)
        {
            return refused;
        }
        lock (_lock)
        {
            if (_tournament?.Id != id)
            {
                return NotFound(id);
            }
            Tournament renamed = _tournament with { Name = trimmed };
            Save(renamed);
            log.Info($"Tournament {id} '{_tournament.Name}' renamed '{renamed.Name}'");
            _tournament = renamed;
            return TournamentResult.Of(renamed);
        }
    }

    /// <summary>Ends the tournament, which deletes it. Answered with the tournament as it was.</summary>
    public TournamentResult End(Guid id)
    {
        Tournament ended;
        lock (_lock)
        {
            if (_tournament?.Id != id)
            {
                return NotFound(id);
            }
            ended = _tournament;
            misc.DeleteEntry(EntryKey);
            _tournament = null;
            log.Info($"Tournament {id} '{ended.Name}' ended");
        }
        // A handler's failure is logged, and the end stands
        Ended.InvokeEach(ended, $"Error in a handler of the end of tournament {id}");
        return TournamentResult.Of(ended);
    }

    // The refusal of a name that will not do; null for one that will, trimmed
    private static TournamentResult? RefuseName(string? name, out string trimmed)
    {
        trimmed = name?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            return TournamentResult.Fail(TournamentError.InvalidRequest, "The tournament needs a name");
        }
        if (trimmed.Length > MaxNameLength)
        {
            return TournamentResult.Fail(
                TournamentError.InvalidRequest, $"The name is longer than {MaxNameLength} characters");
        }
        return null;
    }

    private static TournamentResult NotFound(Guid id) =>
        TournamentResult.Fail(TournamentError.NotFound, $"No tournament {id}");

    private static string Who(Tournament tournament) =>
        tournament.Owner is { } owner
            ? $"service token {owner.Id} '{owner.Name}'"
            : $"{tournament.CreatedByAccountId}";

    private void Save(Tournament tournament)
    {
        misc.SaveEntry(new MiscDao.TournamentEntry
        {
            _id = EntryKey,
            TournamentId = tournament.Id,
            Name = tournament.Name,
            CreatedAt = tournament.CreatedAt,
            Owner = tournament.Owner,
            CreatedByAccountId = tournament.CreatedByAccountId,
        });
    }

    private static Tournament? Load(MiscDao misc)
    {
        return misc.GetEntry(EntryKey) is MiscDao.TournamentEntry entry
            ? new Tournament(entry.TournamentId, entry.Name, entry.CreatedAt, entry.Owner, entry.CreatedByAccountId)
            : null;
    }
}
