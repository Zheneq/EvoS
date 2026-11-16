#nullable enable
namespace CentralServer.LobbyServer.Matchmaking;

/// <summary>
/// How a match started outside the queue differs from a queue match.
/// </summary>
/// <param name="SkipEloUpdate">The result does not change anyone's Elo.</param>
/// <param name="PreselectedMap">The map to play on instead of one picked from the sub type's pool. Not validated
/// here: the caller checks it.</param>
public record MatchParameters(bool SkipEloUpdate, string? PreselectedMap = null)
{
    // A property, not a static field: no static state (StaticStateRatchetTest)
    public static MatchParameters Default => new(false);
}
