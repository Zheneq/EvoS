using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess.Daos;
using MongoDB.Bson;

namespace EvoS.Framework.DataAccess.Mock
{
    /// <summary>Keeps chat history in memory for the life of the process; the lookups answer as the Mongo DAO's do.</summary>
    public class ChatHistoryMockDao: ChatHistoryDao
    {
        private readonly ConcurrentDictionary<ObjectId, ChatHistoryDao.Entry> _entries = new();

        public List<ChatHistoryDao.Entry> GetRelevantMessages(
            long accountId,
            bool includeBlocked,
            bool includeGeneral,
            bool isAfter,
            DateTime time,
            int limit)
        {
            IEnumerable<ChatHistoryDao.Entry> relevant = _entries.Values
                .Where(entry => IsRelevant(entry, accountId, includeBlocked, includeGeneral));
            if (isAfter)
            {
                return relevant
                    .Where(entry => entry.time >= time)
                    .OrderBy(entry => entry.time)
                    .Take(limit)
                    .ToList();
            }

            List<ChatHistoryDao.Entry> entries = relevant
                .Where(entry => entry.time <= time)
                .OrderByDescending(entry => entry.time)
                .Take(limit)
                .ToList();
            entries.Reverse();
            return entries;
        }

        private static bool IsRelevant(ChatHistoryDao.Entry entry, long accountId, bool includeBlocked, bool includeGeneral)
        {
            return entry.sender == accountId
                   || entry.recipients?.Contains(accountId) == true
                   || includeBlocked && entry.blockedRecipients?.Contains(accountId) == true
                   || includeGeneral && entry.consoleMessageType == ConsoleMessageType.GlobalChat;
        }

        public void Save(ChatHistoryDao.Entry entry)
        {
            _entries[entry._id] = entry;
        }
    }
}
