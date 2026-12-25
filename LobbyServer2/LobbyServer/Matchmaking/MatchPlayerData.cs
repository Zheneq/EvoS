using System;
using System.Collections.Generic;
using EvoS.Framework.Network.Static;

namespace CentralServer.LobbyServer.Matchmaking;

// Elo, EloConfidenceLevel: under EloKey, as they were when the match was made
public record MatchPlayerData(
    long AccountId,
    string Handle,
    string EloKey,
    float Elo,
    int EloConfidenceLevel,
    int SubTypeIndex,
    List<CharacterType> SelectedCharacters,
    IReadOnlySet<long> BlockedAccounts)
{
    public static MatchPlayerData Of(
        PersistedAccountData account,
        string eloKey,
        int subTypeIndex,
        List<CharacterType> selectedCharacters)
    {
        account.ExperienceComponent.EloValues.GetElo(eloKey, out float elo, out int confidenceLevel);
        return new MatchPlayerData(
            account.AccountId,
            account.Handle,
            eloKey,
            elo,
            Math.Max(confidenceLevel, 0),
            subTypeIndex,
            selectedCharacters,
            account.SocialComponent.GetBlockedAccounts());
    }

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
}