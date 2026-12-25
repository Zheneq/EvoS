using System;
using System.Collections.Generic;
using CentralServer.LobbyServer.Character;
using CentralServer.LobbyServer.Session;
using EvoS.DirectoryServer.Inventory;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;
using Newtonsoft.Json;

namespace CentralServer.LobbyServer.Store;

public class StoreModule : ILobbyModule
{
    private static readonly ILog log = LogManager.GetLogger(typeof(StoreModule));
    private readonly IClientConnection _conn;
    private readonly AccountDao _accounts;

    public StoreModule(IClientConnection conn, AccountDao accounts)
    {
        _conn = conn;
        _accounts = accounts;
    }

    public void Register(IHandlerRegistry registry)
    {
        registry.Register<PricesRequest>(HandlePricesRequest);
        registry.Register<PurchaseTintRequest>(HandlePurchaseTintRequest);
        registry.Register<PurchaseModRequest>(HandlePurchaseModRequest);
        registry.Register<PurchaseTitleRequest>(HandlePurchaseTitleRequest);
        registry.Register<PurchaseTauntRequest>(HandlePurchaseTauntRequest);
        registry.Register<PurchaseChatEmojiRequest>(HandlePurchaseChatEmojiRequest);
        registry.Register<PurchaseLoadoutSlotRequest>(HandlePurchaseLoadoutSlotRequest);
        registry.Register<PaymentMethodsRequest>(HandlePaymentMethodsRequest);
        registry.Register<StoreOpenedMessage>(HandleStoreOpenedMessage);
        registry.Register<PurchaseBannerForegroundRequest>(HandlePurchaseEmblemRequest);
        registry.Register<PurchaseBannerBackgroundRequest>(HandlePurchaseBannerRequest);
        registry.Register<PurchaseAbilityVfxRequest>(HandlePurchaseAbilityVfx);
        registry.Register<PurchaseInventoryItemRequest>(HandlePurchaseInventoryItemRequest);
    }

    private void HandlePricesRequest(PricesRequest request)
    {
        PricesResponse response = StoreManager.GetPricesResponse();
        response.ResponseId = request.RequestId;
        _conn.Send(response);
    }

    private void HandlePurchaseTintRequest(PurchaseTintRequest request)
    {
        log.Info("PurchaseTintRequest " + JsonConvert.SerializeObject(request));

        SkinHelper sk = new SkinHelper();
        sk.AddSkin(request.CharacterType, request.SkinId, request.TextureId, request.TintId);
        sk.Save();

        PurchaseTintResponse response = new PurchaseTintResponse
        {
            Result = PurchaseResult.Success,
            CurrencyType = request.CurrencyType,
            CharacterType = request.CharacterType,
            SkinId = request.SkinId,
            TextureId = request.TextureId,
            TintId = request.TintId,
            ResponseId = request.RequestId
        };
        _conn.Send(response);
    }

    // Takes the money and gives what it buys in one write. Returns false if the player cannot afford it, or if the
    // purchase cannot be saved: they keep the money then.
    // unlock: gives what is bought; changes the parts and the character only
    private bool TryPurchase(
        CurrencyType currencyType,
        int cost,
        string what,
        Action<PersistedAccountData> unlock,
        out PersistedAccountData account,
        AccountParts parts = AccountParts.None,
        CharacterType? character = null)
    {
        try
        {
            return _accounts.TryUpdate(
                _conn.AccountId,
                parts | AccountParts.Bank,
                acc =>
                {
                    if (acc.BankComponent.CurrentAmounts.GetCurrentAmount(currencyType) < cost)
                    {
                        return false;
                    }
                    unlock(acc);
                    acc.BankComponent.ChangeValue(currencyType, -cost, $"Purchase {what}");
                    return true;
                },
                out account,
                character);
        }
        catch (Exception e)
        {
            log.Error($"Failed to save {_conn.AccountId}'s purchase of {what}", e);
            account = null;
            return false;
        }
    }

    private void HandlePurchaseEmblemRequest(PurchaseBannerForegroundRequest request)
    {
        // Never trust the client double check plus we need this info to deduct it from account
        int cost = InventoryManager.GetBannerCost(request.BannerForegroundId);

        log.Info($"Player {_conn.AccountId} trying to purchase emblem {request.BannerForegroundId} with {request.CurrencyType} for the price {cost}");

        if (!TryPurchase(
                request.CurrencyType,
                cost,
                "emblem",
                acc => acc.AccountComponent.UnlockedBannerIDs.Add(request.BannerForegroundId),
                out PersistedAccountData account,
                AccountParts.Account))
        {
            PurchaseBannerForegroundResponse failedResponse = new PurchaseBannerForegroundResponse()
            {
                ResponseId = request.RequestId,
                Result = PurchaseResult.Failed,
                CurrencyType = request.CurrencyType,
                BannerForegroundId = request.BannerForegroundId
            };

            _conn.Send(failedResponse);

            return;
        }

        PurchaseBannerForegroundResponse response = new PurchaseBannerForegroundResponse()
        {
            ResponseId = request.RequestId,
            Result = PurchaseResult.Success,
            CurrencyType = request.CurrencyType,
            BannerForegroundId = request.BannerForegroundId
        };

        _conn.Send(response);

        //Update account curency
        _conn.Send(new PlayerAccountDataUpdateNotification(account));

    }

    private void HandlePurchaseBannerRequest(PurchaseBannerBackgroundRequest request)
    {
        // Never trust the client double check plus we need this info to deduct it from account
        int cost = InventoryManager.GetBannerCost(request.BannerBackgroundId);

        log.Info($"Player {_conn.AccountId} trying to purchase banner {request.BannerBackgroundId} with {request.CurrencyType} for the price {cost}");

        if (!TryPurchase(
                request.CurrencyType,
                cost,
                "banner",
                acc => acc.AccountComponent.UnlockedBannerIDs.Add(request.BannerBackgroundId),
                out PersistedAccountData account,
                AccountParts.Account))
        {
            PurchaseBannerBackgroundResponse failedResponse = new PurchaseBannerBackgroundResponse()
            {
                ResponseId = request.RequestId,
                Result = PurchaseResult.Failed,
                CurrencyType = request.CurrencyType,
                BannerBackgroundId = request.BannerBackgroundId
            };

            _conn.Send(failedResponse);

            return;
        }

        PurchaseBannerBackgroundResponse response = new PurchaseBannerBackgroundResponse()
        {
            ResponseId = request.RequestId,
            Result = PurchaseResult.Success,
            CurrencyType = request.CurrencyType,
            BannerBackgroundId = request.BannerBackgroundId
        };

        _conn.Send(response);

        //Update account curency
        _conn.Send(new PlayerAccountDataUpdateNotification(account));
    }

    private void HandlePurchaseAbilityVfx(PurchaseAbilityVfxRequest request)
    {
        // Never trust the client double check plus we need this info to deduct it from account
        int cost = InventoryManager.GetVfxCost(request.VfxId, request.AbilityId);

        log.Info($"Player {_conn.AccountId} trying to purchase vfx {request.VfxId} with {request.CurrencyType} for character {request.CharacterType} and ability {request.AbilityId} for price {cost}");

        PlayerAbilityVfxSwapData abilityVfxSwapData = new PlayerAbilityVfxSwapData()
        {
            AbilityId = request.AbilityId,
            AbilityVfxSwapID = request.VfxId
        };

        PersistedAccountData account = null;
        if (request.CharacterType == CharacterType.None
            || !TryPurchase(
                request.CurrencyType,
                cost,
                "vfx",
                acc => acc.CharacterData[request.CharacterType].CharacterComponent.AbilityVfxSwaps.Add(abilityVfxSwapData),
                out account,
                character: request.CharacterType))
        {
            PurchaseAbilityVfxResponse failedResponse = new PurchaseAbilityVfxResponse()
            {
                ResponseId = request.RequestId,
                Result = PurchaseResult.Failed,
                CurrencyType = request.CurrencyType,
                CharacterType = request.CharacterType,
                AbilityId = request.AbilityId,
                VfxId = request.VfxId
            };

            _conn.Send(failedResponse);

            return;
        }

        PurchaseAbilityVfxResponse response = new PurchaseAbilityVfxResponse()
        {
            ResponseId = request.RequestId,
            Result = PurchaseResult.Success,
            CurrencyType = request.CurrencyType,
            CharacterType = request.CharacterType,
            AbilityId = request.AbilityId,
            VfxId = request.VfxId
        };

        _conn.Send(response);

        // Update character
        _conn.Send(new PlayerCharacterDataUpdateNotification()
        {
            CharacterData = account.CharacterData[request.CharacterType],
        });

        //Update account curency
        _conn.Send(new PlayerAccountDataUpdateNotification(account));
    }

    private void HandlePurchaseInventoryItemRequest(PurchaseInventoryItemRequest request)
    {
        _conn.Send(new PurchaseInventoryItemResponse
        {
            Result = PurchaseResult.Failed,
            InventoryItemID = request.InventoryItemID,
            CurrencyType = request.CurrencyType,
            Success = false,
            ResponseId = request.RequestId
        });
    }

    private void HandlePurchaseModRequest(PurchaseModRequest request)
    {
        _conn.Send(new PurchaseModResponse
        {
            Character = request.Character,
            UnlockData = request.UnlockData,
            Success = false,
            ResponseId = request.RequestId
        });
    }

    private void HandlePurchaseTitleRequest(PurchaseTitleRequest request)
    {
        _conn.Send(new PurchaseTitleResponse
        {
            Result = PurchaseResult.Failed,
            CurrencyType = request.CurrencyType,
            TitleId = request.TitleId,
            Success = false,
            ResponseId = request.RequestId
        });
    }

    private void HandlePurchaseTauntRequest(PurchaseTauntRequest request)
    {
        _conn.Send(new PurchaseTauntResponse
        {
            Result = PurchaseResult.Failed,
            CurrencyType = request.CurrencyType,
            CharacterType = request.CharacterType,
            TauntId = request.TauntId,
            Success = false,
            ResponseId = request.RequestId
        });
    }

    private void HandlePurchaseChatEmojiRequest(PurchaseChatEmojiRequest request)
    {
        _conn.Send(new PurchaseChatEmojiResponse
        {
            Result = PurchaseResult.Failed,
            CurrencyType = request.CurrencyType,
            EmojiID = request.EmojiID,
            Success = false,
            ResponseId = request.RequestId
        });
    }

    private static bool TryAddLoadout(PersistedAccountData account, CharacterType character)
    {
        if (!account.CharacterData.TryGetValue(character, out PersistedCharacterData characterData)
            || characterData.CharacterComponent.CharacterLoadouts.Count >= 10) // hardcoded on the client side too
        {
            return false;
        }

        List<CharacterLoadout> loadouts = characterData.CharacterComponent.CharacterLoadouts;
        loadouts.Add(new CharacterLoadout(
            new CharacterModInfo(),
            new CharacterAbilityVfxSwapInfo(),
            $"Loadout {loadouts.Count}",
            ModStrictness.AllModes));
        return true;
    }

    private void HandlePurchaseLoadoutSlotRequest(PurchaseLoadoutSlotRequest request)
    {
        PersistedAccountData account = null;
        if (request.Character == CharacterType.None
            || !_accounts.TryUpdate(
                _conn.AccountId,
                AccountParts.None,
                acc => TryAddLoadout(acc, request.Character),
                out account,
                request.Character))
        {
            _conn.Send(new PurchaseLoadoutSlotResponse
            {
                Character = request.Character,
                Success = false,
                ResponseId = request.RequestId
            });
            return;
        }

        _conn.Send(new PurchaseLoadoutSlotResponse
        {
            Character = request.Character,
            Success = true,
            ResponseId = request.RequestId
        });
        _conn.Send(new PlayerCharacterDataUpdateNotification
        {
            CharacterData = account.CharacterData[request.Character],
        });
        _conn.Send(new PlayerAccountDataUpdateNotification(account));
    }

    private void HandlePaymentMethodsRequest(PaymentMethodsRequest request)
    {
    }

    private void HandleStoreOpenedMessage(StoreOpenedMessage msg)
    {
    }
}
