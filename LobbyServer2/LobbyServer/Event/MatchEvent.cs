#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using EvoS.Framework.Network.Static;

namespace CentralServer.LobbyServer.Event;

public enum MatchEventState
{
    Pending,    // created; its players are not held to anything yet
    Active,     // its players are blocked from games and group changes and grouped by team, waiting for a match
    Completed,  // closed by the tournament system or by an admin; final
    Cancelled,  // cancelled by an admin; final
}

/// <summary>A player of an event, as the event has them.</summary>
/// <param name="Characters">What the player plays: their own character first, then the ones they control besides it
/// (if any). Empty for the character they have selected when a match starts.</param>
/// <param name="SubTypeIndex">The sub type they play, in <see cref="MatchEventStatus.SubTypes"/>: 0, the event's,
/// or matching asymmetric.</param>
public record EventPlayer(long AccountId, string Handle, IReadOnlyList<CharacterType> Characters, int SubTypeIndex);

/// <summary>A player as an admin asks for an event to have them.</summary>
/// <param name="Characters">As <see cref="EventPlayer.Characters"/>.</param>
public record EventPlayerRequest(long AccountId, IReadOnlyList<CharacterType> Characters);

/// <summary>An event as it was when it was asked for.</summary>
/// <param name="SubTypes">The event's sub type, then the asymmetric ones of the players who control several
/// characters.</param>
public record MatchEventStatus(
    Guid Id,
    string Name,
    MatchEventState State,
    IReadOnlyList<string> SubTypes,
    IReadOnlyList<EventPlayer> TeamA,
    IReadOnlyList<EventPlayer> TeamB,
    DateTime CreatedAt,
    DateTime? FinishedAt);

public enum MatchEventError
{
    None,
    NotFound,       // no such event
    InvalidRequest, // the request is wrong whatever the state: an unknown player or sub type, a team that does not fit
    Conflict,       // not now: the event's state, or a player busy elsewhere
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
    DateTime createdAt)
{
    public Guid Id { get; } = id;
    public string Name { get; } = name;
    public EventTeam TeamA { get; } = teamA;
    public EventTeam TeamB { get; } = teamB;

    // As MatchEventStatus.SubTypes; the first is the one its matches are played as
    public IReadOnlyList<GameSubType> SubTypes { get; } = subTypes;

    public DateTime CreatedAt { get; } = createdAt;
    public MatchEventState State { get; set; } = MatchEventState.Pending;
    public DateTime? FinishedAt { get; set; }

    public bool IsFinished => State is MatchEventState.Completed or MatchEventState.Cancelled;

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
        FinishedAt);
}
