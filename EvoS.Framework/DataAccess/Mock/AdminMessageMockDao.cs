using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using EvoS.Framework.DataAccess.Daos;
using MongoDB.Bson;

namespace EvoS.Framework.DataAccess.Mock
{
    /// <summary>Keeps admin messages in memory for the life of the process; the lookups answer as the Mongo DAO's do.</summary>
    public class AdminMessageMockDao: AdminMessageDao
    {
        private readonly ConcurrentDictionary<ObjectId, AdminMessageDao.AdminMessage> _messages = new();

        public AdminMessageDao.AdminMessage FindPending(long accountId)
        {
            return _messages.Values
                .Where(msg => msg.accountId == accountId && !msg.viewed)
                .OrderBy(msg => msg.createdAt)
                .FirstOrDefault();
        }

        List<AdminMessageDao.AdminMessage> AdminMessageDao.Find(long accountId)
        {
            return _messages.Values
                .Where(msg => msg.accountId == accountId)
                .OrderBy(msg => msg.viewed)
                .ThenByDescending(msg => msg.createdAt)
                .Take(AdminMessageDao.LIMIT)
                .ToList();
        }

        public void Save(AdminMessageDao.AdminMessage msg)
        {
            _messages[msg._id] = msg;
        }
    }
}
