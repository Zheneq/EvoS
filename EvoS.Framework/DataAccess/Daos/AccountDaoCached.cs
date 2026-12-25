using System;
using System.Linq;
using System.Threading;
using BitFaster.Caching.Lru;
using EvoS.Framework.Network.Static;

namespace EvoS.Framework.DataAccess.Daos
{
    public class AccountDaoCached: AccountDao
    {
        private readonly AccountDao dao;
        
        private const int Capacity = 1024;
        private readonly FastConcurrentLru<long, PersistedAccountData> cache = new(Capacity);

        // Loads and saves of an account take its lock. Otherwise an account loaded before another thread's save could be
        // cached after it, and the next save would write the old values back.
        private readonly Lock[] locks = Enumerable.Range(0, 256).Select(_ => new Lock()).ToArray();

        public AccountDaoCached(AccountDao dao)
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
                if (!change(copy))
                {
                    return false;
                }

                Save(copy, character.HasValue ? parts | AccountParts.Characters : parts);
                account = copy;
                return true;
            }
        }

        public void Save(PersistedAccountData data, AccountParts parts)
        {
            lock (LockOf(data.AccountId))
            {
                data.UpdateDate = DateTime.UtcNow;
                dao.Save(data, parts);
                Cache(data);
            }
        }

        public void UpdateAccount(PersistedAccountData data)
        {
            lock (LockOf(data.AccountId))
            {
                data.UpdateDate = DateTime.UtcNow;
                dao.UpdateAccount(data);
                Cache(data);
            }
        }

        public void UpdateAccountComponent(PersistedAccountData data)
        {
            lock (LockOf(data.AccountId))
            {
                data.UpdateDate = DateTime.UtcNow;
                dao.UpdateAccountComponent(data);
                Cache(data);
            }
        }

        public void UpdateAdminComponent(PersistedAccountData data)
        {
            lock (LockOf(data.AccountId))
            {
                data.UpdateDate = DateTime.UtcNow;
                dao.UpdateAdminComponent(data);
                Cache(data);
            }
        }

        public void UpdateBankComponent(PersistedAccountData data)
        {
            lock (LockOf(data.AccountId))
            {
                data.UpdateDate = DateTime.UtcNow;
                dao.UpdateBankComponent(data);
                Cache(data);
            }
        }

        public void UpdateSocialComponent(PersistedAccountData data)
        {
            lock (LockOf(data.AccountId))
            {
                data.UpdateDate = DateTime.UtcNow;
                dao.UpdateSocialComponent(data);
                Cache(data);
            }
        }

        public void UpdateLastCharacter(PersistedAccountData data)
        {
            lock (LockOf(data.AccountId))
            {
                data.UpdateDate = DateTime.UtcNow;
                dao.UpdateLastCharacter(data);
                Cache(data);
            }
        }

        public void UpdateCharacterComponent(PersistedAccountData data, CharacterType characterType)
        {
            lock (LockOf(data.AccountId))
            {
                data.UpdateDate = DateTime.UtcNow;
                dao.UpdateCharacterComponent(data, characterType);
                Cache(data);
            }
        }

        public void UpdateExperienceComponent(PersistedAccountData data)
        {
            lock (LockOf(data.AccountId))
            {
                data.UpdateDate = DateTime.UtcNow;
                dao.UpdateExperienceComponent(data);
                Cache(data);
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