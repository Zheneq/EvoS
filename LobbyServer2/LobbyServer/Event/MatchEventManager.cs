#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Character;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.Event;

/// <summary>
/// Match events: matches between two fixed teams, which admins run by hand and services from the service API, each
/// service its own events (<see cref="MatchEventStatus.Owner"/>; the manager runs any). An event is
/// <see cref="MatchEventState.Pending"/> when it is created: its players are its own, and in no other event, but are
/// not held to anything. <see cref="ActivateEvent"/> makes it <see cref="MatchEventState.Active"/>: each player gets a
/// block of the event's own (<see cref="DisableFlags.Games"/> and <see cref="DisableFlags.GroupManagement"/>), the
/// characters the event gives them are selected for them, and each team is put in a group its first player leads. A
/// player who logs in later is put in their team's group, which is formed then if none of the team was online before.
/// <see cref="StartMatch"/> starts a match, unrated, and the event is <see cref="MatchEventState.InProgress"/> until
/// it is over, whichever way it ends; then it is Active again, with the match in its history. <see cref="CompleteEvent"/>
/// (from Active) and <see cref="CancelEvent"/> (from any state but a final one; it ends a match being played with no
/// result) finish it: the blocks are lifted, the players are free to join another event, and the event is listed for
/// <see cref="FinishedEventLifetime"/> more. Each operation checks the event's state and does nothing if it does not
/// allow it. Events are kept in memory only. The end of each match and of each event is raised
/// (<see cref="MatchEnded"/>, <see cref="EventFinished"/>) for the service API's webhooks.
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
    private readonly IGameRegistry _games;
    private readonly IMatchmakingManager _matchmaking;
    private readonly GameTypeAvailabilityManager _availability;
    private readonly IClientNotifier _notifier;
    private readonly AccountDao _accounts;
    private readonly TimeProvider _time;

    /// <summary>
    /// A match of an event is over, whichever way it ended (<see cref="EventMatchOutcome"/>): its game ended or was
    /// called off, or the event was cancelled while it was played. The argument is the event as the end left it, the
    /// match its last one. Raised once the manager's lock is released, so that a handler may call out; so it may be
    /// raised after a later change of the event is: the times in the status tell when each happened.
    /// </summary>
    public event Action<MatchEventStatus> MatchEnded = delegate { };

    /// <summary>
    /// An event was completed or cancelled. The argument is the event as it finished. Raised as <see cref="MatchEnded"/>
    /// is, and after it for a cancellation that ended a match.
    /// </summary>
    public event Action<MatchEventStatus> EventFinished = delegate { };

    // Every change to an event is made under it, along with what it does to the players, so that one change cannot
    // see another half done. Events change only on an admin's or a service's request, a login or the end of a match,
    // so one lock does.
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, MatchEvent> _events = new();
    // The players of the events that have not finished: a player is in one of those at most
    private readonly Dictionary<long, MatchEvent> _playerEvents = new();

    public MatchEventManager(
        ISessionRegistry sessions,
        IGroupRegistry groups,
        IGameRegistry games,
        IMatchmakingManager matchmaking,
        GameTypeAvailabilityManager availability,
        IClientNotifier notifier,
        AccountDao accounts,
        TimeProvider time)
    {
        _sessions = sessions;
        _groups = groups;
        _games = games;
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
    /// <param name="owner">The service token creating it, whose event it is; null for an admin.</param>
    public MatchEventResult CreateEvent(
        string name,
        string subType,
        IReadOnlyList<EventPlayerRequest> teamA,
        IReadOnlyList<EventPlayerRequest> teamB,
        ServiceTokenOwner? owner = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Invalid("An event needs a name");
        }
        name = name.Trim();

        MatchmakingQueue? queue = _matchmaking.GetQueue(EventGameType);
        GameSubType? baseSubType = queue is null
            ? null
            : BaseSubTypes(queue).FirstOrDefault(st => st.LocalizedName == subType);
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
                return MatchEventResult.Fail(MatchEventError.PlayerInAnotherEvent,
                    $"Players are in another event: {string.Join(", ", busy)}");
            }

            MatchEvent ev = new(Guid.NewGuid(), name, eventTeamA, eventTeamB, subTypes, UtcNow, owner);
            _events[ev.Id] = ev;
            foreach (EventPlayer player in ev.Players)
            {
                _playerEvents[player.AccountId] = ev;
            }

            log.Info($"Created event {ev.Id} {ev.Name}: {Describe(ev.TeamA)} vs {Describe(ev.TeamB)}, "
                     + $"{string.Join(", ", subTypes.Select(st => st.LocalizedName))}"
                     + (owner is null ? "" : $", for {owner.Id} '{owner.Name}'"));
            return MatchEventResult.Of(ev.GetStatus());
        }
    }

    /// <summary>
    /// <see cref="MatchEventState.Pending"/> to <see cref="MatchEventState.Active"/>: blocks the players, selects the
    /// characters the event gives them and groups each team. A game a player is already in is not affected.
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
            foreach (EventPlayer player in ev.Players)
            {
                SelectCharacters(player);
            }
            FormTeamGroup(ev.TeamA);
            FormTeamGroup(ev.TeamB);
            return MatchEventResult.Of(ev.GetStatus());
        }
    }

    /// <summary>
    /// Starts a match of an <see cref="MatchEventState.Active"/> event, unrated (<see cref="MatchParameters.SkipEloUpdate"/>)
    /// and without queue penalties for leaving it (<see cref="MatchParameters.SkipQueuePenalties"/>), as the event's sub type, with the characters the event gives the players (selected for them again) or, for a
    /// player it gives none, the one they have selected. The event is <see cref="MatchEventState.InProgress"/> until the
    /// match is over, whichever way it ends (<see cref="EventMatchOutcome"/>), and Active again after it. Returns once
    /// the game has taken the players in: the draft or the loadout selection goes on in the background, and a match
    /// called off there shows as <see cref="EventMatchOutcome.Cancelled"/>. Refused if a player is offline or in a
    /// game, if no game server is free, or if the match is called off as it starts.
    /// </summary>
    /// <param name="map">The map to play on, one of the sub type's pool; null for one picked from it.</param>
    public MatchEventResult StartMatch(Guid eventId, string? map = null)
    {
        lock (_lock)
        {
            if (!TryGetEvent(eventId, out MatchEvent? ev, out MatchEventResult? error)
                || !InState(ev, "started", out error, MatchEventState.Active))
            {
                return error;
            }

            GameSubType subType = ev.SubTypes[0];
            if (map is not null && !MapsOf(subType).Contains(map))
            {
                return Invalid($"{map} is not a map of {subType.LocalizedName}");
            }

            List<string> offline = ev.Players
                .Where(p => _sessions.GetClientConnection(p.AccountId) is null)
                .Select(p => p.Handle)
                .ToList();
            if (offline.Count > 0)
            {
                return MatchEventResult.Fail(MatchEventError.PlayerOffline,
                    $"Players are offline: {string.Join(", ", offline)}");
            }

            // A block leaves a player in a game they are already in (doc 05, "Per-player blocks"), and the match
            // would put them in a second one
            List<string> inGame = ev.Players
                .Where(p => IsInGame(p.AccountId))
                .Select(p => p.Handle)
                .ToList();
            if (inGame.Count > 0)
            {
                return MatchEventResult.Fail(MatchEventError.PlayerInGame,
                    $"Players are in a game: {string.Join(", ", inGame)}");
            }

            List<MatchPlayerData>? teamA = MatchPlayers(ev, ev.TeamA);
            List<MatchPlayerData>? teamB = MatchPlayers(ev, ev.TeamB);
            if (teamA is null || teamB is null)
            {
                return Invalid("A player's account is gone");
            }
            foreach (EventPlayer player in ev.Players)
            {
                SelectCharacters(player);
            }

            PvpGame? game = _matchmaking.StartGame(
                teamA,
                teamB,
                EventGameType,
                ev.SubTypes.Select(st => st.Clone()).ToList(),
                0,
                new MatchParameters(SkipEloUpdate: true, SkipQueuePenalties: true, PreselectedMap: map));
            if (game is null)
            {
                return MatchEventResult.Fail(MatchEventError.NoGameServer, "No game server is free");
            }
            // Before the check, so that whatever ends the match after it reaches OnGameFinished
            game.OnGameFinished += OnGameFinished;
            if (game.IsCancelled)
            {
                game.OnGameFinished -= OnGameFinished;
                log.Info($"The match of event {ev.Id} {ev.Name} was called off as it started");
                return MatchEventResult.Fail(MatchEventError.MatchCalledOff,
                    "The match was called off as it started: a player may have gone offline, or the game server "
                    + "been lost");
            }

            ev.Matches.Add(new EventMatchRecord(game, UtcNow));
            ev.State = MatchEventState.InProgress;
            log.Info($"Started match #{ev.Matches.Count} of event {ev.Id} {ev.Name}: {game.ProcessCode} on {game.Map}");
            return MatchEventResult.Of(ev.GetStatus());
        }
    }

    /// <summary>
    /// The sub types an event can be played as (<see cref="CreateEvent"/>): the PvP queue's, but not the asymmetric
    /// ones, which the players given several characters play.
    /// </summary>
    public List<EventSubType> GetSubTypes()
    {
        MatchmakingQueue? queue = _matchmaking.GetQueue(EventGameType);
        if (queue is null)
        {
            return [];
        }
        return BaseSubTypes(queue)
            .Select(st => new EventSubType(
                st.LocalizedName,
                st.TeamAHumanPlayers,
                st.TeamBHumanPlayers,
                Enumerable.Range(1, Math.Max(st.TeamAHumanPlayers, st.TeamBHumanPlayers))
                    .Where(n => n == 1 || queue.FindAsymmetricDescriptor(st.LocalizedName, n) is not null)
                    .ToList(),
                MapsOf(st)))
            .ToList();
    }

    private static IEnumerable<GameSubType> BaseSubTypes(MatchmakingQueue queue) =>
        queue.MatchmakingQueueInfo.GameConfig.SubTypes.Where(st => !queue.IsAsymmetric(st.LocalizedName));

    // The maps a match can be played on: the sub type's pool, as far as it is active, as a map is picked from it
    // (MatchmakingQueue.SelectMap)
    private static List<string> MapsOf(GameSubType subType) =>
        (subType.GameMapConfigs ?? []).Where(conf => conf.IsActive).Select(conf => conf.Map).ToList();

    /// <summary><see cref="MatchEventState.Active"/> to <see cref="MatchEventState.Completed"/>: frees the players.</summary>
    public MatchEventResult CompleteEvent(Guid eventId)
    {
        MatchEventStatus status;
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
            status = ev.GetStatus();
        }
        RaiseEventFinished(status);
        return MatchEventResult.Of(status);
    }

    /// <summary>
    /// Any state but a final one to <see cref="MatchEventState.Cancelled"/>: ends the match being played, if any, with
    /// no result, and frees the players.
    /// </summary>
    public MatchEventResult CancelEvent(Guid eventId)
    {
        MatchEventStatus status;
        Game? game;
        lock (_lock)
        {
            if (!TryGetEvent(eventId, out MatchEvent? ev, out MatchEventResult? error)
                || !InState(ev, "cancelled", out error,
                    MatchEventState.Pending, MatchEventState.Active, MatchEventState.InProgress))
            {
                return error;
            }

            game = ev.CurrentMatch?.Game;
            if (game is not null)
            {
                game.OnGameFinished -= OnGameFinished;
                ev.CurrentMatch!.End(EventMatchOutcome.NoResult, UtcNow);
                game.AdminEndGame(GameResult.NoResult);
                log.Info($"Ending {game.ProcessCode} of event {ev.Id} {ev.Name} with no result");
            }
            Finish(ev, MatchEventState.Cancelled);
            Broadcast(ev, game is null
                ? $"{ev.Name}: the event has been cancelled."
                : $"{ev.Name}: the event has been cancelled, and its match ended with no result.");
            log.Info($"Cancelled event {ev.Id} {ev.Name}");
            status = ev.GetStatus();
        }
        if (game is not null)
        {
            RaiseMatchEnded(status);
        }
        RaiseEventFinished(status);
        return MatchEventResult.Of(status);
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
                && ev.State is MatchEventState.Active or MatchEventState.InProgress
                && ev.TeamOf(conn.AccountId) is { } team)
            {
                FormTeamGroup(team);
            }
        }
    }

    // A match of an event is over, whichever way: the event is Active again
    private void OnGameFinished(Game game)
    {
        MatchEventStatus status;
        lock (_lock)
        {
            game.OnGameFinished -= OnGameFinished;
            // None if the event was cancelled, or the start found the match called off, before this got the lock
            MatchEvent? ev = _events.Values.FirstOrDefault(e => e.CurrentMatch?.Game == game);
            if (ev is null)
            {
                return;
            }

            EventMatchOutcome outcome = OutcomeOf(game);
            ev.CurrentMatch!.End(outcome, UtcNow);
            ev.State = MatchEventState.Active;
            log.Info($"Match #{ev.Matches.Count} of event {ev.Id} {ev.Name} ({game.ProcessCode}) is over: {outcome}");
            status = ev.GetStatus();
        }
        RaiseMatchEnded(status);
    }

    // Outside the lock; a handler's failure is logged and stops nothing
    private void RaiseMatchEnded(MatchEventStatus status) =>
        MatchEnded.InvokeEach(status, $"Error in a handler of the end of a match of event {status.Id}");

    private void RaiseEventFinished(MatchEventStatus status) =>
        EventFinished.InvokeEach(status, $"Error in a handler of the end of event {status.Id}");

    private static EventMatchOutcome OutcomeOf(Game game)
    {
        if (game.IsCancelled)
        {
            return EventMatchOutcome.Cancelled;
        }
        if (!game.HasResult)
        {
            return EventMatchOutcome.NoResult;
        }
        return game.GameSummary.GameResult switch
        {
            GameResult.TeamAWon => EventMatchOutcome.TeamAWon,
            GameResult.TeamBWon => EventMatchOutcome.TeamBWon,
            _ => EventMatchOutcome.Tie,
        };
    }

    // Online: from the moment a game takes the player in, the draft included, until it lets them go. Offline too: a
    // game from its launch on, the earliest the registry finds one.
    private bool IsInGame(long accountId)
    {
        return _sessions.GetClientConnection(accountId)?.IsInGame() == true
               || _games.GetGameWithPlayer(accountId) is not null;
    }

    // The players of a team as a match takes them, in the team's order: with the characters the event gives them, or
    // the one they have selected. Null if an account is gone.
    private List<MatchPlayerData>? MatchPlayers(MatchEvent ev, EventTeam team)
    {
        List<MatchPlayerData> players = [];
        foreach (EventPlayer player in team.Players)
        {
            PersistedAccountData? account = _accounts.GetAccount(player.AccountId);
            if (account is null)
            {
                log.Error($"Account {player.AccountId} of event {ev.Id} {ev.Name} is gone");
                return null;
            }
            players.Add(new MatchPlayerData(
                account.AccountId,
                account.Handle,
                Elo.GetEloKey(EventGameType, ev.SubTypes[player.SubTypeIndex]),
                (EloValues)account.ExperienceComponent.EloValues.Clone(),
                player.SubTypeIndex,
                player.Characters.Count > 0
                    ? player.Characters.ToList()
                    : account.AccountComponent.GetLastCharacters(1),
                account.SocialComponent.BlockedAccounts));
        }
        return players;
    }

    // Selects the characters the event gives the player for them: what the client shows them and their group, and
    // what they play. Saved to their account as their last character and remote characters, as if they had picked
    // them. Nothing for a player the event gives none.
    private void SelectCharacters(EventPlayer player)
    {
        if (player.Characters.Count == 0)
        {
            return;
        }
        PersistedAccountData? account = _accounts.GetAccount(player.AccountId);
        if (account is null)
        {
            log.Error($"Account {player.AccountId} is gone");
            return;
        }

        AccountComponent component = account.AccountComponent;
        component.LastRemoteCharacters ??= [];
        CharacterType character = player.Characters[0];
        List<CharacterType> remoteCharacters = player.Characters.Skip(1).ToList();
        if (component.LastCharacter == character
            && component.LastRemoteCharacters.Take(remoteCharacters.Count).SequenceEqual(remoteCharacters))
        {
            return;
        }

        component.LastCharacter = character;
        for (int i = 0; i < remoteCharacters.Count; i++)
        {
            if (i < component.LastRemoteCharacters.Count)
            {
                component.LastRemoteCharacters[i] = remoteCharacters[i];
            }
            else
            {
                component.LastRemoteCharacters.Add(remoteCharacters[i]);
            }
        }
        _accounts.UpdateAccountComponent(account);
        log.Info($"Selected {string.Join(", ", player.Characters)} for {player.Handle}");

        LobbyCharacterInfo? characterInfo = account.GetCharacterInfo(character);
        if (characterInfo is not null)
        {
            _notifier.Send(player.AccountId, new ForcedCharacterChangeFromServerNotification
            {
                ChararacterInfo = characterInfo,
            });
        }
        // Or the client puts its own selection back
        _notifier.Send(player.AccountId, new PlayerAccountDataUpdateNotification(account));
        _notifier.BroadcastRefreshGroup(player.AccountId, false);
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
        error = MatchEventResult.Fail(MatchEventError.WrongState, $"{ev.Name} is {ev.State} and cannot be {action}");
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
