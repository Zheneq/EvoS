#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace CentralServer.LobbyServer.Chat;

/// <summary>
/// Sends a player's command to the <c>Tournament</c> bot to whoever runs a service's tournament, and answers what they
/// made of it (<c>TournamentCalls</c>, through the token's webhook). The bot's side of it, so that its tests need no
/// webhooks.
/// </summary>
public interface ITournamentCalls
{
    /// <summary>
    /// Never throws for the organizers' failings: those are <see cref="TournamentCallOutcome.NotReached"/>.
    /// </summary>
    /// <param name="tournament">A service's: an admin's has no one to call</param>
    /// <param name="player">Who sent the command</param>
    Task<TournamentCallResult> CallAsync(Tournament tournament, TournamentPlayer player, TournamentCommand command);
}

/// <summary>A player as the organizers are told of them.</summary>
public sealed record TournamentPlayer(long AccountId, string Handle);

public enum TournamentCommandKind
{
    Register,      // a team, with the player as its captain
    AddPlayers,    // to the player's team, from their friends
    RemovePlayers, // from the player's team
    Status,        // what the organizers have to tell the player
    Withdraw,      // the player from the tournament
}

/// <summary>A player's command, as the bot took it: what the lobby checked is checked.</summary>
/// <param name="TeamName">For <see cref="TournamentCommandKind.Register"/></param>
/// <param name="Players">For <see cref="TournamentCommandKind.AddPlayers"/> and
/// <see cref="TournamentCommandKind.RemovePlayers"/>: each once, in the order given</param>
public sealed record TournamentCommand(
    TournamentCommandKind Kind,
    string? TeamName = null,
    IReadOnlyList<TournamentPlayer>? Players = null)
{
    public override string ToString() => Kind switch
    {
        TournamentCommandKind.Register => $"{Kind} '{TeamName}'",
        TournamentCommandKind.AddPlayers or TournamentCommandKind.RemovePlayers =>
            $"{Kind} {string.Join(", ", (Players ?? []).Select(player => player.Handle))}",
        _ => Kind.ToString(),
    };
}

public enum TournamentCallOutcome
{
    Done,       // the organizers took the command
    Refused,    // the organizers refused it, with their reason
    NotReached, // the organizers could not take it: no answer, or not one a call gets
}

/// <summary>What the organizers made of a command.</summary>
/// <param name="Message">Theirs, for the player: maybe one when done, always one when refused</param>
public sealed record TournamentCallResult(TournamentCallOutcome Outcome, string? Message);
