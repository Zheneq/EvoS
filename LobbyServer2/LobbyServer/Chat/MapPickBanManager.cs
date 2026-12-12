#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Session;
using EvoS.Framework;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.Chat;

/// <summary>Why an operation on a map pick/ban session did nothing.</summary>
public enum MapPickBanError
{
    None,
    InvalidRequest, // a pick count not 1, 3 or 5, one captain twice, a step time out of range, or a pool not of 7 maps
    UnknownPlayer,  // no such account
    CaptainOffline, // a captain is not online
    CaptainBusy,    // a captain is in another session in progress
    NotFound,       // no such session, or it finished more than FinishedLifetime ago
    NotInProgress,  // the session was completed or aborted already
}

/// <summary>What an operation on a map pick/ban session did: the session after it, or why it did nothing.</summary>
public sealed record MapPickBanResult(MapPickBanStatus? Session, MapPickBanError Error, string? Message)
{
    public bool Succeeded => Error == MapPickBanError.None;

    internal static MapPickBanResult Of(MapPickBanStatus session) => new(session, MapPickBanError.None, null);

    internal static MapPickBanResult Fail(MapPickBanError error, string message) => new(null, error, message);
}

/// <summary>
/// Map pick/ban sessions, which an admin or a service starts for two captains and the <c>Maps</c> chat bot runs: it
/// whispers to the captain whose turn it is to ban or pick a map, who answers by whispering back, and tells both
/// captains' groups of each choice and of the result (<see cref="MapPickBanSession"/>). A captain is in one session at
/// a time. A captain who does not answer within the session's step time has a map chosen for them at random, so that a
/// session always ends; <see cref="MapPickBanService"/> checks every few seconds. A captain who logs in during a
/// session is asked again, if it is their turn. A service's session is its token's
/// (<see cref="MapPickBanStatus.Owner"/>); the manager runs any. Sessions are kept in memory, and a finished one for
/// <see cref="FinishedLifetime"/>. Each ban or pick and the end of each session are raised (<see cref="ChoiceMade"/>,
/// <see cref="SessionFinished"/>) for the service API's webhooks.
/// </summary>
public sealed class MapPickBanManager
{
    private static readonly ILog log = LogManager.GetLogger(typeof(MapPickBanManager));

    private const string BotHandle = "Maps";

    public const int PoolSize = 7;
    public static readonly TimeSpan DefaultStepTime = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan MinStepTime = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxStepTime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan FinishedLifetime = TimeSpan.FromDays(1);

    private readonly AccountDao _accounts;
    private readonly ISessionRegistry _sessions;
    private readonly IGroupRegistry _groups;
    private readonly IClientNotifier _notifier;
    private readonly IBotChat _chat;
    private readonly TimeProvider _time;
    private readonly Random _random;

    /// <summary>
    /// A captain banned or picked a map, or had one chosen at random. The argument is the session as the choice left
    /// it, the choice its last one: completed, after the last turn. Raised once the manager's lock is released, so
    /// that a handler may call out; so it may be raised after a later change of the session is: the times in the
    /// status tell when each happened.
    /// </summary>
    public event Action<MapPickBanStatus> ChoiceMade = delegate { };

    /// <summary>
    /// A session was completed or aborted. The argument is the session as it finished. Raised as
    /// <see cref="ChoiceMade"/> is, and after it for the last turn's choice.
    /// </summary>
    public event Action<MapPickBanStatus> SessionFinished = delegate { };

    // Every change to a session is made under it, along with what it tells the players, so that a captain's answer, the
    // random choice when their time is up and an abort cannot cross
    private readonly Lock _lock = new();
    // The sessions in progress and the ones finished in the last FinishedLifetime
    private readonly Dictionary<Guid, MapPickBanSession> _all = new();
    // The session in progress each captain is in
    private readonly Dictionary<long, MapPickBanSession> _byCaptain = new();

    /// <param name="random">Chooses the maps of captains whose time is up, unless a test gives its own</param>
    public MapPickBanManager(
        AccountDao accounts,
        ISessionRegistry sessions,
        IGroupRegistry groups,
        IClientNotifier notifier,
        IBotChat chat,
        TimeProvider time,
        Random? random = null)
    {
        _accounts = accounts;
        _sessions = sessions;
        _groups = groups;
        _notifier = notifier;
        _chat = chat;
        _time = time;
        _random = random ?? Random.Shared;
        _chat.RegisterBot(BotHandle);
        // Once the client has logged in, so that it gets the whisper
        _sessions.OnSessionReady += OnSessionReady;
    }

    /// <summary>The pool a session has unless it is given one: the first seven maps of <see cref="Maps.GetMapName"/>.</summary>
    public static IReadOnlyList<string> DefaultPool => Maps.GetMapName.Keys.Take(PoolSize).ToList();

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <summary>The sessions in progress and the ones finished in the last <see cref="FinishedLifetime"/>, newest first.</summary>
    public List<MapPickBanStatus> GetSessions()
    {
        lock (_lock)
        {
            Prune(UtcNow);
            return _all.Values.OrderByDescending(s => s.StartedAt).Select(s => s.ToStatus()).ToList();
        }
    }

    /// <summary>The session; null if there is none, or it finished more than <see cref="FinishedLifetime"/> ago.</summary>
    public MapPickBanStatus? GetSession(Guid id)
    {
        lock (_lock)
        {
            Prune(UtcNow);
            return _all.GetValueOrDefault(id)?.ToStatus();
        }
    }

    /// <summary>
    /// Starts a session for two online captains who are in no other, and asks captain A for the first ban.
    /// </summary>
    /// <param name="pickCount">How many maps the match needs: 1, 3 or 5</param>
    /// <param name="maps">The pool: seven map names of <see cref="Maps.GetMapName"/>; null for <see cref="DefaultPool"/></param>
    /// <param name="stepTime">How long a captain has for each ban or pick, from <see cref="MinStepTime"/> to
    /// <see cref="MaxStepTime"/>; null for <see cref="DefaultStepTime"/></param>
    public MapPickBanResult Start(
        long captainA,
        long captainB,
        int pickCount,
        IReadOnlyList<string?>? maps,
        TimeSpan? stepTime,
        long adminAccountId)
    {
        return Start(captainA, captainB, pickCount, maps, stepTime, adminAccountId, null);
    }

    /// <summary>
    /// Starts a session for a service, whose it is (<see cref="MapPickBanStatus.Owner"/>), as an admin's starts.
    /// </summary>
    public MapPickBanResult Start(
        long captainA,
        long captainB,
        int pickCount,
        IReadOnlyList<string?>? maps,
        TimeSpan? stepTime,
        ServiceTokenOwner owner)
    {
        return Start(captainA, captainB, pickCount, maps, stepTime, null, owner);
    }

    private MapPickBanResult Start(
        long captainA,
        long captainB,
        int pickCount,
        IReadOnlyList<string?>? maps,
        TimeSpan? stepTime,
        long? adminAccountId,
        ServiceTokenOwner? owner)
    {
        if (pickCount is not (1 or 3 or 5))
        {
            return Invalid("A session picks 1, 3 or 5 maps");
        }
        if (captainA == captainB)
        {
            return Invalid("The captains must be two players");
        }
        TimeSpan step = stepTime ?? DefaultStepTime;
        if (step < MinStepTime || step > MaxStepTime)
        {
            return Invalid("A captain has from 30 seconds to 10 minutes for each ban or pick");
        }
        IReadOnlyList<string?> names = maps ?? DefaultPool;
        if (names.Count != PoolSize || names.Distinct().Count() != PoolSize)
        {
            return Invalid($"A pool is {PoolSize} different maps");
        }
        List<MapOption> pool = [];
        foreach (string? name in names)
        {
            if (name is null || !Maps.GetMapName.TryGetValue(name, out string? displayName))
            {
                return Invalid($"No map {name}");
            }
            pool.Add(new MapOption(name, displayName));
        }
        string? handleA = _accounts.GetAccount(captainA)?.Handle;
        string? handleB = _accounts.GetAccount(captainB)?.Handle;
        if (handleA is null || handleB is null)
        {
            return MapPickBanResult.Fail(
                MapPickBanError.UnknownPlayer, $"No player {(handleA is null ? captainA : captainB)}");
        }

        lock (_lock)
        {
            DateTime now = UtcNow;
            Prune(now);
            foreach ((long captain, string handle) in new[] { (captainA, handleA), (captainB, handleB) })
            {
                if (_byCaptain.TryGetValue(captain, out MapPickBanSession? other))
                {
                    return MapPickBanResult.Fail(
                        MapPickBanError.CaptainBusy, $"{handle} is a captain in session {other.Id} already");
                }
            }
            foreach ((long captain, string handle) in new[] { (captainA, handleA), (captainB, handleB) })
            {
                if (_sessions.GetClientConnection(captain) is null)
                {
                    return MapPickBanResult.Fail(MapPickBanError.CaptainOffline, $"{handle} is not online");
                }
            }

            MapPickBanSession session = new(
                captainA, handleA, captainB, handleB, pickCount, pool, step, adminAccountId, owner, now);
            _all[session.Id] = session;
            foreach (long captain in session.Captains)
            {
                _byCaptain[captain] = session;
                _chat.RegisterWhisperHandler(captain, BotHandle, OnWhisper);
            }
            log.Info($"Map pick/ban session {session.Id} started by "
                     + (owner is null ? $"{adminAccountId}" : $"service token {owner.Id} '{owner.Name}'") + ": "
                     + $"captainA={Who(session, captainA)} captainB={Who(session, captainB)} "
                     + $"pickCount={pickCount} stepTime={step} maps=[{string.Join(", ", names)}]");
            Announce(session, session.StartText());
            Prompt(session, now);
            return MapPickBanResult.Of(session.ToStatus());
        }
    }

    /// <summary>Ends a session in progress with no result, and tells both captains' groups.</summary>
    public MapPickBanResult Abort(Guid id)
    {
        MapPickBanStatus status;
        lock (_lock)
        {
            DateTime now = UtcNow;
            Prune(now);
            if (!_all.TryGetValue(id, out MapPickBanSession? session))
            {
                return MapPickBanResult.Fail(MapPickBanError.NotFound, $"No map pick/ban session {id}");
            }
            if (session.State != MapPickBanState.InProgress)
            {
                return MapPickBanResult.Fail(
                    MapPickBanError.NotInProgress,
                    $"The session is {session.State.ToString().ToLowerInvariant()} already");
            }

            session.Abort(now);
            Release(session);
            Announce(session, session.AbortText());
            log.Info($"Map pick/ban session {session.Id} aborted");
            status = session.ToStatus();
        }
        RaiseSessionFinished(status);
        return MapPickBanResult.Of(status);
    }

    /// <summary>
    /// Makes the bans and picks whose time is up at random, and drops the sessions finished more than
    /// <see cref="FinishedLifetime"/> ago. <see cref="MapPickBanService"/> calls it every few seconds.
    /// </summary>
    public void ProcessDue()
    {
        List<Action> raise = [];
        lock (_lock)
        {
            DateTime now = UtcNow;
            Prune(now);
            List<MapPickBanSession> due = _byCaptain.Values
                .Distinct()
                .Where(s => s.StepDeadline <= now)
                .ToList();
            foreach (MapPickBanSession session in due)
            {
                ChooseAtRandom(session, now, raise);
            }
        }
        Raise(raise);
    }

    // A whisper to the bot from a captain, on their connection
    private void OnWhisper(ChatNotification notification)
    {
        List<Action> raise = [];
        lock (_lock)
        {
            if (_byCaptain.TryGetValue(notification.SenderAccountId, out MapPickBanSession? session))
            {
                OnAnswer(session, notification.SenderAccountId, notification.Text, UtcNow, raise);
            }
        }
        Raise(raise);
    }

    // Under the lock. A captain's whisper to the bot during their session.
    private void OnAnswer(MapPickBanSession session, long captain, string? text, DateTime now, List<Action> raise)
    {
        // Before the next ProcessDue: too late, and the choice made at random is announced to the captain
        if (session.StepDeadline <= now)
        {
            ChooseAtRandom(session, now, raise);
            return;
        }
        if (session.CurrentCaptain != captain)
        {
            Whisper(captain, session.TurnText());
            return;
        }

        MapOption? map = session.Parse(text, out string? error);
        if (map is null)
        {
            log.Info($"Map pick/ban session {session.Id}: {Who(session, captain)} made an invalid choice "
                     + $"'{text?.Trim()}'");
            Whisper(captain, $"Invalid choice. {error}\n\n{session.PromptText(session.StepDeadline!.Value - now)}");
            return;
        }
        Choose(session, map, false, now, raise);
    }

    // A new session: a captain whose turn it is is asked again, and one who is waiting is told who for
    private void OnSessionReady(IClientConnection conn)
    {
        lock (_lock)
        {
            DateTime now = UtcNow;
            if (!_byCaptain.TryGetValue(conn.AccountId, out MapPickBanSession? session)
                || session.StepDeadline <= now) // left to ProcessDue
            {
                return;
            }
            if (session.CurrentCaptain == conn.AccountId)
            {
                Prompt(session, now);
            }
            else
            {
                Whisper(conn.AccountId, session.TurnText());
            }
        }
    }

    // Under the lock
    private void ChooseAtRandom(MapPickBanSession session, DateTime now, List<Action> raise)
    {
        Choose(session, session.Remaining[_random.Next(session.Remaining.Count)], true, now, raise);
    }

    // Under the lock. The current captain bans or picks the map, which everyone is told; then the next captain is asked,
    // or, after the last one, everyone is told the result. What it raises is added to raise.
    private void Choose(MapPickBanSession session, MapOption map, bool random, DateTime now, List<Action> raise)
    {
        session.Choose(map, random, now);
        MapPickBanChoice choice = session.LastChoice;
        log.Info($"Map pick/ban session {session.Id}: {Who(session, choice.CaptainAccountId)} "
                 + $"{choice.Action.ToString().ToLowerInvariant()}s {map.Name}{(random ? " at random" : "")}");
        Announce(session, MapPickBanSession.ChoiceText(choice, session.Handle(choice.CaptainAccountId)));

        bool completed = session.State == MapPickBanState.Completed;
        if (completed)
        {
            Release(session);
            Announce(session, session.ResultText());
            log.Info($"Map pick/ban session {session.Id} completed: {session.ResultLog()}");
        }
        else
        {
            Prompt(session, now);
        }

        MapPickBanStatus status = session.ToStatus();
        raise.Add(() => RaiseChoiceMade(status));
        if (completed)
        {
            raise.Add(() => RaiseSessionFinished(status));
        }
    }

    // Outside the lock, in the order the changes were made; a handler's failure is logged and stops nothing
    private static void Raise(List<Action> raise)
    {
        foreach (Action raiseOne in raise)
        {
            raiseOne();
        }
    }

    private void RaiseChoiceMade(MapPickBanStatus status) =>
        ChoiceMade.InvokeEach(status, $"Error in a handler of a choice of map pick/ban session {status.Id}");

    private void RaiseSessionFinished(MapPickBanStatus status) =>
        SessionFinished.InvokeEach(status, $"Error in a handler of the end of map pick/ban session {status.Id}");

    // Under the lock. A finished session's captains are free, and the bot stops taking their whispers.
    private void Release(MapPickBanSession session)
    {
        foreach (long captain in session.Captains)
        {
            _byCaptain.Remove(captain);
            _chat.UnregisterWhisperHandler(captain, BotHandle);
        }
    }

    // Under the lock. Asks the current captain, if they are online, for their ban or pick.
    private void Prompt(MapPickBanSession session, DateTime now)
    {
        Whisper(session.CurrentCaptain!.Value, session.PromptText(session.StepDeadline!.Value - now));
    }

    // Under the lock. An offline player is not whispered to, which would only log an error.
    private void Whisper(long accountId, string text)
    {
        if (_sessions.GetClientConnection(accountId) is not null)
        {
            _chat.SendSystemWhisper(BotHandle, accountId, text);
        }
    }

    // Under the lock. Tells the captains' groups, captains included, once each.
    private void Announce(MapPickBanSession session, string text)
    {
        HashSet<long> told = [];
        foreach (long captain in session.Captains)
        {
            GroupInfo? group = _groups.GetPlayerGroup(captain);
            if (group is null)
            {
                continue;
            }
            foreach (long member in group.Members)
            {
                if (told.Add(member))
                {
                    _notifier.SendSystemMessage(member, text);
                }
            }
        }
    }

    // Under the lock
    private void Prune(DateTime now)
    {
        foreach (MapPickBanSession session in _all.Values.Where(s => s.FinishedAt < now - FinishedLifetime).ToList())
        {
            _all.Remove(session.Id);
        }
    }

    private static string Who(MapPickBanSession session, long captain)
    {
        return $"{session.Handle(captain)} ({captain})";
    }

    private static MapPickBanResult Invalid(string message)
    {
        return MapPickBanResult.Fail(MapPickBanError.InvalidRequest, message);
    }
}
