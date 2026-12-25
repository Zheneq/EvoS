using System;
using CentralServer.LobbyServer.GameLifecycle;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.GameData;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.Character;

public class CharacterModule : ILobbyModule
{
    private static readonly ILog log = LogManager.GetLogger(typeof(CharacterModule));
    private readonly IClientConnection _conn;
    private readonly IGroupRegistry _groupRegistry;
    private readonly MatchmakingModule _matchmaking;
    private readonly GameLifecycleModule _gameLifecycle;
    private readonly AccountDao _accounts;

    public CharacterModule(
        IClientConnection conn,
        IGroupRegistry groupRegistry,
        MatchmakingModule matchmaking,
        GameLifecycleModule gameLifecycle,
        AccountDao accounts)
    {
        _conn = conn;
        _groupRegistry = groupRegistry;
        _matchmaking = matchmaking;
        _gameLifecycle = gameLifecycle;
        _accounts = accounts;
    }

    public void Register(IHandlerRegistry registry)
    {
        registry.Register<PlayerInfoUpdateRequest>(HandlePlayerInfoUpdateRequest);
        registry.Register<UpdateRemoteCharacterRequest>(HandleUpdateRemoteCharacterRequest);
    }

    private void HandlePlayerInfoUpdateRequest(PlayerInfoUpdateRequest request)
    {
        LobbyPlayerInfoUpdate update = request.PlayerInfoUpdate;
        LobbyServerPlayerInfo playerInfo = update.PlayerId == 0 ? _gameLifecycle.PlayerInfo : _gameLifecycle.CurrentGame?.GetPlayerById(update.PlayerId);
        bool updateSelectedCharacter = playerInfo == null && update.PlayerId == 0;

        PersistedAccountData account;
        if (playerInfo is not null)
        {
            account = _accounts.GetAccount(playerInfo.AccountId);
        }
        else
        {
            account = _accounts.GetAccount(_conn.AccountId);
            playerInfo = LobbyServerPlayerInfo.Of(account);
        }

        // TODO validate what player has purchased
        // TODO validate it's legal? account.Id == _conn.AccountId || isCustomGameAdmin

        // building character info to validate it for current game
        CharacterType characterType = update.CharacterType ?? playerInfo.CharacterType;

        log.Debug($"HandlePlayerInfoUpdateRequest characterType={characterType} " +
                 $"(update={update.CharacterType} " +
                 $"server={playerInfo.CharacterType} " +
                 $"account={account?.AccountComponent.LastCharacter})");

        if (characterType == CharacterType.None)
        {
            log.Warn($"{_conn.AccountId} attempted to update player info for {CharacterType.None}");
            _conn.Send(new PlayerInfoUpdateResponse
            {
                Success = false,
                ErrorMessage = $"Cannot update player info for {CharacterType.None}",
                ResponseId = request.RequestId
            });
            return;
        }

        bool characterDataUpdate = false;
        CharacterComponent characterComponent;
        LobbyCharacterInfo characterInfo;
        if (account is not null)
        {
            characterComponent = (CharacterComponent)account.CharacterData[characterType].CharacterComponent.Clone();
            characterDataUpdate = ApplyCharacterDataUpdate(characterType, characterComponent, update);
            characterInfo = LobbyCharacterInfo.Of(account.CharacterData[characterType], characterComponent);
        }
        else
        {
            characterComponent = EvoS.DirectoryServer.Character.CharacterManager.GetCharacterComponent(0, characterType);
            ApplyCharacterDataUpdate(characterType, characterComponent, update);
            characterInfo = LobbyCharacterInfo.Of(new PersistedCharacterData(characterType), characterComponent);
        }

        if (_gameLifecycle.CurrentGame != null)
        {
            if (!_gameLifecycle.CurrentGame.UpdateCharacterInfo(
                    _conn.AccountId, characterInfo, update, characterDataUpdate, out string errorMessage))
            {
                _conn.Send(new PlayerInfoUpdateResponse
                {
                    Success = false,
                    ErrorMessage = errorMessage,
                    ResponseId = request.RequestId
                });
                return;
            }
        }
        else
        {
            playerInfo.CharacterInfo = characterInfo;
        }

        // persisting changes
        if (account is not null && account.AccountId == _conn.AccountId)
        {
            _accounts.TryUpdate(
                _conn.AccountId,
                AccountParts.Account,
                acc =>
                {
                    bool changed = false;
                    if (updateSelectedCharacter && update.CharacterType.HasValue)
                    {
                        acc.AccountComponent.LastCharacter = update.CharacterType.Value;
                        changed = true;
                    }

                    if (characterDataUpdate)
                    {
                        acc.CharacterData[characterType].CharacterComponent = characterComponent;
                        changed = true;
                    }

                    // Unselect a dublicated remotecharacter to none if we pick it ourself
                    // This always runs not sure i can catch the difrence between Coop/PvP and Custom
                    // And Deathmatch vs ControlAllBots
                    // Before we send PlayerAccountDataUpdateNotification
                    int index = acc.AccountComponent.LastRemoteCharacters.IndexOf(characterType);
                    if (index != -1)
                    {
                        acc.AccountComponent.LastRemoteCharacters[index] = CharacterType.None;
                        changed = true;
                    }
                    return changed;
                },
                out account,
                characterDataUpdate ? characterType : null);

            if (_groupRegistry.GetPlayerGroup(_conn.AccountId).IsSolo() && request.GameType != null && request.GameType.HasValue)
            {
                // Applies only if they still lead their group: they may have joined one since
                _matchmaking.SetGameType(request.GameType.Value);
            }

            // without this client instantly resets character type back to what it was
            if (update.CharacterType != null && update.CharacterType.HasValue)
            {
                PlayerAccountDataUpdateNotification updateNotification = new PlayerAccountDataUpdateNotification(account);
                _conn.Send(updateNotification);
            }

            if (update.AllyDifficulty != null && update.AllyDifficulty.HasValue)
                _matchmaking.SetAllyDifficulty(update.AllyDifficulty.Value);
            if (update.ContextualReadyState != null && update.ContextualReadyState.HasValue)
                _matchmaking.SetContextualReadyState(update.ContextualReadyState.Value);
            if (update.EnemyDifficulty != null && update.EnemyDifficulty.HasValue)
                _matchmaking.SetEnemyDifficulty(update.EnemyDifficulty.Value);
        }

        _conn.Send(new PlayerInfoUpdateResponse
        {
            PlayerInfo = LobbyPlayerInfo.FromServer(playerInfo, 0, new MatchmakingQueueConfig()),
            CharacterInfo = account?.AccountId == _conn.AccountId ? playerInfo.CharacterInfo : null,
            OriginalPlayerInfoUpdate = update,
            ResponseId = request.RequestId
        });
        _conn.BroadcastRefreshGroup();
    }

    private bool ApplyCharacterDataUpdate(
        CharacterType characterType,
        CharacterComponent characterComponent,
        LobbyPlayerInfoUpdate update)
    {
        bool characterDataUpdate = false;

        if (update.CharacterSkin.HasValue)
        {
            // Skin updates do not specify the character, so they can arrive for a different one than the client
            // shows (e.g. a skin of the previous character while Fill is selected)
            if (GameWideData.Get().IsVisualInfoSelectionValid(characterType, update.CharacterSkin.Value))
            {
                characterComponent.LastSkin = update.CharacterSkin.Value;
                characterDataUpdate = true;
            }
            else
            {
                log.Warn($"{_conn.AccountId} attempted to select invalid skin {update.CharacterSkin.Value} for {characterType}");
            }
        }
        if (update.CharacterCards.HasValue)
        {
            characterComponent.LastCards = update.CharacterCards.Value;
            characterDataUpdate = true;
        }
        if (update.CharacterMods.HasValue)
        {
            characterComponent.LastMods = update.CharacterMods.Value;
            characterDataUpdate = true;
        }
        if (update.CharacterAbilityVfxSwaps.HasValue)
        {
            characterComponent.LastAbilityVfxSwaps = update.CharacterAbilityVfxSwaps.Value;
            characterDataUpdate = true;
        }
        if (update.CharacterLoadoutChanges.HasValue)
        {
            characterComponent.CharacterLoadouts = update.CharacterLoadoutChanges.Value.CharacterLoadoutChanges;
            characterDataUpdate = true;
        }
        if (update.LastSelectedLoadout.HasValue)
        {
            characterComponent.LastSelectedLoadout = update.LastSelectedLoadout.Value;
            characterDataUpdate = true;
        }

        return characterDataUpdate;
    }

    private void HandleUpdateRemoteCharacterRequest(UpdateRemoteCharacterRequest request)
    {
        UpdateRemoteCharacterResponse response = new UpdateRemoteCharacterResponse
        {
            ResponseId = request.RequestId,
            Success = false,
        };

        if (request.RemoteSlotIndexes.Length == 0 || request.Characters.Length == 0)
        {
            log.Warn("No characters or slots provided in the request.");
            _conn.Send(response);
            return;
        }

        int maxSlots = 3;
        int[] slots = request.RemoteSlotIndexes;
        CharacterType[] characterTypes = request.Characters;
        int totalSlots = Math.Min(slots.Length, characterTypes.Length);

        int notAllowed = 0;
        bool updated = _accounts.TryUpdate(
            _conn.AccountId,
            AccountParts.Account,
            acc => UpdateCharacterSlots(acc, slots, characterTypes, totalSlots, maxSlots, out notAllowed),
            out PersistedAccountData account);

        for (int i = 0; i < notAllowed; i++)
        {
            _conn.Send(new ChatNotification
            {
                ConsoleMessageType = ConsoleMessageType.SystemMessage,
                Text = "This character is not allowed (for draft purposes only)"
            });
        }

        if (updated)
        {
            response.Success = true;
            PlayerAccountDataUpdateNotification updateNotification = new PlayerAccountDataUpdateNotification(account);
            _conn.Send(updateNotification);
        }

        _conn.Send(response);
    }

    // notAllowed: how many of the characters cannot be selected, which the player is told
    private bool UpdateCharacterSlots(
        PersistedAccountData account,
        int[] slots,
        CharacterType[] characterTypes,
        int totalSlots,
        int maxSlots,
        out int notAllowed)
    {
        notAllowed = 0;
        bool updated = false;

        for (int i = 0; i < totalSlots; i++)
        {
            int slotIndex = slots[i];
            CharacterType newCharacter = characterTypes[i];

            // Skip if slot exceeds the maximum allowed slots
            if (slotIndex >= maxSlots)
            {
                log.Warn($"Slot index {slotIndex} exceeds the maximum allowed slots.");
                continue;
            }

            // Never allow these
            if (newCharacter == CharacterType.PendingWillFill
                || newCharacter == CharacterType.TestFreelancer1
                || newCharacter == CharacterType.TestFreelancer2)
            {
                notAllowed++;
                continue;
            }

            // Expand the LastRemoteCharacters list if necessary
            while (account.AccountComponent.LastRemoteCharacters.Count <= slotIndex)
            {
                account.AccountComponent.LastRemoteCharacters.Add(CharacterType.None);
            }

            // Update if the character in the slot has changed
            if (account.AccountComponent.LastRemoteCharacters[slotIndex] != newCharacter)
            {
                account.AccountComponent.LastRemoteCharacters[slotIndex] = newCharacter;
                updated = true;
                log.Info($"Updated slot {slotIndex} to character {newCharacter} for account {_conn.AccountId}.");
            }
        }

        return updated;
    }
}
