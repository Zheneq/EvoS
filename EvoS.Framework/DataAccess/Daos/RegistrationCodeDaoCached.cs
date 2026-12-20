using System;
using System.Collections.Generic;
using System.Linq;
using BitFaster.Caching.Lru;

namespace EvoS.Framework.DataAccess.Daos
{
    public class RegistrationCodeDaoCached: RegistrationCodeDao
    {
        private readonly RegistrationCodeDao dao;
    
        private const int Capacity = 128;
        private readonly FastConcurrentLru<string, RegistrationCodeDao.RegistrationCodeEntry> cache = new(Capacity);

        public RegistrationCodeDaoCached(RegistrationCodeDao dao)
        {
            this.dao = dao;
        }

        private void Cache(RegistrationCodeDao.RegistrationCodeEntry entry)
        {
            cache.AddOrUpdate(entry.Code, entry);
        }

        public RegistrationCodeDao.RegistrationCodeEntry Find(string code)
        {
            if (cache.TryGet(code, out var entry))
            {
                return entry;
            }

            var nonCachedEntry = dao.Find(code);
            if (nonCachedEntry != null)
            {
                Cache(nonCachedEntry);
            }
            return nonCachedEntry;
        }

        public List<RegistrationCodeDao.RegistrationCodeEntry> FindIssuedBefore(int limit, DateTime dateTime)
        {
            List<RegistrationCodeDao.RegistrationCodeEntry> daoEntries = dao.FindIssuedBefore(limit, dateTime);
            daoEntries.ForEach(Cache);
            return daoEntries;
        }

        public List<RegistrationCodeDao.RegistrationCodeEntry> FindAllIssued(int limit, int offset)
        {
            List<RegistrationCodeDao.RegistrationCodeEntry> daoEntries = dao.FindAllIssued(limit, offset);
            daoEntries.ForEach(Cache);
            return daoEntries;
        }

        public List<RegistrationCodeDao.RegistrationCodeEntry> FindByState(RegistrationCodeDao.RegistrationState state, int limit)
        {
            List<RegistrationCodeDao.RegistrationCodeEntry> daoEntries = dao.FindByState(state, limit);
            daoEntries.ForEach(Cache);
            return daoEntries;
        }

        public RegistrationCodeDao.RegistrationCodeEntry FindLatestByDiscordUser(ulong discordUserId)
        {
            RegistrationCodeDao.RegistrationCodeEntry entry = dao.FindLatestByDiscordUser(discordUserId);
            if (entry != null)
            {
                Cache(entry);
            }
            return entry;
        }

        public RegistrationCodeDao.RegistrationCodeEntry FindRequestByDiscordUser(ulong discordUserId, string username)
        {
            RegistrationCodeDao.RegistrationCodeEntry entry = dao.FindRequestByDiscordUser(discordUserId, username);
            if (entry != null)
            {
                Cache(entry);
            }
            return entry;
        }

        public List<RegistrationCodeDao.RegistrationCodeEntry> FindUsedByDiscordUser(ulong discordUserId, int limit)
        {
            List<RegistrationCodeDao.RegistrationCodeEntry> daoEntries = dao.FindUsedByDiscordUser(discordUserId, limit);
            daoEntries.ForEach(Cache);
            return daoEntries;
        }

        public void Save(RegistrationCodeDao.RegistrationCodeEntry entry)
        {
            dao.Save(entry);
            Cache(entry);
        }
    }
}