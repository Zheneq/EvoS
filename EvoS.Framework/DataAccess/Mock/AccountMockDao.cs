using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;

namespace EvoS.Framework.DataAccess.Mock
{
    /// <summary>
    /// Keeps accounts in memory for the life of the process. Stores and returns the instances it is given, which nobody
    /// changes once they are stored (<see cref="AccountDao.TryUpdate"/>).
    /// </summary>
    public class AccountMockDao: AccountStore
    {
        private readonly ConcurrentDictionary<long, PersistedAccountData> _accounts = new();

        public PersistedAccountData GetAccount(long accountId)
        {
            return _accounts.GetValueOrDefault(accountId);
        }

        public void CreateAccount(PersistedAccountData data)
        {
            _accounts[data.AccountId] = data;
        }

        public void Save(PersistedAccountData data, AccountParts parts)
        {
            _accounts[data.AccountId] = data;
        }

        public long GetUserCountWithLoginsSince(DateTime dateTime)
        {
            return _accounts.Values.Count(account => account.AdminComponent?.LastLogin >= dateTime);
        }

        public long GetUserCount()
        {
            return _accounts.Count;
        }
    }
}
