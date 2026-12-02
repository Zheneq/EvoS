using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.Static;
using log4net;

namespace EvoS.Framework.DataAccess.Mock
{
    /// <summary>Keeps match history in memory for the life of the process; the lookups answer as the Mongo DAO's do.</summary>
    public class MatchHistoryMockDao: MatchHistoryDao
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(MatchHistoryMockDao));

        private readonly Lock _lock = new();
        private readonly List<MatchHistoryDao.MatchEntry> _entries = new();

        private List<PersistedCharacterMatchData> MatchesOf(long accountId)
        {
            lock (_lock)
            {
                return _entries.Where(entry => entry.AccountId == accountId).Select(entry => entry.Data).ToList();
            }
        }

        public List<PersistedCharacterMatchData> Find(long accountId)
        {
            return MatchesOf(accountId)
                .OrderByDescending(match => match.CreateDate)
                .Take(MatchHistoryDao.LIMIT)
                .ToList();
        }

        public List<PersistedCharacterMatchData> Find(long accountId, bool isAfter, DateTime afterTime, int limit)
        {
            if (isAfter)
            {
                return MatchesOf(accountId)
                    .Where(match => match.CreateDate >= afterTime)
                    .OrderBy(match => match.CreateDate)
                    .Take(limit)
                    .ToList();
            }

            List<PersistedCharacterMatchData> matches = MatchesOf(accountId)
                .Where(match => match.CreateDate <= afterTime)
                .OrderByDescending(match => match.CreateDate)
                .Take(limit)
                .ToList();
            matches.Reverse();
            return matches;
        }

        public List<PersistedCharacterMatchData> FindBySubType(MatchHistoryDao.SubTypeQuery query)
        {
            lock (_lock)
            {
                return _entries
                    .Where(entry => entry.AccountId == query.AccountId
                                    && entry.SubType == query.SubType
                                    && entry.Data.MatchComponent?.GameType == query.GameType
                                    && entry.Data.CreateDate >= query.Since)
                    .Select(entry => entry.Data)
                    .OrderByDescending(match => match.CreateDate)
                    .Take(query.Limit)
                    .ToList();
            }
        }

        public PersistedCharacterMatchData FindByProcessCode(long accountId, string processCode)
        {
            return MatchesOf(accountId).FirstOrDefault(match => match.GameServerProcessCode == processCode);
        }

        public PersistedCharacterMatchData FindByTimestamp(long accountId, string timestamp)
        {
            DateTime? date = GameUtils.ParseGameId(timestamp);
            if (!date.HasValue)
            {
                log.Error($"Invalid timestamp: {timestamp}");
                return null;
            }

            return MatchesOf(accountId)
                .Where(match => match.CreateDate >= date)
                .OrderBy(match => match.CreateDate)
                .FirstOrDefault();
        }

        public void Save(ICollection<MatchHistoryDao.MatchEntry> matchEntries)
        {
            if (matchEntries is null)
            {
                return;
            }

            lock (_lock)
            {
                _entries.AddRange(matchEntries);
            }
        }
    }
}
