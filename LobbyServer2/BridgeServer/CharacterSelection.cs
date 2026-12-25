using System;
using System.Collections.Generic;
using System.Linq;
using CentralServer.LobbyServer.Character;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.BridgeServer;

// Choosing characters outside the draft, in a matchmade or solo game: the players' changes, and what is done about
// characters two players of a team have or nobody can play. Each operation changes the slots under the game's slot
// lock, and tells the players after it. A custom game has rules of its own (CustomGameSelection).
public class CharacterSelection(
    ICharacterSelectionHost game,
    ISessionRegistry sessions,
    IClientNotifier notifier,
    AccountDao accounts,
    Random random = null)
{
    private static readonly ILog log = LogManager.GetLogger(typeof(CharacterSelection));

    private readonly Random _random = random ?? Random.Shared;

    // characterDataUpdate: the update changes character data (skin, cards, mods, etc.)
    // errorMessage: reason for the client when the update is rejected
    public bool UpdateCharacterInfo(
        long accountId,
        LobbyCharacterInfo characterInfo,
        LobbyPlayerInfoUpdate update,
        bool isCharacterDataUpdate,
        out string errorMessage)
    {
        lock (game.SlotLock)
        {
            LobbyServerPlayerInfo slot = game.GetPlayerInfo(accountId);
            GameStatus status = game.GameInfo.GameStatus;
            if (!CheckStatus(status, accountId, slot, update, out errorMessage))
            {
                return false;
            }

            CharacterType characterType = update.CharacterType ?? slot.CharacterInfo.CharacterType;
            if (IsReadyingUp(update)
                && status == GameStatus.FreelancerSelecting
                && !ValidateSelectedCharacter(game, slot, characterType))
            {
                errorMessage = RejectReadyingUp(accountId, characterType);
                return false;
            }

            // 0 is the player's own slot, PlayerId starts with 1
            if (update.PlayerId == 0)
            {
                slot.CharacterInfo = characterInfo;
            }
            // Loadout updates do not specify the character, e.g. when editing
            // another slot controlled by this account during multilancer draft
            else if (update.CharacterType.HasValue || isCharacterDataUpdate)
            {
                if (!SetSecondaryCharacter(accountId, update.PlayerId, characterInfo, out errorMessage))
                {
                    return false;
                }
            }
        }

        game.SendGameInfoNotifications();
        return true;
    }

    // Whether a player can still change their character or its loadout
    internal static bool CheckStatus(
        GameStatus status,
        long accountId,
        LobbyServerPlayerInfo slot,
        LobbyPlayerInfoUpdate update,
        out string errorMessage)
    {
        CharacterType currentCharacter = slot.CharacterInfo.CharacterType;
        if (status >= GameStatus.LoadoutSelecting
            && update.CharacterType != null
            && update.CharacterType.HasValue
            && update.CharacterType != currentCharacter)
        {
            log.Warn($"{accountId} attempted to switch from {currentCharacter} " +
                     $"to {update.CharacterType} while in game");
            errorMessage = $"Cannot change freelancer in {status}";
            return false;
        }

        if (status >= GameStatus.Launching)
        {
            log.Warn($"{accountId} attempted to update character info while in game");
            errorMessage = $"Cannot update character info in {status}";
            return false;
        }

        errorMessage = null;
        return true;
    }

    internal static bool IsReadyingUp(LobbyPlayerInfoUpdate update) =>
        update.ContextualReadyState != null
        && update.ContextualReadyState.HasValue
        && update.ContextualReadyState.Value.ReadyState == ReadyState.Ready; // why didn't it trigger before?

    internal static string RejectReadyingUp(long accountId, CharacterType characterType)
    {
        log.Warn($"{accountId} attempted to ready up while in game using illegal character {characterType}");
        return $"Cannot ready up as {characterType}";
    }

    // Under the slot lock
    private bool SetSecondaryCharacter(
        long accountId,
        int playerId,
        LobbyCharacterInfo characterInfo,
        out string errorMessage)
    {
        errorMessage = null;
        LobbyServerPlayerInfo slot = game.GetPlayerById(playerId);
        if (slot is null)
        {
            log.Error($"Failed to set secondary character: {playerId} not found");
            errorMessage = $"Player {playerId} not found";
            return false;
        }
        if (slot.AccountId != accountId)
        {
            log.Error($"Failed to set secondary character: {playerId} does not belong to {accountId}");
            errorMessage = $"Player {playerId} is not controlled by you";
            return false;
        }
        slot.CharacterInfo = characterInfo;
        return true;
    }

    // Asks the players to choose another character who have one a teammate has, a placeholder, or one that cannot be
    // played. Returns whether there are any.
    public bool CheckDuplicatedAndFill()
    {
        List<Action> notifications = [];
        lock (game.SlotLock)
        {
            for (Team team = Team.TeamA; team <= Team.TeamB; ++team)
            {
                AskToSwitch(team, notifications);
            }
        }

        if (notifications.Count == 0)
        {
            return false;
        }

        notifications.ForEach(notify => notify());
        log.Info("We have duplicates/fills, going into DUPLICATE_FREELANCER subphase");
        foreach (long player in game.TeamInfo.TeamPlayerInfo.Select(p => p.AccountId))
        {
            notifier.Send(player, new EnterFreelancerResolutionPhaseNotification()
            {
                SubPhase = FreelancerResolutionPhaseSubType.DUPLICATE_FREELANCER
            });
            IClientConnection playerConnection = sessions.GetClientConnection(player);
            if (playerConnection != null)
            {
                game.SendGameInfo(playerConnection);
            }
        }
        return true;
    }

    // Under the slot lock
    private void AskToSwitch(Team team, List<Action> notifications)
    {
        ILookup<CharacterType, LobbyServerPlayerInfo> characters = GetCharactersByTeam(game.TeamInfo, team);
        log.Info($"{team}: {string.Join(", ", characters.Select(e => e.Key + ": [" + string.Join(", ", e.Select(x => x.Handle)) + "]"))}");

        bool allowDuplicates = AllowDuplicates(game);
        List<LobbyServerPlayerInfo> playersRequiredToSwitch = characters
            .Where(players => !allowDuplicates && players.Count() > 1
                    && players.Key != CharacterType.PendingWillFill
                    && players.Key != CharacterType.TestFreelancer1
                    && players.Key != CharacterType.TestFreelancer2)
            .SelectMany(players => players.Skip(1))
            .Concat(
                characters
                    .Where(players => players.Key == CharacterType.PendingWillFill
                                        || players.Key == CharacterType.TestFreelancer1
                                        || players.Key == CharacterType.TestFreelancer2)
                    .SelectMany(players => players))
            .ToList();

        foreach (LobbyServerPlayerInfo character in characters.SelectMany(x => x))
        {
            CharacterConfigs.Characters.TryGetValue(character.CharacterInfo.CharacterType, out CharacterConfig characterConfig);
            if (characterConfig is null || !characterConfig.AllowForPlayers)
            {
                log.Info($"{character.Handle} is not allowed to play {character.CharacterType} forcing change");
                playersRequiredToSwitch.Add(character);
            }
        }

        Dictionary<CharacterType, string> thiefNames = GetThiefNames(characters);

        foreach (LobbyServerPlayerInfo playerInfo in playersRequiredToSwitch)
        {
            IClientConnection playerConnection = sessions.GetClientConnection(playerInfo.AccountId);
            if (playerConnection == null)
            {
                log.Error($"Player {playerInfo.Handle}/{playerInfo.AccountId} is in game but has no connection.");
                continue;
            }

            string thiefName = thiefNames.GetValueOrDefault(playerInfo.CharacterType, "");

            log.Info($"Forcing {playerInfo.Handle} to switch character as {playerInfo.CharacterType} is already picked by {thiefName}");
            FreelancerUnavailableNotification notification = new()
            {
                oldCharacterType = playerInfo.CharacterType,
                thiefName = thiefName,
                ItsTooLateToChange = false
            };
            notifications.Add(() => playerConnection.Send(notification));

            playerInfo.ReadyState = ReadyState.Unknown;
        }
    }

    private static Dictionary<CharacterType, string> GetThiefNames(ILookup<CharacterType, LobbyServerPlayerInfo> characters)
    {
        return characters
            .Where(players => players.Count() > 1 && players.Key != CharacterType.PendingWillFill)
            .ToDictionary(
                players => players.Key,
                players => players.First().Handle);
    }

    // Gives another character to the players who were asked to choose one and have not
    public void CheckIfAllSelected()
    {
        // Read before the lock is taken, though most of the time nobody needs another character
        Dictionary<long, PersistedAccountData> playerAccounts = game.TeamInfo.TeamPlayerInfo
            .Select(slot => slot.AccountId)
            .Where(accountId => accountId != 0) // a bot
            .Distinct()
            .ToDictionary(accountId => accountId, accounts.GetAccount);

        List<Action> notifications = [];
        lock (game.SlotLock)
        {
            ILookup<CharacterType, LobbyServerPlayerInfo> teamACharacters = GetCharactersByTeam(game.TeamInfo, Team.TeamA);
            ILookup<CharacterType, LobbyServerPlayerInfo> teamBCharacters = GetCharactersByTeam(game.TeamInfo, Team.TeamB);

            List<LobbyServerPlayerInfo> teamADuplicates = GetDuplicateCharacters(teamACharacters);
            List<LobbyServerPlayerInfo> teamBDuplicates = GetDuplicateCharacters(teamBCharacters);

            HashSet<CharacterType> usedFillCharacters = new HashSet<CharacterType>();

            foreach (long player in playerAccounts.Keys)
            {
                LobbyServerPlayerInfo playerInfo = game.GetPlayerInfo(player);
                bool isTeamA = playerInfo.TeamId == Team.TeamA;
                if (playerInfo.ReadyState == ReadyState.Ready
                    || !IsCharacterUnavailable(playerInfo, isTeamA ? teamADuplicates : teamBDuplicates))
                {
                    continue;
                }

                CharacterType oldType = playerInfo.CharacterType;
                CharacterType randomType = PickRandomCharacter(
                    playerInfo,
                    isTeamA ? teamACharacters : teamBCharacters,
                    usedFillCharacters,
                    _random);
                log.Info($"{playerInfo.Handle} switched from {oldType} to {randomType}");

                usedFillCharacters.Add(randomType);

                IClientConnection playerConnection = sessions.GetClientConnection(player);
                if (playerConnection == null)
                {
                    continue;
                }

                LobbyCharacterInfo characterInfo = LobbyCharacterInfo.Of(playerAccounts[player].CharacterData[randomType]);
                playerInfo.CharacterInfo = characterInfo;
                playerInfo.ReadyState = ReadyState.Ready;
                notifications.Add(() => NotifyCharacterChange(playerConnection, oldType, characterInfo));
            }
        }

        notifications.ForEach(notify => notify());
    }

    private void NotifyCharacterChange(
        IClientConnection playerConnection, CharacterType oldType, LobbyCharacterInfo characterInfo)
    {
        playerConnection.Send(new ForcedCharacterChangeFromServerNotification()
        {
            ChararacterInfo = characterInfo,
        });

        playerConnection.Send(new FreelancerUnavailableNotification()
        {
            oldCharacterType = oldType,
            newCharacterType = characterInfo.CharacterType,
            ItsTooLateToChange = true,
        });

        game.SendGameInfo(playerConnection);
    }

    // duplicates: the player's team's slots whose character a teammate has. The first of them keeps it.
    private bool IsCharacterUnavailable(LobbyServerPlayerInfo playerInfo, List<LobbyServerPlayerInfo> duplicates)
    {
        return !CharacterRules.IsPlayable(playerInfo.CharacterType)
               || (!AllowDuplicates(game) && duplicates.Contains(playerInfo) && duplicates[0] != playerInfo);
    }

    internal static bool AllowDuplicates(ICharacterSelectionHost game) =>
        game.GameInfo.GameConfig.HasGameOption(GameOptionFlag.AllowDuplicateCharacters);

    // Whether the player can play the character: nobody else of their team has it. Under the slot lock.
    internal static bool ValidateSelectedCharacter(
        ICharacterSelectionHost game, LobbyServerPlayerInfo playerInfo, CharacterType character)
    {
        ILookup<CharacterType, LobbyServerPlayerInfo> teamCharacters =
            GetCharactersByTeam(game.TeamInfo, playerInfo.TeamId, playerInfo.AccountId);
        bool isValid = CharacterRules.IsPlayable(character)
                       && (!teamCharacters.Contains(character) || AllowDuplicates(game));
        log.Info($"Character validation: {playerInfo.Handle} is {(isValid ? "" : "not ")}allowed to use {character}"
                 + $"(teammates are {string.Join(", ", teamCharacters.Select(x => x.Key))})");
        return isValid;
    }

    internal static ILookup<CharacterType, LobbyServerPlayerInfo> GetCharactersByTeam(
        LobbyServerTeamInfo roster, Team team, long? excludeAccountId = null) // TODO we can have multiple characters with same account id
    {
        return roster.TeamPlayerInfo
            .Where(p => p.TeamId == team && p.AccountId != excludeAccountId)
            .ToLookup(p => p.CharacterInfo.CharacterType);
    }

    internal static List<LobbyServerPlayerInfo> GetDuplicateCharacters(
        ILookup<CharacterType, LobbyServerPlayerInfo> characters)
    {
        return characters.Where(c => c.Count() > 1).SelectMany(c => c).ToList();
    }

    // A character no teammate has and that was not given to someone else already
    internal static CharacterType PickRandomCharacter(
        LobbyServerPlayerInfo playerInfo,
        ILookup<CharacterType, LobbyServerPlayerInfo> teammates,
        HashSet<CharacterType> usedFillCharacters,
        Random random)
    {
        HashSet<CharacterType> usedCharacters = teammates.Select(ct => ct.Key).ToHashSet();

        List<CharacterType> availableTypes = CharacterConfigs.Characters
            .Where(cc =>
                cc.Value.AllowForPlayers
                && cc.Value.CharacterRole != CharacterRole.None
                && !usedCharacters.Contains(cc.Key)
                && !usedFillCharacters.Contains(cc.Key))
            .Select(cc => cc.Key)
            .ToList();

        CharacterType randomType = availableTypes[random.Next(availableTypes.Count)];

        log.Info($"Selected random character {randomType} for {playerInfo.Handle} " +
                 $"(was {playerInfo.CharacterType}), options were {string.Join(", ", availableTypes)}, " +
                 $"teammates: {string.Join(", ", usedCharacters)}, " +
                 $"used fill characters: {string.Join(", ", usedFillCharacters)})");
        return randomType;
    }
}
