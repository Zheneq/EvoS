using System.Collections.Concurrent;
using System.Collections.Generic;
using EvoS.Framework.DataAccess.Daos;

namespace EvoS.Framework.DataAccess.Mock
{
    /// <summary>Keeps entries in memory for the life of the process.</summary>
    public class MiscMockDao: MiscDao
    {
        private readonly ConcurrentDictionary<string, MiscDao.Entry> _entries = new();

        public MiscDao.Entry GetEntry(string key)
        {
            return _entries.GetValueOrDefault(key);
        }

        public void SaveEntry(MiscDao.Entry entry)
        {
            _entries[entry.Key] = entry;
        }

        public void DeleteEntry(string key)
        {
            _entries.TryRemove(key, out _);
        }
    }
}
