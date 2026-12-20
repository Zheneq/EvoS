using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using EvoS.Framework.DataAccess.Daos;

namespace EvoS.Framework.DataAccess.Mock
{
    /// <summary>Keeps registration codes in memory for the life of the process; the lookups answer as the Mongo DAO's do.</summary>
    public class RegistrationCodeMockDao: RegistrationCodeDao
    {
        private readonly ConcurrentDictionary<string, RegistrationCodeDao.RegistrationCodeEntry> _entries = new();

        private static bool IsIssued(RegistrationCodeDao.RegistrationCodeEntry entry) =>
            entry.State != RegistrationCodeDao.RegistrationState.Requested
            && entry.State != RegistrationCodeDao.RegistrationState.Declined;

        public RegistrationCodeDao.RegistrationCodeEntry Find(string code)
        {
            return _entries.GetValueOrDefault(code);
        }

        public List<RegistrationCodeDao.RegistrationCodeEntry> FindIssuedBefore(int limit, DateTime dateTime)
        {
            return _entries.Values
                .Where(entry => IsIssued(entry) && entry.IssuedAt < dateTime)
                .OrderByDescending(entry => entry.IssuedAt)
                .Take(limit)
                .ToList();
        }

        public List<RegistrationCodeDao.RegistrationCodeEntry> FindAllIssued(int limit, int offset)
        {
            return _entries.Values
                .Where(IsIssued)
                .OrderByDescending(entry => entry.IssuedAt)
                .Skip(offset)
                .Take(limit)
                .ToList();
        }

        public List<RegistrationCodeDao.RegistrationCodeEntry> FindByState(RegistrationCodeDao.RegistrationState state, int limit)
        {
            return _entries.Values
                .Where(entry => entry.State == state)
                .OrderByDescending(entry => entry.RequestedAt)
                .Take(limit)
                .ToList();
        }

        public RegistrationCodeDao.RegistrationCodeEntry FindLatestByDiscordUser(ulong discordUserId)
        {
            return _entries.Values
                .Where(entry => entry.DiscordUserId == discordUserId)
                .OrderByDescending(entry => entry.RequestedAt)
                .FirstOrDefault();
        }

        public RegistrationCodeDao.RegistrationCodeEntry FindRequestByDiscordUser(ulong discordUserId, string username)
        {
            return _entries.Values
                .Where(entry => entry.DiscordUserId == discordUserId && entry.IssuedTo == username)
                .OrderByDescending(entry => entry.RequestedAt)
                .FirstOrDefault();
        }

        public List<RegistrationCodeDao.RegistrationCodeEntry> FindUsedByDiscordUser(ulong discordUserId, int limit)
        {
            return _entries.Values
                .Where(entry => entry.DiscordUserId == discordUserId && entry.IsUsed)
                .OrderBy(entry => entry.UsedAt)
                .Take(limit)
                .ToList();
        }

        public void Save(RegistrationCodeDao.RegistrationCodeEntry entry)
        {
            _entries[entry.Code] = entry;
        }
    }
}
