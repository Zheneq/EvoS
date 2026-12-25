using System;
using EvoS.Framework.Network.Static;

namespace EvoS.Framework.DataAccess.Daos
{
    public interface AccountDao
    {
        PersistedAccountData GetAccount(long accountId);
        void CreateAccount(PersistedAccountData data);
        void UpdateAccount(PersistedAccountData data);

        /// <summary>
        /// Changes an account: runs <paramref name="change"/> on a copy, saves the changed parts in one write, and
        /// only then hands the new account out. The accounts handed out before do not change, and a save that throws
        /// changes nothing.
        /// </summary>
        /// <param name="parts">What <paramref name="change"/> may change. The rest is shared with the original.</param>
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
            CharacterType? character = null)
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

            copy.UpdateDate = DateTime.UtcNow;
            Save(copy, character.HasValue ? parts | AccountParts.Characters : parts);
            account = copy;
            return true;
        }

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

        /// <summary>Stores the parts of the account, in one write.</summary>
        void Save(PersistedAccountData data, AccountParts parts)
        {
            UpdateAccount(data);
        }

        void UpdateAccountComponent(PersistedAccountData data)
        {
            UpdateAccount(data);
        }

        void UpdateAdminComponent(PersistedAccountData data)
        {
            UpdateAccount(data);
        }

        void UpdateBankComponent(PersistedAccountData data)
        {
            UpdateAccount(data);
        }

        void UpdateSocialComponent(PersistedAccountData data)
        {
            UpdateAccount(data);
        }

        void UpdateLastCharacter(PersistedAccountData data)
        {
            UpdateAccount(data);
        }

        void UpdateCharacterComponent(PersistedAccountData data, CharacterType characterType)
        {
            UpdateAccount(data);
        }

        public void UpdateExperienceComponent(PersistedAccountData data)
        {
            UpdateAccount(data);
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