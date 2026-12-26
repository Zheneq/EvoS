using System;
using EvoS.Framework.Network.Static;

namespace EvoS.Framework.DataAccess.Daos
{
    /// <summary>
    /// The accounts. The ones it hands out are shared by every thread and never change: to change an account, use
    /// <see cref="TryUpdate"/> or <see cref="Update"/>, and use the account they return afterwards.
    /// </summary>
    public interface AccountDao
    {
        PersistedAccountData GetAccount(long accountId);
        void CreateAccount(PersistedAccountData data);

        /// <summary>
        /// Changes an account: runs <paramref name="change"/> on a copy, saves the changed parts in one write, and
        /// only then hands the new account out. The accounts handed out before do not change, and a save that throws
        /// changes nothing.
        /// </summary>
        /// <param name="parts">
        /// What <paramref name="change"/> may change. The rest is shared with the original and not saved; debug builds
        /// throw if it changes.
        /// </param>
        /// <param name="change">
        /// Returns whether to save. Runs under the account's lock: it must not send anything or touch another account.
        /// </param>
        /// <param name="account">The account as it is now, changed or not; null if there is none.</param>
        /// <param name="character">A character whose data it may change, besides <paramref name="parts"/>.</param>
        /// <returns>Whether the account was changed.</returns>
        bool TryUpdate(
            long accountId,
            AccountParts parts,
            Func<PersistedAccountData, bool> change,
            out PersistedAccountData account,
            CharacterType? character = null);

        /// <summary>As <see cref="TryUpdate"/>, for a change that is always saved.</summary>
        /// <returns>The account as it is now, or null if there is none.</returns>
        PersistedAccountData Update(
            long accountId,
            AccountParts parts,
            Action<PersistedAccountData> change,
            CharacterType? character = null)
        {
            TryUpdate(
                accountId,
                parts,
                account =>
                {
                    change(account);
                    return true;
                },
                out PersistedAccountData updated,
                character);
            return updated;
        }

        public long GetUserCountWithLoginsSince(DateTime dateTime)
        {
            return 0;
        }

        public long GetUserCount()
        {
            return 0;
        }
    }
}
