namespace CentralServer.LobbyServer.Matchmaking;

// BaseEloKey: for an asymmetric sub type, the Elo key of its base sub type, which the player's Elo starts from;
// null for any other
public record QueuePlayerData(
    long AccountId,
    string EloKey,
    string BaseEloKey,
    int SubTypeIndex,
    int NumControlledCharacters);