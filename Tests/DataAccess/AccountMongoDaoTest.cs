using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Mongo;
using EvoS.Framework.Network.Static;
using Tests.Lib;

namespace Tests.DataAccess;

/// <summary>Tests for <see cref="AccountMongoDao"/> on a real database (<see cref="DbTestFramework"/>).</summary>
public class AccountMongoDaoTest
{
    private readonly AccountMongoDao _accounts = new();

    private static PersistedAccountData MakeAccount(long accountId)
    {
        PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, "mongo", 1500, 0, "elo");
        account.CharacterData = new Dictionary<CharacterType, PersistedCharacterData>
        {
            { CharacterType.Archer, new PersistedCharacterData(CharacterType.Archer) }
        };
        return account;
    }

    private static void ChangeEverything(PersistedAccountData account)
    {
        account.AccountComponent.SelectedTitleID = 7;
        account.AdminComponent.Locked = true;
        account.BankComponent.SetValue(new CurrencyData { Type = CurrencyType.ISO, Amount = 7 });
        account.SocialComponent.Block(7);
        account.ExperienceComponent.Wins = 7;
        account.CharacterData[CharacterType.Archer].CharacterComponent.LastSelectedLoadout = 7;
        account.ApiKey = "seven";
    }

    private static AccountParts ChangedParts(PersistedAccountData account)
    {
        AccountParts parts = AccountParts.None;
        if (account.AccountComponent.SelectedTitleID == 7) parts |= AccountParts.Account;
        if (account.AdminComponent.Locked) parts |= AccountParts.Admin;
        if (account.BankComponent.GetCurrentAmount(CurrencyType.ISO) == 7) parts |= AccountParts.Bank;
        if (account.SocialComponent.IsBlocked(7)) parts |= AccountParts.Social;
        if (account.ExperienceComponent.Wins == 7) parts |= AccountParts.Experience;
        if (account.CharacterData[CharacterType.Archer].CharacterComponent.LastSelectedLoadout == 7) parts |= AccountParts.Characters;
        if (account.ApiKey == "seven") parts |= AccountParts.ApiKey;
        return parts;
    }

    [Theory]
    [InlineData(AccountParts.Account)]
    [InlineData(AccountParts.Admin)]
    [InlineData(AccountParts.Bank)]
    [InlineData(AccountParts.Social)]
    [InlineData(AccountParts.Experience)]
    [InlineData(AccountParts.Characters)]
    [InlineData(AccountParts.ApiKey)]
    [InlineData(AccountParts.Account | AccountParts.Bank)]
    public void Save_OnlyTheNamedParts(AccountParts parts)
    {
        PersistedAccountData account = MakeAccount(TestIds.Next());
        _accounts.CreateAccount(account);
        ChangeEverything(account);

        _accounts.Save(account, parts);

        Assert.Equal(parts, ChangedParts(_accounts.GetAccount(account.AccountId)));
    }
}
