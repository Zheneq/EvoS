using System.Collections.Concurrent;
using System.Collections.Generic;
using EvoS.Framework.DataAccess.Daos;

namespace EvoS.Framework.DataAccess.Mock;

/// <summary>Keeps client errors in memory for the life of the process.</summary>
public class ClientErrorMockDao: ClientErrorDao
{
    private readonly ConcurrentDictionary<long, ClientErrorDao.Entry> _entries = new();

    public ClientErrorDao.Entry GetEntry(uint key)
    {
        return _entries.GetValueOrDefault(key);
    }

    public void SaveEntry(ClientErrorDao.Entry entry)
    {
        _entries[entry.Key] = entry;
    }
}
