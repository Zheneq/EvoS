using System;
using System.Linq;
using System.Threading;
using BitFaster.Caching.Lru;
using EvoS.Framework.Network.Static;

namespace EvoS.Framework.DataAccess.Daos
{
    public class AccountDaoCached: AccountDao
    {
        private readonly AccountStore dao;
        
        private const int Capacity = 1024;
        private readonly FastConcurrentLru<long, PersistedAccountData> cache = new(Capacity);

        // Loads and changes of an account take its lock. Otherwise an account loaded before another thread's change could be
        // cached after it, and the next change would write the old values back.
        private readonly Lock[] locks = Enumerable.Range(0, 256).Select(_ => new Lock()).ToArray();

        public AccountDaoCached(AccountStore dao)
        {
            this.dao = dao;
        }

        private Lock LockOf(long accountId) => locks[(ulong)accountId % (ulong)locks.Length];

        private void Cache(PersistedAccountData account)
        {
            cache.AddOrUpdate(account.AccountId, account);
        }

        public PersistedAccountData GetAccount(long accountId)
        {
            if (cache.TryGet(accountId, out var account))
            {
                return account;
            }

            lock (LockOf(accountId))
            {
                if (cache.TryGet(accountId, out account))
                {
                    return account;
                }

                var nonCachedAccount = dao.GetAccount(accountId);
                if (nonCachedAccount != null)
                {
                    Cache(nonCachedAccount);
                }
                return nonCachedAccount;
            }
        }

        public void CreateAccount(PersistedAccountData data)
        {
            lock (LockOf(data.AccountId))
            {
                dao.CreateAccount(data);
                Cache(data);
            }
        }

        public bool TryUpdate(
            long accountId,
            AccountParts parts,
            Func<PersistedAccountData, bool> change,
            out PersistedAccountData account,
            CharacterType? character = null)
        {
            lock (LockOf(accountId))
            {
                account = GetAccount(accountId);
                if (account is null)
                {
                    return false;
                }

                PersistedAccountData copy = AccountCopy.Of(account, parts, character);
#if DEBUG
                byte[] undeclared = AccountCopy.Undeclared(copy, parts, character);
#endif
                bool changed = change(copy);
#if DEBUG
                // Even if the change is refused: what it did not declare is shared with the accounts handed out before
                AccountCopy.CheckUndeclared(undeclared, copy, parts, character);
#endif
                if (!changed)
                {
                    return false;
                }

                copy.UpdateDate = DateTime.UtcNow;
                dao.Save(copy, character.HasValue ? parts | AccountParts.Characters : parts);
                Cache(copy);
                account = copy;
                return true;
            }
        }

        public long GetUserCountWithLoginsSince(DateTime dateTime)
        {
            return dao.GetUserCountWithLoginsSince(dateTime);
        }

        public long GetUserCount()
        {
            return dao.GetUserCount();
        }
    }
}
