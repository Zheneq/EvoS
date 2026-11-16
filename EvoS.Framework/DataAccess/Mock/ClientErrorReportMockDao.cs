using System.Collections.Concurrent;
using System.Collections.Generic;
using EvoS.Framework.DataAccess.Daos;
using MongoDB.Bson;

namespace EvoS.Framework.DataAccess.Mock;

/// <summary>Keeps client error reports in memory for the life of the process.</summary>
public class ClientErrorReportMockDao: ClientErrorReportDao
{
    private readonly ConcurrentDictionary<ObjectId, ClientErrorReportDao.Entry> _entries = new();

    public ClientErrorReportDao.Entry GetEntry(ObjectId key)
    {
        return _entries.GetValueOrDefault(key);
    }

    public void SaveEntry(ClientErrorReportDao.Entry entry)
    {
        _entries[entry.Key] = entry;
    }
}
