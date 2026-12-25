using System;
using System.Collections.Generic;
using System.Linq;
using CentralServer.LobbyServer.Gamemode;

namespace CentralServer.LobbyServer.Character;

public static class CharacterRules
{
    /// <summary>
    /// Returns the reason a player cannot use the character in the game type, or null if they can.
    /// </summary>
    public static LocalizationPayload CheckCharacter(CharacterType characterType, GameType gameType)
    {
        if (characterType == CharacterType.PendingWillFill)
        {
            return GameTypeAvailabilityManager.MaxWillFillPerTeam(gameType) > 0
                ? null
                : LocalizationPayload.Create("QueueDoesNotAllowWillFill", "Matchmaking", LocalizationArg_GameType.Create(gameType));
        }

        if (!IsPlayable(characterType)
            || CharacterConfigs.Characters[characterType].GameTypesProhibitedFrom?.Contains(gameType) == true)
        {
            return LocalizationPayload.Create("CannotReady@Global");
        }

        return null;
    }

    /// <summary>
    /// Whether the character can be played, as opposed to placeholders like PendingWillFill.
    /// </summary>
    public static bool IsPlayable(CharacterType characterType)
    {
        return CharacterConfigs.Characters.TryGetValue(characterType, out CharacterConfig config)
               && config.AllowForPlayers
               // PendingWillFill, and TestFreelancer1/2 that only stand for "random tank/support" in ranked draft
               && config.CharacterRole != CharacterRole.None;
    }

    /// <summary>
    /// Picks a character of a role the team does not have yet: tank, then support, then assassin. One of any role if
    /// none of that role is available.
    /// </summary>
    internal static CharacterType PickCharacter(
        IReadOnlySet<CharacterType> teammateCharacters,
        IReadOnlySet<CharacterType> unavailableCharacters,
        bool forBot,
        Random random = null)
    {
        List<CharacterRole> teammateRoles = teammateCharacters
            .Select(ct => CharacterConfigs.Characters[ct].CharacterRole)
            .ToList();
        CharacterRole roleToPick = teammateRoles.All(r => r != CharacterRole.Tank)
            ? CharacterRole.Tank
            : teammateRoles.All(r => r != CharacterRole.Support)
                ? CharacterRole.Support
                : CharacterRole.Assassin;
        List<KeyValuePair<CharacterType, CharacterConfig>> allowed = (
                from keyValuePair in CharacterConfigs.Characters
                where (forBot || keyValuePair.Value.AllowForPlayers)
                      && (!forBot || keyValuePair.Value.AllowForBots)
                      && keyValuePair.Value.CharacterRole != CharacterRole.None
                      && !unavailableCharacters.Contains(keyValuePair.Key)
                select keyValuePair)
            .ToList();
        List<CharacterType> options = allowed
            .Where(kv => kv.Value.CharacterRole == roleToPick)
            .Select(kv => kv.Key)
            .ToList();
        
        if (options.Count == 0)
        {
            options = allowed.Select(kv => kv.Key).ToList();
        }

        return options[(random ?? Random.Shared).Next(options.Count)];
    }
}
