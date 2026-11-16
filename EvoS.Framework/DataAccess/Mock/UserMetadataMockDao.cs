using System.Collections.Concurrent;
using System.Collections.Generic;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;

namespace EvoS.Framework.DataAccess.Mock;

/// <summary>Keeps user metadata in memory for the life of the process; the upserts change the stored entry.</summary>
public class UserMetadataMockDao: UserMetadataDao
{
    private readonly ConcurrentDictionary<long, UserMetadataDao.UserMetadata> _entries = new();

    public UserMetadataDao.UserMetadata Get(long accountId)
    {
        return _entries.GetValueOrDefault(accountId);
    }

    public void Update(UserMetadataDao.UserMetadata data)
    {
        _entries[data.AccountId] = data;
    }

    public void UpsertOptions(long accountId, EvosOptionsNotification options)
    {
        _entries.AddOrUpdate(
            accountId,
            _ => new UserMetadataDao.UserMetadata { AccountId = accountId, Options = options },
            (_, data) =>
            {
                data.Options = options;
                return data;
            });
    }

    public void UpsertLastSession(long accountId, string proxy, BuildVersionInfo version)
    {
        var lastSession = new UserMetadataDao.LastSessionInfo { Proxy = proxy, Version = version };
        _entries.AddOrUpdate(
            accountId,
            _ => new UserMetadataDao.UserMetadata { AccountId = accountId, LastSessionInfo = lastSession },
            (_, data) =>
            {
                data.LastSessionInfo = lastSession;
                return data;
            });
    }
}
