#nullable enable
namespace CentralServer.LobbyServer.Matchmaking;

/// <summary>
/// How a match started outside the queue differs from a queue match.
/// </summary>
/// <param name="SkipEloUpdate">The result does not change anyone's Elo. The game is still saved to the match history,
/// as an unrated game of its sub type, which does not count for the confidence of that sub type's Elo
/// (Elo.UpdateConfidence).</param>
/// <param name="SkipQueuePenalties">Leaving the match is not held against anyone: no queue penalty, and a player
/// whose leaving cancels it is not reported to the admin log as a dodger.</param>
/// <param name="PreselectedMap">The map to play on instead of one picked from the sub type's pool. Not validated
/// here: the caller checks it.</param>
public record MatchParameters(bool SkipEloUpdate, bool SkipQueuePenalties = false, string? PreselectedMap = null)
{
    // A property, not a static field: no static state (StaticStateRatchetTest)
    public static MatchParameters Default => new(false);
}
