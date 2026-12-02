using System;
using System.Collections.Generic;
using EvoS.Framework.Network.Static;

namespace CentralServer.LobbyServer.Matchmaking;

public record MatchPlayerData(
    long AccountId,
    string Handle,
    string EloKey,
    EloValues EloValues, // TODO do we need to carry all of them if we are only looking for EloKey one?
    int SubTypeIndex,
    List<CharacterType> SelectedCharacters,
    HashSet<long> BlockedAccounts)
{
    public int NumControlledCharacters => SelectedCharacters.Count;

    // The sub type the player queued for and is rated in (EloKey), as the game's config lists it: in an asymmetric
    // game, a player controlling several characters has the asymmetric sub type while the game is played as the base.
    // The game's own if the config does not list it.
    public string GetSubType(LobbyGameConfig gameConfig)
    {
        return gameConfig.SubTypes is not null && SubTypeIndex >= 0 && SubTypeIndex < gameConfig.SubTypes.Count
            ? gameConfig.SubTypes[SubTypeIndex].LocalizedName
            : gameConfig.SelectedSubType?.LocalizedName;
    }
    
    public float GetElo()
    {
        EloValues.GetElo(EloKey, out float elo, out _);
        return elo;
    }
    public int GetEloConfidenceLevel()
    {
        EloValues.GetElo(EloKey, out _, out int cf);
        return Math.Max(cf, 0);
    }
}