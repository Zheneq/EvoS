using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;

namespace Tests.Lib;

/// <summary>
/// An account store to put behind <see cref="AccountDaoCached"/> that keeps and hands out copies, as the database does:
/// what a test reads from it is what was saved. A save writes only the parts it names.
/// </summary>
public class CopyingAccountStore : AccountDao
{
    private const AccountParts AllParts = AccountParts.Account | AccountParts.Admin | AccountParts.Bank
        | AccountParts.Social | AccountParts.Experience | AccountParts.Characters | AccountParts.ApiKey;

    private readonly Dictionary<long, PersistedAccountData> _accounts = [];

    // Run before the store is read or written, outside its lock; one that throws fails the read or the save
    public Action OnRead { get; set; } = delegate { };
    public Action OnSave { get; set; } = delegate { };

    public int Saves { get; private set; }

    public PersistedAccountData? GetAccount(long accountId)
    {
        PersistedAccountData? account;
        lock (_accounts)
        {
            account = _accounts.TryGetValue(accountId, out PersistedAccountData? stored)
                ? AccountCopy.Of(stored, AllParts)
                : null;
        }
        OnRead();
        return account;
    }

    public void CreateAccount(PersistedAccountData data)
    {
        lock (_accounts)
        {
            _accounts[data.AccountId] = AccountCopy.Of(data, AllParts);
        }
    }

    public void UpdateAccount(PersistedAccountData data)
    {
        OnSave();
        CreateAccount(data);
    }

    public void Save(PersistedAccountData data, AccountParts parts)
    {
        OnSave();
        lock (_accounts)
        {
            PersistedAccountData saved = AccountCopy.Of(data, parts);
            PersistedAccountData stored = _accounts[data.AccountId];
            if (parts.HasFlag(AccountParts.Account)) stored.AccountComponent = saved.AccountComponent;
            if (parts.HasFlag(AccountParts.Admin)) stored.AdminComponent = saved.AdminComponent;
            if (parts.HasFlag(AccountParts.Bank)) stored.BankComponent = saved.BankComponent;
            if (parts.HasFlag(AccountParts.Social)) stored.SocialComponent = saved.SocialComponent;
            if (parts.HasFlag(AccountParts.Experience)) stored.ExperienceComponent = saved.ExperienceComponent;
            if (parts.HasFlag(AccountParts.Characters)) stored.CharacterData = saved.CharacterData;
            if (parts.HasFlag(AccountParts.ApiKey)) stored.ApiKey = saved.ApiKey;
            Saves++;
        }
    }
}
