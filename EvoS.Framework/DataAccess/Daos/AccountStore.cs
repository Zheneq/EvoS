using System;
using EvoS.Framework.Network.Static;

namespace EvoS.Framework.DataAccess.Daos
{
    /// <summary>Where <see cref="AccountDaoCached"/> keeps the accounts. Nothing else saves them.</summary>
    public interface AccountStore
    {
        PersistedAccountData GetAccount(long accountId);
        void CreateAccount(PersistedAccountData data);

        /// <summary>Stores the parts of the account, in one write.</summary>
        void Save(PersistedAccountData data, AccountParts parts);

        long GetUserCountWithLoginsSince(DateTime dateTime);
        long GetUserCount();
    }
}
