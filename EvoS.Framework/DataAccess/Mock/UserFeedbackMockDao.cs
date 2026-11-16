using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using EvoS.Framework.DataAccess.Daos;
using MongoDB.Bson;

namespace EvoS.Framework.DataAccess.Mock
{
    /// <summary>Keeps player feedback in memory for the life of the process; the lookups answer as the Mongo DAO's do.</summary>
    public class UserFeedbackMockDao: UserFeedbackDao
    {
        private const int Limit = 100;

        private readonly ConcurrentDictionary<ObjectId, UserFeedbackDao.UserFeedback> _entries = new();

        public List<UserFeedbackDao.UserFeedback> Get(long accountId)
        {
            return _entries.Values
                .Where(entry => entry.accountId == accountId)
                .OrderByDescending(entry => entry.time)
                .Take(Limit)
                .ToList();
        }

        public List<UserFeedbackDao.UserFeedback> GetReportsAgainst(long accountId)
        {
            return _entries.Values
                .Where(entry => entry.reportedPlayerAccountId == accountId)
                .OrderByDescending(entry => entry.time)
                .Take(Limit)
                .ToList();
        }

        public void Save(UserFeedbackDao.UserFeedback entry)
        {
            _entries[entry._id] = entry;
        }
    }
}
