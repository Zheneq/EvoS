#nullable enable
namespace CentralServer.LobbyServer.Matchmaking;

/// <summary>
/// How a match started outside the queue differs from a queue match.
/// </summary>
/// <param name="SkipEloUpdate">The result does not change anyone's Elo. The game is still saved to the match history
/// as its sub type, so it counts for the confidence of that sub type's Elo (Elo.UpdateConfidence): play a sub type of
/// its own, which no queue lists, to keep it out.</param>
/// <param name="PreselectedMap">The map to play on instead of one picked from the sub type's pool. Not validated
/// here: the caller checks it.</param>
public record MatchParameters(bool SkipEloUpdate, string? PreselectedMap = null)
{
    // A property, not a static field: no static state (StaticStateRatchetTest)
    public static MatchParameters Default => new(false);
}
