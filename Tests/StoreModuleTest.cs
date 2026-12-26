using System;
using System.Collections.Generic;
using System.Linq;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Store;
using EvoS.DirectoryServer.Inventory;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

public class StoreModuleTest : EvosTest
{
    private readonly TestLobby _lobby = new();

    public StoreModuleTest(ITestOutputHelper output) : base(output)
    {
    }

    private (StoreModule module, RecordingClientConnection conn, CapturingRegistry registry)
        MakeModule(long accountId)
    {
        var conn = _lobby.Connect(accountId);
        var module = _lobby.StoreModule(conn);
        var registry = new CapturingRegistry();
        module.Register(registry);
        return (module, conn, registry);
    }

    private static PersistedAccountData MakeAccount(long accountId, int freecurrencyAmount = 0)
    {
        var account = new PersistedAccountData
        {
            AccountId = accountId,
            AccountComponent = new AccountComponent(),
            BankComponent = new BankComponent(new List<CurrencyData>()),
            CharacterData = new Dictionary<CharacterType, PersistedCharacterData>(),
        };

        if (freecurrencyAmount > 0)
        {
            account.BankComponent.CurrentAmounts.SetValue(new CurrencyData
            {
                Type = CurrencyType.FreelancerCurrency,
                Amount = freecurrencyAmount,
            });
        }

        DB.Get().AccountDao.CreateAccount(account);
        return account;
    }

    private static PersistedAccountData GetAccount(long accountId)
    {
        return DB.Get().AccountDao.GetAccount(accountId);
    }

    // --- Banner emblem (foreground) ---

    [Fact]
    public void EmblemPurchase_SufficientFunds_UnlocksAndDeducts()
    {
        const int bannerId = 376; // cost = 300 from InventoryManager
        long accountId = TestIds.Next();
        int cost = InventoryManager.GetBannerCost(bannerId);
        MakeAccount(accountId, freecurrencyAmount: cost + 100);
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new PurchaseBannerForegroundRequest
        {
            BannerForegroundId = bannerId,
            CurrencyType = CurrencyType.FreelancerCurrency,
            RequestId = 1
        });

        // Exactly 2 messages: success response + account update notification
        Assert.Equal(2, conn.Sent.Count);
        var purchase = Assert.IsType<PurchaseBannerForegroundResponse>(conn.Sent[0]);
        Assert.Equal(PurchaseResult.Success, purchase.Result);
        Assert.Equal(bannerId, purchase.BannerForegroundId);
        Assert.IsType<PlayerAccountDataUpdateNotification>(conn.Sent[1]);

        // Banner added, balance reduced
        PersistedAccountData updated = GetAccount(accountId);
        Assert.Contains(bannerId, updated.AccountComponent.UnlockedBannerIDs);
        Assert.Equal(100, updated.BankComponent.CurrentAmounts.GetCurrentAmount(CurrencyType.FreelancerCurrency));
    }

    [Fact]
    public void EmblemPurchase_InsufficientFunds_FailedResponseOnly()
    {
        const int bannerId = 376; // cost = 300
        long accountId = TestIds.Next();
        int cost = InventoryManager.GetBannerCost(bannerId);
        MakeAccount(accountId, freecurrencyAmount: cost - 1); // one short
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new PurchaseBannerForegroundRequest
        {
            BannerForegroundId = bannerId,
            CurrencyType = CurrencyType.FreelancerCurrency,
            RequestId = 2
        });

        // Only 1 message: failed response
        Assert.Single(conn.Sent);
        var purchase = Assert.IsType<PurchaseBannerForegroundResponse>(conn.Sent[0]);
        Assert.Equal(PurchaseResult.Failed, purchase.Result);

        // No banner added, no deduction
        PersistedAccountData updated = GetAccount(accountId);
        Assert.DoesNotContain(bannerId, updated.AccountComponent.UnlockedBannerIDs);
        Assert.Equal(cost - 1, updated.BankComponent.CurrentAmounts.GetCurrentAmount(CurrencyType.FreelancerCurrency));
    }

    // The unlock and the price are one write: without it the player has neither lost the money nor got the banner
    [Fact]
    public void BannerPurchase_SaveFails_FailedResponseOnly()
    {
        const int bannerId = 376;
        int cost = InventoryManager.GetBannerCost(bannerId);
        PersistedAccountData account = MakeAccount(TestIds.Next(), freecurrencyAmount: cost);
        CopyingAccountStore store = new();
        store.CreateAccount(account);
        store.OnSave = () => throw new InvalidOperationException("no database (test)");
        AccountDaoCached accounts = new(store);
        RecordingClientConnection conn = _lobby.Connect(account.AccountId);
        CapturingRegistry registry = new();
        _lobby.StoreModule(conn, accounts).Register(registry);

        registry.Dispatch(new PurchaseBannerBackgroundRequest
        {
            BannerBackgroundId = bannerId,
            CurrencyType = CurrencyType.FreelancerCurrency,
        });

        var purchase = Assert.IsType<PurchaseBannerBackgroundResponse>(Assert.Single(conn.Sent));
        Assert.Equal(PurchaseResult.Failed, purchase.Result);
        PersistedAccountData after = accounts.GetAccount(account.AccountId);
        Assert.DoesNotContain(bannerId, after.AccountComponent.UnlockedBannerIDs);
        Assert.Equal(cost, after.BankComponent.CurrentAmounts.GetCurrentAmount(CurrencyType.FreelancerCurrency));
    }

    // --- Loadout slot purchase ---

    [Fact]
    public void LoadoutSlotPurchase_BelowCap_AddsLoadoutAndSendsResponses()
    {
        long accountId = TestIds.Next();
        MakeAccount(accountId);
        // Add character data with 1 loadout
        PersistedAccountData account = GetAccount(accountId);
        var charData = new PersistedCharacterData(CharacterType.Scoundrel);
        charData.CharacterComponent.CharacterLoadouts.Add(
            new CharacterLoadout(new CharacterModInfo(), new CharacterAbilityVfxSwapInfo(), "Loadout 0", ModStrictness.AllModes));
        account.CharacterData[CharacterType.Scoundrel] = charData;
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new PurchaseLoadoutSlotRequest
        {
            Character = CharacterType.Scoundrel,
            RequestId = 3
        });

        // 3 messages: PurchaseLoadoutSlotResponse (Success), PlayerCharacterDataUpdateNotification, PlayerAccountDataUpdateNotification
        Assert.Equal(3, conn.Sent.Count);
        var purchase = Assert.IsType<PurchaseLoadoutSlotResponse>(conn.Sent[0]);
        Assert.True(purchase.Success);
        Assert.IsType<PlayerCharacterDataUpdateNotification>(conn.Sent[1]);
        Assert.IsType<PlayerAccountDataUpdateNotification>(conn.Sent[2]);

        // Loadout was added
        PersistedAccountData updated = GetAccount(accountId);
        Assert.Equal(2, updated.CharacterData[CharacterType.Scoundrel].CharacterComponent.CharacterLoadouts.Count);
    }

    [Fact]
    public void LoadoutSlotPurchase_AtCap_FailedResponseOnly()
    {
        long accountId = TestIds.Next();
        MakeAccount(accountId);
        // Add character data with exactly 10 loadouts
        PersistedAccountData account = GetAccount(accountId);
        var charData = new PersistedCharacterData(CharacterType.Scoundrel);
        for (int i = 0; i < 10; i++)
        {
            charData.CharacterComponent.CharacterLoadouts.Add(
                new CharacterLoadout(new CharacterModInfo(), new CharacterAbilityVfxSwapInfo(), $"Loadout {i}", ModStrictness.AllModes));
        }
        account.CharacterData[CharacterType.Scoundrel] = charData;
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new PurchaseLoadoutSlotRequest
        {
            Character = CharacterType.Scoundrel,
            RequestId = 4
        });

        // Only 1 message: failed response
        Assert.Single(conn.Sent);
        var purchase = Assert.IsType<PurchaseLoadoutSlotResponse>(conn.Sent[0]);
        Assert.False(purchase.Success);

        // No loadout added
        PersistedAccountData updated = GetAccount(accountId);
        Assert.Equal(10, updated.CharacterData[CharacterType.Scoundrel].CharacterComponent.CharacterLoadouts.Count);
    }

    [Fact]
    public void LoadoutSlotPurchase_NoneCharacter_FailedResponseOnly()
    {
        long accountId = TestIds.Next();
        MakeAccount(accountId);
        PersistedAccountData account = GetAccount(accountId);
        account.CharacterData[CharacterType.None] = new PersistedCharacterData(CharacterType.None);
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new PurchaseLoadoutSlotRequest
        {
            Character = CharacterType.None,
            RequestId = 10
        });

        // Only 1 message: failed response
        Assert.Single(conn.Sent);
        var purchase = Assert.IsType<PurchaseLoadoutSlotResponse>(conn.Sent[0]);
        Assert.False(purchase.Success);

        // No loadout added
        PersistedAccountData updated = GetAccount(accountId);
        Assert.Empty(updated.CharacterData[CharacterType.None].CharacterComponent.CharacterLoadouts);
    }

    // --- Ability VFX ---

    [Fact]
    public void AbilityVfxPurchase_NoneCharacter_FailedResponseOnly()
    {
        const int vfxId = 200;
        const int abilityId = 0;
        long accountId = TestIds.Next();
        int funds = InventoryManager.GetVfxCost(vfxId, abilityId) + 100;
        MakeAccount(accountId, freecurrencyAmount: funds);
        PersistedAccountData account = GetAccount(accountId);
        account.CharacterData[CharacterType.None] = new PersistedCharacterData(CharacterType.None);
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new PurchaseAbilityVfxRequest
        {
            CharacterType = CharacterType.None,
            AbilityId = abilityId,
            VfxId = vfxId,
            CurrencyType = CurrencyType.FreelancerCurrency,
            RequestId = 11
        });

        // Only 1 message: failed response
        Assert.Single(conn.Sent);
        var purchase = Assert.IsType<PurchaseAbilityVfxResponse>(conn.Sent[0]);
        Assert.Equal(PurchaseResult.Failed, purchase.Result);

        // No vfx added, no deduction
        PersistedAccountData updated = GetAccount(accountId);
        Assert.Empty(updated.CharacterData[CharacterType.None].CharacterComponent.AbilityVfxSwaps);
        Assert.Equal(funds, updated.BankComponent.CurrentAmounts.GetCurrentAmount(CurrencyType.FreelancerCurrency));
    }

    [Fact]
    public void AbilityVfxPurchase_SufficientFunds_UnlocksAndDeducts()
    {
        const int vfxId = 200;
        const int abilityId = 0;
        PersistedAccountData account = MakeAccount(
            TestIds.Next(), freecurrencyAmount: InventoryManager.GetVfxCost(vfxId, abilityId) + 100);
        account.CharacterData[CharacterType.Scoundrel] = new PersistedCharacterData(CharacterType.Scoundrel);
        CopyingAccountStore store = new();
        store.CreateAccount(account);
        RecordingClientConnection conn = _lobby.Connect(account.AccountId);
        CapturingRegistry registry = new();
        _lobby.StoreModule(conn, new AccountDaoCached(store)).Register(registry);

        registry.Dispatch(new PurchaseAbilityVfxRequest
        {
            CharacterType = CharacterType.Scoundrel,
            AbilityId = abilityId,
            VfxId = vfxId,
            CurrencyType = CurrencyType.FreelancerCurrency,
        });

        Assert.Equal(PurchaseResult.Success, Assert.IsType<PurchaseAbilityVfxResponse>(conn.Sent[0]).Result);
        PersistedAccountData stored = store.GetAccount(account.AccountId)!;
        PlayerAbilityVfxSwapData bought = Assert.Single(
            stored.CharacterData[CharacterType.Scoundrel].CharacterComponent.AbilityVfxSwaps);
        Assert.Equal((abilityId, vfxId), (bought.AbilityId, bought.AbilityVfxSwapID));
        Assert.Equal(100, stored.BankComponent.CurrentAmounts.GetCurrentAmount(CurrencyType.FreelancerCurrency));
    }

    // --- Stub purchases ---

    [Fact]
    public void PurchaseMod_SendsFailedResponse()
    {
        long accountId = TestIds.Next();
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new PurchaseModRequest
        {
            Character = CharacterType.Scoundrel,
            UnlockData = new PlayerModData(),
            RequestId = 5
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<PurchaseModResponse>(conn.Sent[0]);
        Assert.False(response.Success);
    }

    [Fact]
    public void PurchaseTitle_SendsFailedResponse()
    {
        long accountId = TestIds.Next();
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new PurchaseTitleRequest
        {
            TitleId = 1,
            CurrencyType = CurrencyType.FreelancerCurrency,
            RequestId = 6
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<PurchaseTitleResponse>(conn.Sent[0]);
        Assert.Equal(PurchaseResult.Failed, response.Result);
    }

    [Fact]
    public void PurchaseTaunt_SendsFailedResponse()
    {
        long accountId = TestIds.Next();
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new PurchaseTauntRequest
        {
            CharacterType = CharacterType.Scoundrel,
            TauntId = 1,
            CurrencyType = CurrencyType.FreelancerCurrency,
            RequestId = 7
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<PurchaseTauntResponse>(conn.Sent[0]);
        Assert.Equal(PurchaseResult.Failed, response.Result);
    }

    [Fact]
    public void PurchaseChatEmoji_SendsFailedResponse()
    {
        long accountId = TestIds.Next();
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new PurchaseChatEmojiRequest
        {
            EmojiID = 1,
            CurrencyType = CurrencyType.FreelancerCurrency,
            RequestId = 8
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<PurchaseChatEmojiResponse>(conn.Sent[0]);
        Assert.Equal(PurchaseResult.Failed, response.Result);
    }

    [Fact]
    public void PurchaseInventoryItem_SendsFailedResponse()
    {
        long accountId = TestIds.Next();
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new PurchaseInventoryItemRequest
        {
            InventoryItemID = 1,
            CurrencyType = CurrencyType.FreelancerCurrency,
            RequestId = 9
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<PurchaseInventoryItemResponse>(conn.Sent[0]);
        Assert.Equal(PurchaseResult.Failed, response.Result);
    }
}
