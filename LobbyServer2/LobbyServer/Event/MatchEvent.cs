#nullable enable
using CentralServer.LobbyServer.Gamemode;
using System;
using System.Collections.Generic;
using System.Linq;
using CentralServer.BridgeServer;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;

namespace CentralServer.LobbyServer.Event;

public enum MatchEventState
{
    Pending,    // created; its players are not held to anything yet
    Active,     // its players are blocked from games and group changes and grouped by team, waiting for a match
    InProgress, // as Active, while a match of the event is played: from its start, the draft included, to its end
    Completed,  // closed by the tournament system or by an admin; final
    Cancelled,  // cancelled by an admin; final
}

public enum EventMatchOutcome
{
    InProgress, // not over yet
    TeamAWon,
    TeamBWon,
    Tie,
    NoResult,   // over with no result: the game server was lost, or the game was ended with none (by an admin, or as
                // the event was cancelled)
    Cancelled,  // called off before launch: a player dodged, left or went offline, or the game server was lost
}

/// <summary>A match of an event, as it was when it was asked for.</summary>
/// <param name="ProcessCode">The game's.</param>
/// <param name="EndedAt">Null while the match is played.</param>
/// <param name="GameStatus">The game's, while the match is played; null once it is over.</param>
/// <param name="Turns">The turns played, and the teams' points: live while the match is played, then as the game
/// server reported them at the end (as they last were if it reported none).</param>
public record EventMatch(
    string? ProcessCode,
    string? Map,
    DateTime StartedAt,
    DateTime? EndedAt,
    EventMatchOutcome Outcome,
    GameStatus? GameStatus,
    int Turns,
    int TeamAPoints,
    int TeamBPoints);

/// <summary>A player of an event, as the event has them.</summary>
/// <param name="Characters">What the player plays: their own character first, then the ones they control besides it
/// (if any). Empty for the character they have selected when a match starts.</param>
/// <param name="SubTypeIndex">The sub type they play, in <see cref="MatchEventStatus.SubTypes"/>: 0, the event's,
/// or matching asymmetric.</param>
public record EventPlayer(long AccountId, string Handle, IReadOnlyList<CharacterType> Characters, int SubTypeIndex);

/// <summary>A sub type an event can be played as.</summary>
/// <param name="TeamACharacters">How many characters team A's players control in all, as an event's team A must: one
/// each, or as many as they are given. <paramref name="TeamBCharacters"/> likewise.</param>
/// <param name="CharactersPerPlayer">How many characters a player can be given: 1 (none is one, the player's
/// selection), and the counts the sub type's asymmetric ones have a player control.</param>
/// <param name="Maps">The maps a match can be played on.</param>
public record EventSubType(
    string Name,
    int TeamACharacters,
    int TeamBCharacters,
    IReadOnlyList<int> CharactersPerPlayer,
    IReadOnlyList<string> Maps);

/// <summary>A player as an admin or a service asks for an event to have them.</summary>
/// <param name="Characters">As <see cref="EventPlayer.Characters"/>.</param>
public record EventPlayerRequest(long AccountId, IReadOnlyList<CharacterType> Characters);

/// <summary>An event as it was when it was asked for.</summary>
/// <param name="SubTypes">The event's sub type, then the asymmetric ones of the players who control several
/// characters.</param>
/// <param name="Owner">The service token whose event it is; null for an event an admin created.</param>
/// <param name="Matches">The matches started, oldest first: the last one is being played while the event is
/// <see cref="MatchEventState.InProgress"/>.</param>
public record MatchEventStatus(
    Guid Id,
    string Name,
    MatchEventState State,
    IReadOnlyList<string> SubTypes,
    IReadOnlyList<EventPlayer> TeamA,
    IReadOnlyList<EventPlayer> TeamB,
    DateTime CreatedAt,
    ServiceTokenOwner? Owner,
    DateTime? FinishedAt,
    IReadOnlyList<EventMatch> Matches);

/// <summary>Why an operation on an event did nothing. The message names the players or what in the request.</summary>
public enum MatchEventError
{
    None,
    NotFound,             // no such event
    InvalidRequest,       // the request is wrong whatever the state: an unknown player, sub type or map, a team that
                          // does not fit
    WrongState,           // the event's state does not allow the operation
    PlayerInAnotherEvent, // a player is in another event that has not finished
    PlayerOffline,        // a player is offline
    PlayerInGame,         // a player is in a game
    NoGameServer,         // no game server is free
    MatchCalledOff,       // the match was called off as it started: a player may have gone offline, or the game
                          // server been lost
}

/// <summary>What an operation on an event did: the event's status after it, or why it did nothing.</summary>
public sealed record MatchEventResult(MatchEventStatus? Status, MatchEventError Error, string? Message)
{
    public bool Succeeded => Error == MatchEventError.None;

    internal static MatchEventResult Of(MatchEventStatus status) => new(status, MatchEventError.None, null);

    internal static MatchEventResult Fail(MatchEventError error, string message) => new(null, error, message);
}

/// <summary>One of an event's teams. Its group is changed only under the lock of the manager that has the event.</summary>
internal sealed class EventTeam(IReadOnlyList<EventPlayer> players)
{
    public IReadOnlyList<EventPlayer> Players { get; } = players;

    // The first player leads the team's group
    public long Captain => Players[0].AccountId;

    // The group formed for the team, -1 until there is one
    public long GroupId { get; set; } = -1;

    public bool Has(long accountId) => Players.Any(p => p.AccountId == accountId);
}

/// <summary>A match of an event. Changed only under the lock of the manager that has the event.</summary>
internal sealed class EventMatchRecord(Game game, DateTime startedAt)
{
    // While the match is played
    public Game? Game { get; private set; } = game;

    private readonly string? _processCode = game.ProcessCode;
    private readonly string? _map = game.Map;
    private DateTime? _endedAt;
    private EventMatchOutcome _outcome = EventMatchOutcome.InProgress;
    private int _turns;
    private int _teamAPoints;
    private int _teamBPoints;

    public void End(EventMatchOutcome outcome, DateTime endedAt)
    {
        if (Game is null)
        {
            return;
        }
        LobbyGameSummary? summary = Game.GameSummary;
        ServerGameMetrics metrics = Game.GameMetrics;
        _turns = summary?.NumOfTurns ?? metrics.CurrentTurn;
        _teamAPoints = summary?.TeamAPoints ?? metrics.TeamAPoints;
        _teamBPoints = summary?.TeamBPoints ?? metrics.TeamBPoints;
        _outcome = outcome;
        _endedAt = endedAt;
        Game = null;
    }

    public EventMatch GetStatus()
    {
        if (Game is null)
        {
            return new EventMatch(_processCode, _map, startedAt, _endedAt, _outcome, null, _turns, _teamAPoints,
                _teamBPoints);
        }
        ServerGameMetrics metrics = Game.GameMetrics;
        return new EventMatch(_processCode, _map, startedAt, null, EventMatchOutcome.InProgress, Game.GameStatus,
            metrics.CurrentTurn, metrics.TeamAPoints, metrics.TeamBPoints);
    }
}

/// <summary>
/// An event: two fixed teams that play matches against each other. Changed only under the lock of the
/// <see cref="MatchEventManager"/> that has it.
/// </summary>
internal sealed class MatchEvent(
    Guid id,
    string name,
    EventTeam teamA,
    EventTeam teamB,
    IReadOnlyList<GameSubType> subTypes,
    SubTypeSnapshot subTypeSnapshot,
    DateTime createdAt,
    ServiceTokenOwner? owner)
{
    public Guid Id { get; } = id;
    public string Name { get; } = name;
    public EventTeam TeamA { get; } = teamA;
    public EventTeam TeamB { get; } = teamB;

    // As MatchEventStatus.SubTypes; the first is the one its matches are played as
    public IReadOnlyList<GameSubType> SubTypes { get; } = subTypes;

    // The sub types it was created from, which have the settings of its sub types the client is not sent (its matches'
    // Game.SubTypeSnapshot)
    public SubTypeSnapshot SubTypeSnapshot { get; } = subTypeSnapshot;

    public DateTime CreatedAt { get; } = createdAt;

    // As MatchEventStatus.Owner. Never changes, so whose an event is can be checked before acting on it.
    public ServiceTokenOwner? Owner { get; } = owner;

    public MatchEventState State { get; set; } = MatchEventState.Pending;
    public DateTime? FinishedAt { get; set; }

    public bool IsFinished => State is MatchEventState.Completed or MatchEventState.Cancelled;

    // As MatchEventStatus.Matches
    public List<EventMatchRecord> Matches { get; } = [];

    // The match being played: one while the event is InProgress
    public EventMatchRecord? CurrentMatch => Matches.Count > 0 && Matches[^1].Game is not null ? Matches[^1] : null;

    // The source of the blocks the event sets: its own, so that finishing it lifts no other event's
    public string BlockSource => $"MatchEvent:{Id}";

    public IEnumerable<EventPlayer> Players => TeamA.Players.Concat(TeamB.Players);

    public EventTeam? TeamOf(long accountId) =>
        TeamA.Has(accountId) ? TeamA : TeamB.Has(accountId) ? TeamB : null;

    public MatchEventStatus GetStatus() => new(
        Id,
        Name,
        State,
        SubTypes.Select(subType => subType.LocalizedName).ToList(),
        TeamA.Players,
        TeamB.Players,
        CreatedAt,
        Owner,
        FinishedAt,
        Matches.Select(match => match.GetStatus()).ToList());
}
