using System;
using System.Collections.Generic;
using System.Linq;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Character;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.GameData;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.CustomGames;

// Choosing characters in a custom game outside the draft. Not as in the other games (CharacterSelection): the owner
// chooses for everyone while the game is in its lobby, and only bots and proxies are given another character.
public class CustomGameSelection(ICharacterSelectionHost game, long owner, Random random = null)
{
    private static readonly ILog log = LogManager.GetLogger(typeof(CustomGameSelection));

    private readonly Random _random = random ?? Random.Shared;

    // As CharacterSelection.UpdateCharacterInfo
    public bool UpdateCharacterInfo(
        long accountId,
        LobbyCharacterInfo characterInfo,
        LobbyPlayerInfoUpdate update,
        bool isCharacterDataUpdate,
        out string errorMessage)
    {
        lock (game.SlotLock)
        {
            LobbyServerPlayerInfo slot = update.PlayerId == 0 ? game.GetPlayerInfo(accountId) : game.GetPlayerById(update.PlayerId);
            if (slot is null)
            {
                log.Warn($"{accountId} attempted to update character info for player {update.PlayerId} not in the game");
                errorMessage = $"Player {update.PlayerId} is not in the game";
                return false;
            }
            if (!CharacterSelection.CheckStatus(game.GameInfo.GameStatus, accountId, slot, update, out errorMessage))
            {
                return false;
            }

            CharacterType characterType = update.CharacterType ?? slot.CharacterInfo.CharacterType;
            if (CharacterSelection.IsReadyingUp(update)
                && !CharacterSelection.ValidateSelectedCharacter(game, game.GetPlayerInfo(accountId), characterType))
            {
                errorMessage = CharacterSelection.RejectReadyingUp(accountId, characterType);
                return false;
            }

            // Custom game if we update ourself or if we have to update a bot
            // 0 is set if we update our own charachter, PlayerId starts with 1
            if (update.PlayerId == 0)
            {
                slot.CharacterInfo = characterInfo;
            }
            // Loadout updates do not specify the character, e.g. when editing another slot controlled by
            // this account. Only for its own slots, the owner cannot change other players' loadouts.
            else if (update.CharacterType.HasValue
                     || (isCharacterDataUpdate && slot.AccountId == accountId))
            {
                if (!SetSecondaryCharacter(accountId, slot, characterInfo, out errorMessage))
                {
                    return false;
                }
            }

            CheckIfAllSelected();
        }

        game.SendGameInfoNotifications();
        return true;
    }

    // Under the slot lock
    private bool SetSecondaryCharacter(
        long accountId,
        LobbyServerPlayerInfo slot,
        LobbyCharacterInfo characterInfo,
        out string errorMessage)
    {
        errorMessage = null;
        // During setup the owner controls all slots. Once the game starts (draft, loadout),
        // players control only their own slots, like in a regular game.
        bool isAllowed = game.GameInfo.GameStatus == GameStatus.Assembling
            ? owner == accountId
            : slot.AccountId == accountId;
        if (!isAllowed)
        {
            log.Error($"Failed to set secondary character: {slot.PlayerId} does not belong to {accountId}");
            errorMessage = $"Player {slot.PlayerId} is not controlled by you";
            return false;
        }
        // TODO validate there is no duplicates/duplicates are allowed
        slot.CharacterInfo = characterInfo;
        if (slot.IsAIControlled)
        {
            slot.Handle =
                GameWideData.Get().GetCharacterResourceLink(characterInfo.CharacterType).m_displayName; // TODO localization?
        }
        return true;
    }

    // Gives another character to the bots and proxies whose character a teammate has or that cannot be played.
    // Under the slot lock.
    public void CheckIfAllSelected()
    {
        ILookup<CharacterType, LobbyServerPlayerInfo> teamACharacters =
            CharacterSelection.GetCharactersByTeam(game.TeamInfo, Team.TeamA);
        ILookup<CharacterType, LobbyServerPlayerInfo> teamBCharacters =
            CharacterSelection.GetCharactersByTeam(game.TeamInfo, Team.TeamB);

        List<LobbyServerPlayerInfo> teamADuplicates = CharacterSelection.GetDuplicateCharacters(teamACharacters);
        List<LobbyServerPlayerInfo> teamBDuplicates = CharacterSelection.GetDuplicateCharacters(teamBCharacters);

        HashSet<CharacterType> usedFillCharacters = new HashSet<CharacterType>();

        foreach (LobbyServerPlayerInfo playerInfo in game.TeamInfo.TeamPlayerInfo)
        {
            bool isTeamA = playerInfo.TeamId == Team.TeamA;
            if (playerInfo.ReadyState == ReadyState.Ready
                || !IsCharacterUnavailable(playerInfo, isTeamA ? teamADuplicates : teamBDuplicates))
            {
                continue;
            }

            CharacterType randomType = CharacterSelection.PickRandomCharacter(
                playerInfo,
                isTeamA ? teamACharacters : teamBCharacters,
                usedFillCharacters,
                _random);
            log.Info($"{playerInfo.Handle} switched from {playerInfo.CharacterType} to {randomType}");

            usedFillCharacters.Add(randomType);

            playerInfo.CharacterInfo = playerInfo.CharacterInfo.Clone();
            playerInfo.CharacterInfo.CharacterType = randomType;
        }
    }

    // Players choose for themselves. Unlike in the other games, nobody keeps a character that a teammate has.
    private bool IsCharacterUnavailable(LobbyServerPlayerInfo playerInfo, List<LobbyServerPlayerInfo> duplicates)
    {
        if (!playerInfo.IsRemoteControlled && !playerInfo.IsAIControlled)
        {
            return false;
        }

        return !CharacterRules.IsPlayable(playerInfo.CharacterType)
               || (!CharacterSelection.AllowDuplicates(game) && duplicates.Contains(playerInfo));
    }
}
