#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using CentralServer.LobbyServer.Character;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.Event;

/// <summary>
/// Match events: matches between two fixed teams, which admins run by hand (service API pending). An event is
/// <see cref="MatchEventState.Pending"/> when it is created: its players are its own, and in no other event, but are
/// not held to anything. <see cref="ActivateEvent"/> makes it <see cref="MatchEventState.Active"/>: each player gets a
/// block of the event's own (<see cref="DisableFlags.Games"/> and <see cref="DisableFlags.GroupManagement"/>), and
/// each team is put in a group its first player leads. A player who logs in later is put in their team's group, which
/// is formed then if none of the team was online before. <see cref="CompleteEvent"/> (from Active) and
/// <see cref="CancelEvent"/> (from any state but a final one) finish it: the blocks are lifted, the players are free
/// to join another event, and the event is listed for <see cref="FinishedEventLifetime"/> more. Each operation checks
/// the event's state and does nothing if it does not allow it. Events are kept in memory only.
/// </summary>
public sealed class MatchEventManager
{
    private static readonly ILog log = LogManager.GetLogger(typeof(MatchEventManager));

    /// <summary>How long a finished event is listed for, from when it finished.</summary>
    public static readonly TimeSpan FinishedEventLifetime = TimeSpan.FromHours(24);

    // The game type every event plays: the lobby's queue for it has the sub types events can be played as
    private const GameType EventGameType = GameType.PvP;

    private const DisableFlags EventBlockFlags = DisableFlags.Games | DisableFlags.GroupManagement;

    private readonly ISessionRegistry _sessions;
    private readonly IGroupRegistry _groups;
    private readonly IMatchmakingManager _matchmaking;
    private readonly GameTypeAvailabilityManager _availability;
    private readonly IClientNotifier _notifier;
    private readonly AccountDao _accounts;
    private readonly TimeProvider _time;

    // Every change to an event is made under it, along with what it does to the players, so that one change cannot
    // see another half done. Events change only on an admin's request or a login, so one lock does.
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, MatchEvent> _events = new();
    // The players of the events that have not finished: a player is in one of those at most
    private readonly Dictionary<long, MatchEvent> _playerEvents = new();

    public MatchEventManager(
        ISessionRegistry sessions,
        IGroupRegistry groups,
        IMatchmakingManager matchmaking,
        GameTypeAvailabilityManager availability,
        IClientNotifier notifier,
        AccountDao accounts,
        TimeProvider time)
    {
        _sessions = sessions;
        _groups = groups;
        _matchmaking = matchmaking;
        _availability = availability;
        _notifier = notifier;
        _accounts = accounts;
        _time = time;
        // Once the client has logged in, so that it gets the group updates of its team's group
        _sessions.OnSessionReady += OnSessionReady;
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Creates a <see cref="MatchEventState.Pending"/> event. Each team needs at least one player, no player may be in
    /// it twice, and the characters of a team must fill the sub type's team: a player controls as many characters as
    /// they are given, or one. A player given several characters plays the asymmetric sub type of
    /// <paramref name="subType"/> for that many. No player may be in another event that has not finished.
    /// </summary>
    /// <param name="subType">A sub type of the PvP queue, not an asymmetric one.</param>
    public MatchEventResult CreateEvent(
        string name,
        string subType,
        IReadOnlyList<EventPlayerRequest> teamA,
        IReadOnlyList<EventPlayerRequest> teamB)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Invalid("An event needs a name");
        }
        name = name.Trim();

        MatchmakingQueue? queue = _matchmaking.GetQueue(EventGameType);
        GameSubType? baseSubType = queue is null
            ? null
            : queue.MatchmakingQueueInfo.GameConfig.SubTypes
                .FirstOrDefault(st => st.LocalizedName == subType && !queue.IsAsymmetric(st.LocalizedName));
        if (queue is null || baseSubType is null)
        {
            return Invalid($"Unknown sub type {subType}");
        }

        List<long> accountIds = teamA.Concat(teamB).Select(p => p.AccountId).ToList();
        List<long> repeated = accountIds.GroupBy(id => id).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (repeated.Count > 0)
        {
            return Invalid($"Players are in the event more than once: {string.Join(", ", repeated)}");
        }

        List<GameSubType> subTypes = [baseSubType];
        if (!TryMakeTeam("Team A", teamA, baseSubType.TeamAHumanPlayers, queue, subTypes,
                out EventTeam? eventTeamA, out string? error)
            || !TryMakeTeam("Team B", teamB, baseSubType.TeamBHumanPlayers, queue, subTypes,
                out EventTeam? eventTeamB, out error))
        {
            return Invalid(error);
        }

        lock (_lock)
        {
            Prune();
            List<string> busy = eventTeamA.Players.Concat(eventTeamB.Players)
                .Where(p => _playerEvents.ContainsKey(p.AccountId))
                .Select(p => $"{p.Handle} ({_playerEvents[p.AccountId].Name})")
                .ToList();
            if (busy.Count > 0)
            {
                return MatchEventResult.Fail(MatchEventError.Conflict,
                    $"Players are in another event: {string.Join(", ", busy)}");
            }

            MatchEvent ev = new(Guid.NewGuid(), name, eventTeamA, eventTeamB, subTypes, UtcNow);
            _events[ev.Id] = ev;
            foreach (EventPlayer player in ev.Players)
            {
                _playerEvents[player.AccountId] = ev;
            }

            log.Info($"Created event {ev.Id} {ev.Name}: {Describe(ev.TeamA)} vs {Describe(ev.TeamB)}, "
                     + $"{string.Join(", ", subTypes.Select(st => st.LocalizedName))}");
            return MatchEventResult.Of(ev.GetStatus());
        }
    }

    /// <summary>
    /// <see cref="MatchEventState.Pending"/> to <see cref="MatchEventState.Active"/>: blocks the players and groups
    /// each team. A game a player is already in is not affected.
    /// </summary>
    public MatchEventResult ActivateEvent(Guid eventId)
    {
        lock (_lock)
        {
            if (!TryGetEvent(eventId, out MatchEvent? ev, out MatchEventResult? error)
                || !InState(ev, "activated", out error, MatchEventState.Pending))
            {
                return error;
            }

            ev.State = MatchEventState.Active;
            log.Info($"Activated event {ev.Id} {ev.Name}");
            string reason = $"an upcoming match: {ev.Name}";
            foreach (EventPlayer player in ev.Players)
            {
                _availability.Block(player.AccountId, ev.BlockSource, reason, EventBlockFlags);
            }
            Broadcast(ev, $"{ev.Name}: the event has started. You stay in your team's group until it ends.");
            FormTeamGroup(ev.TeamA);
            FormTeamGroup(ev.TeamB);
            return MatchEventResult.Of(ev.GetStatus());
        }
    }

    /// <summary><see cref="MatchEventState.Active"/> to <see cref="MatchEventState.Completed"/>: frees the players.</summary>
    public MatchEventResult CompleteEvent(Guid eventId)
    {
        lock (_lock)
        {
            if (!TryGetEvent(eventId, out MatchEvent? ev, out MatchEventResult? error)
                || !InState(ev, "completed", out error, MatchEventState.Active))
            {
                return error;
            }

            Finish(ev, MatchEventState.Completed);
            Broadcast(ev, $"{ev.Name}: the event has concluded.");
            log.Info($"Completed event {ev.Id} {ev.Name}");
            return MatchEventResult.Of(ev.GetStatus());
        }
    }

    /// <summary>Any state but a final one to <see cref="MatchEventState.Cancelled"/>: frees the players.</summary>
    public MatchEventResult CancelEvent(Guid eventId)
    {
        lock (_lock)
        {
            if (!TryGetEvent(eventId, out MatchEvent? ev, out MatchEventResult? error)
                || !InState(ev, "cancelled", out error, MatchEventState.Pending, MatchEventState.Active))
            {
                return error;
            }

            Finish(ev, MatchEventState.Cancelled);
            Broadcast(ev, $"{ev.Name}: the event has been cancelled.");
            log.Info($"Cancelled event {ev.Id} {ev.Name}");
            return MatchEventResult.Of(ev.GetStatus());
        }
    }

    /// <summary>The event's status, or null if there is no such event (or it finished too long ago).</summary>
    public MatchEventStatus? GetStatus(Guid eventId)
    {
        lock (_lock)
        {
            Prune();
            return _events.GetValueOrDefault(eventId)?.GetStatus();
        }
    }

    /// <summary>Every event, the finished ones for <see cref="FinishedEventLifetime"/>, oldest first.</summary>
    public List<MatchEventStatus> GetEvents()
    {
        lock (_lock)
        {
            Prune();
            return _events.Values
                .OrderBy(ev => ev.CreatedAt)
                .Select(ev => ev.GetStatus())
                .ToList();
        }
    }

    // A player of an event logged in: puts them in their team's group, forming it if none of the team was online
    private void OnSessionReady(IClientConnection conn)
    {
        lock (_lock)
        {
            if (_playerEvents.TryGetValue(conn.AccountId, out MatchEvent? ev)
                && ev.State == MatchEventState.Active
                && ev.TeamOf(conn.AccountId) is { } team)
            {
                FormTeamGroup(team);
            }
        }
    }

    // Puts the team's online players in a group of their own that the team's first player leads, if online. Keeps
    // the group the team has, or the one the first online player is in, unless someone from outside the team is in it.
    private void FormTeamGroup(EventTeam team)
    {
        List<long> online = team.Players
            .Select(p => p.AccountId)
            .Where(accountId => _sessions.GetClientConnection(accountId) is not null)
            .ToList();
        if (online.Count == 0)
        {
            return; // formed when one of them logs in
        }

        GroupInfo? group = team.GroupId >= 0 ? _groups.GetGroup(team.GroupId) : null;
        if (!IsTeamGroup(group, team))
        {
            group = _groups.GetPlayerGroup(online[0]);
        }
        if (!IsTeamGroup(group, team))
        {
            _groups.CreateGroup(online[0]);
            group = _groups.GetPlayerGroup(online[0]);
        }

        if (group is null)
        {
            throw new InvalidOperationException("Failed to get or create event team group.");
        }

        foreach (long accountId in online.Where(accountId => !group.Members.Contains(accountId)))
        {
            _groups.JoinGroup(group.GroupId, accountId);
        }
        team.GroupId = group.GroupId;

        GroupInfo? formed = _groups.GetGroup(group.GroupId);
        if (formed is not null && formed.Members.Contains(team.Captain) && !formed.IsLeader(team.Captain))
        {
            _groups.PromoteMember(formed, team.Captain);
        }
    }

    private static bool IsTeamGroup(GroupInfo? group, EventTeam team)
    {
        return group is not null
               && group.Members.Count > 0
               && group.Members.All(team.Has);
    }

    // The players' blocks are lifted, and they can be in another event
    private void Finish(MatchEvent ev, MatchEventState state)
    {
        ev.State = state;
        ev.FinishedAt = UtcNow;
        foreach (EventPlayer player in ev.Players)
        {
            _availability.Unblock(player.AccountId, ev.BlockSource);
            if (_playerEvents.GetValueOrDefault(player.AccountId) == ev)
            {
                _playerEvents.Remove(player.AccountId);
            }
        }
    }

    // Under the lock
    private void Prune()
    {
        DateTime now = UtcNow;
        foreach (MatchEvent ev in _events.Values.Where(ev => ev.FinishedAt + FinishedEventLifetime <= now).ToList())
        {
            _events.Remove(ev.Id);
        }
    }

    private bool TryGetEvent(
        Guid eventId,
        [NotNullWhen(true)] out MatchEvent? ev,
        [NotNullWhen(false)] out MatchEventResult? error)
    {
        Prune();
        if (_events.TryGetValue(eventId, out ev))
        {
            error = null;
            return true;
        }
        error = MatchEventResult.Fail(MatchEventError.NotFound, $"No event {eventId}");
        return false;
    }

    private static bool InState(
        MatchEvent ev,
        string action,
        [NotNullWhen(false)] out MatchEventResult? error,
        params MatchEventState[] states)
    {
        if (states.Contains(ev.State))
        {
            error = null;
            return true;
        }
        error = MatchEventResult.Fail(MatchEventError.Conflict, $"{ev.Name} is {ev.State} and cannot be {action}");
        return false;
    }

    // characterSlots: how many characters the sub type has a team's players control in all, as Game.FillTeam counts
    // them: a player controlling several characters takes the place of a bot for each one besides their own
    private bool TryMakeTeam(
        string teamName,
        IReadOnlyList<EventPlayerRequest> requests,
        int characterSlots,
        MatchmakingQueue queue,
        List<GameSubType> subTypes,
        [NotNullWhen(true)] out EventTeam? team,
        [NotNullWhen(false)] out string? error)
    {
        team = null;
        if (requests.Count == 0)
        {
            error = $"{teamName} has no players";
            return false;
        }
        if (requests.Count > LobbyConfiguration.GetMaxGroupSize())
        {
            error = $"{teamName} has more players than a group can have ({LobbyConfiguration.GetMaxGroupSize()})";
            return false;
        }

        GameSubType baseSubType = subTypes[0];
        List<EventPlayer> players = [];
        foreach (EventPlayerRequest request in requests)
        {
            PersistedAccountData? account = _accounts.GetAccount(request.AccountId);
            if (account is null)
            {
                error = $"Unknown player {request.AccountId}";
                return false;
            }

            List<CharacterType> unplayable = request.Characters
                .Where(c => !CharacterRules.IsPlayable(c) || CharacterRules.CheckCharacter(c, EventGameType) is not null)
                .ToList();
            if (unplayable.Count > 0)
            {
                error = $"{account.Handle} cannot play {string.Join(", ", unplayable)} in {EventGameType}";
                return false;
            }

            int subTypeIndex = 0;
            if (request.Characters.Count > 1)
            {
                AsymmetricSubTypeDescriptor? descriptor =
                    queue.FindAsymmetricDescriptor(baseSubType.LocalizedName, request.Characters.Count);
                if (descriptor is null)
                {
                    error = $"{account.Handle} is given {request.Characters.Count} characters, and no sub type of "
                            + $"{baseSubType.LocalizedName} has a player control that many";
                    return false;
                }
                subTypeIndex = subTypes.FindIndex(st => st.LocalizedName == descriptor.LocalizedName);
                if (subTypeIndex < 0)
                {
                    subTypes.Add(queue.GetSubType(descriptor.SubTypeIndex));
                    subTypeIndex = subTypes.Count - 1;
                }
            }

            players.Add(new EventPlayer(account.AccountId, account.Handle, request.Characters.ToList(), subTypeIndex));
        }

        List<CharacterType> repeated = players
            .SelectMany(p => p.Characters)
            .GroupBy(c => c)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        if (repeated.Count > 0)
        {
            error = $"{teamName} has {string.Join(", ", repeated)} more than once";
            return false;
        }

        int characters = players.Sum(p => Math.Max(1, p.Characters.Count));
        if (characters != characterSlots)
        {
            error = $"{teamName} has {characters} characters, and {baseSubType.LocalizedName} needs {characterSlots}";
            return false;
        }

        team = new EventTeam(players);
        error = null;
        return true;
    }

    private void Broadcast(MatchEvent ev, string text)
    {
        foreach (EventPlayer player in ev.Players)
        {
            _notifier.SendSystemMessage(player.AccountId, text);
        }
    }

    private static MatchEventResult Invalid(string message) =>
        MatchEventResult.Fail(MatchEventError.InvalidRequest, message);

    private static string Describe(EventTeam team) =>
        string.Join(", ", team.Players.Select(p => p.Characters.Count > 0
            ? $"{p.Handle} ({string.Join(", ", p.Characters)})"
            : p.Handle));
}
