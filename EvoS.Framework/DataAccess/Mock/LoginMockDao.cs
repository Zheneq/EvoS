using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using EvoS.Framework.Auth;
using EvoS.Framework.DataAccess.Daos;

namespace EvoS.Framework.DataAccess.Mock
{
    /// <summary>Keeps login entries in memory for the life of the process; the lookups answer as the Mongo DAO's do.</summary>
    public class LoginMockDao: LoginDao
    {
        private readonly ConcurrentDictionary<long, LoginDao.LoginEntry> _entries = new();

        LoginDao.LoginEntry LoginDao.Find(string username)
        {
            return _entries.Values.FirstOrDefault(entry => entry.Username == username);
        }

        LoginDao.LoginEntry LoginDao.Find(long accountId)
        {
            return _entries.GetValueOrDefault(accountId);
        }

        // As the Mongo DAO's case-insensitive regex over the escaped name: a substring, ignoring case
        List<LoginDao.LoginEntry> LoginDao.FindRegex(string username)
        {
            return _entries.Values
                .Where(entry => entry.Username.Contains(username, StringComparison.OrdinalIgnoreCase))
                .OrderBy(entry => entry.AccountId)
                .ToList();
        }

        public LoginDao.LoginEntry FindByLinkedAccount(LinkedAccount account)
        {
            return _entries.Values.FirstOrDefault(entry => entry.LinkedAccounts.Any(account.IsSame));
        }

        List<LoginDao.LoginEntry> LoginDao.FindAll()
        {
            return _entries.Values.OrderBy(entry => entry.AccountId).ToList();
        }

        void LoginDao.Save(LoginDao.LoginEntry entry)
        {
            _entries[entry.AccountId] = entry;
        }
    }
}
