using EvoS.DirectoryServer;
using EvoS.DirectoryServer.Account;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

public class PatchAccountDataTest : EvosTest
{
    private const int DeveloperTitleId = 26;

    public PatchAccountDataTest(ITestOutputHelper output) : base(output)
    {
    }

    private static PersistedAccountData MakePatchedAccount()
    {
        PersistedAccountData account = AccountManager.CreateAccount(1234, "patchtest");
        DirectoryServer.PatchAccountData(account);
        return account;
    }

    [Fact]
    public void PatchingIsIdempotent()
    {
        PersistedAccountData account = MakePatchedAccount();
        Assert.False(DirectoryServer.PatchAccountData(account));
    }

    [Fact]
    public void PatchingReportsChangeAndRestoresPlaceholderCharacters()
    {
        PersistedAccountData account = MakePatchedAccount();

        account.CharacterData.Remove(CharacterType.PendingWillFill);

        Assert.True(DirectoryServer.PatchAccountData(account));
        Assert.True(account.CharacterData.ContainsKey(CharacterType.PendingWillFill));
        Assert.NotEmpty(account.CharacterData[CharacterType.PendingWillFill].CharacterComponent.CharacterLoadouts);
    }

    [Fact]
    public void NewAccountHasNoneCharacterWithoutPatching()
    {
        PersistedAccountData account = AccountManager.CreateAccount(1234, "patchtest");

        Assert.True(account.CharacterData.ContainsKey(CharacterType.None));
        Assert.Empty(account.CharacterData[CharacterType.None].CharacterComponent.CharacterLoadouts);
    }

    [Fact]
    public void PatchingAddsNoneCharacter()
    {
        PersistedAccountData account = MakePatchedAccount();

        account.CharacterData.Remove(CharacterType.None);

        Assert.True(DirectoryServer.PatchAccountData(account));
        Assert.True(account.CharacterData.ContainsKey(CharacterType.None));
        Assert.Empty(account.CharacterData[CharacterType.None].CharacterComponent.CharacterLoadouts);
    }

    [Fact]
    public void PatchingReportsChangeWhenLoadoutsAreMissing()
    {
        PersistedAccountData account = MakePatchedAccount();

        account.CharacterData[CharacterType.TestFreelancer1].CharacterComponent.CharacterLoadouts.Clear();

        Assert.True(DirectoryServer.PatchAccountData(account));
        Assert.NotEmpty(account.CharacterData[CharacterType.TestFreelancer1].CharacterComponent.CharacterLoadouts);
    }

    [Fact]
    public void PatchingHealsDuplicatedUnlockIds()
    {
        PersistedAccountData account = MakePatchedAccount();

        account.AccountComponent.UnlockedTitleIDs.Add(DeveloperTitleId);
        account.AccountComponent.UnlockedTitleIDs.Add(DeveloperTitleId);
        account.AccountComponent.UnlockedBannerIDs.Add(account.AccountComponent.UnlockedBannerIDs[0]);
        account.AccountComponent.UnlockedOverconIDs.Add(account.AccountComponent.UnlockedOverconIDs[0]);

        Assert.True(DirectoryServer.PatchAccountData(account));

        Assert.Equal(account.AccountComponent.UnlockedTitleIDs.Count, account.AccountComponent.UnlockedTitleIDs.Distinct().Count());
        Assert.Equal(account.AccountComponent.UnlockedBannerIDs.Count, account.AccountComponent.UnlockedBannerIDs.Distinct().Count());
        Assert.Equal(account.AccountComponent.UnlockedOverconIDs.Count, account.AccountComponent.UnlockedOverconIDs.Distinct().Count());

        Assert.False(DirectoryServer.PatchAccountData(account));
    }

    [Fact]
    public void PatchingResetsInvalidLastSkin()
    {
        PersistedAccountData account = MakePatchedAccount();

        // valid for BattleMonk, but Fill only has one pattern per skin
        CharacterVisualInfo skin = new CharacterVisualInfo(1, 1, 0);
        account.CharacterData[CharacterType.PendingWillFill].CharacterComponent.LastSkin = skin;
        account.CharacterData[CharacterType.BattleMonk].CharacterComponent.LastSkin = skin;

        Assert.True(DirectoryServer.PatchAccountData(account));
        Assert.True(account.CharacterData[CharacterType.PendingWillFill].CharacterComponent.LastSkin.IsDefaultSelection());
        Assert.Equal(skin, account.CharacterData[CharacterType.BattleMonk].CharacterComponent.LastSkin);

        Assert.False(DirectoryServer.PatchAccountData(account));
    }

    [Fact]
    public void DeveloperTitleIsNotDuplicated()
    {
        PersistedAccountData account = MakePatchedAccount();

        account.AccountComponent.SetIsDev(true);
        DirectoryServer.PatchAccountData(account);
        DirectoryServer.PatchAccountData(account);

        Assert.Equal(1, account.AccountComponent.UnlockedTitleIDs.Count(t => t == DeveloperTitleId));
    }

    // Through the account DAO as on login, which checks in debug builds that only the parts it declares are patched
    [Fact]
    public void PatchAccount_SavesWhatItPatches_OnlyOnce()
    {
        PersistedAccountData account = AccountManager.CreateAccount(1234, "patchtest");
        account.SocialComponent.BlockedAccounts = null;
        account.CharacterData.Remove(CharacterType.PendingWillFill);
        int loadingScreen = account.AccountComponent.UnlockedLoadingScreenBackgroundIdsToActivatedState.Keys.First();
        account.AccountComponent.UnlockedLoadingScreenBackgroundIdsToActivatedState[loadingScreen] = false;
        CopyingAccountStore store = new();
        store.CreateAccount(account);
        AccountDaoCached accounts = new(store);

        DirectoryServer.PatchAccount(accounts, account.AccountId);

        PersistedAccountData stored = store.GetAccount(account.AccountId)!;
        Assert.NotNull(stored.SocialComponent.BlockedAccounts);
        Assert.NotEmpty(stored.CharacterData[CharacterType.PendingWillFill].CharacterComponent.CharacterLoadouts);
        Assert.False(stored.AccountComponent.UnlockedLoadingScreenBackgroundIdsToActivatedState[loadingScreen]);
        Assert.Equal(1, store.Saves);

        DirectoryServer.PatchAccount(accounts, account.AccountId);
        Assert.Equal(1, store.Saves);
    }
}
