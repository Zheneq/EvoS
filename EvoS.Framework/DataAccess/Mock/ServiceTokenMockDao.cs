using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using EvoS.Framework.DataAccess.Daos;

namespace EvoS.Framework.DataAccess.Mock;

public class ServiceTokenMockDao : ServiceTokenDao
{
    // Stores and hands out copies, as the database does, so that changing a token that was found changes nothing stored
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ServiceTokenDao.ServiceToken> _store = new();

    public ServiceTokenDao.ServiceToken Find(string id)
    {
        lock (_lock)
        {
            return _store.GetValueOrDefault(id)?.Copy();
        }
    }

    public List<ServiceTokenDao.ServiceToken> FindAll()
    {
        lock (_lock)
        {
            return _store.Values.OrderByDescending(t => t.CreatedAt).Select(t => t.Copy()).ToList();
        }
    }

    public void Insert(ServiceTokenDao.ServiceToken token)
    {
        lock (_lock)
        {
            _store.Add(token.Id, token.Copy());
        }
    }

    public bool Revoke(string id, DateTime revokedAt, long revokedByAccountId)
    {
        lock (_lock)
        {
            if (!_store.TryGetValue(id, out ServiceTokenDao.ServiceToken token) || token.RevokedAt is not null)
            {
                return false;
            }

            token.RevokedAt = revokedAt;
            token.RevokedByAccountId = revokedByAccountId;
            return true;
        }
    }

    public bool Renew(string id, string currentSecret, string newSecret, DateTime renewedAt, DateTime expiresAt)
    {
        lock (_lock)
        {
            if (!_store.TryGetValue(id, out ServiceTokenDao.ServiceToken token)
                || token.Secret != currentSecret
                || token.RevokedAt is not null)
            {
                return false;
            }

            token.Secret = newSecret;
            token.RenewedAt = renewedAt;
            token.ExpiresAt = expiresAt;
            return true;
        }
    }

    public bool SetWebhook(string id, string url, string salt)
    {
        lock (_lock)
        {
            if (!_store.TryGetValue(id, out ServiceTokenDao.ServiceToken token) || token.RevokedAt is not null)
            {
                return false;
            }

            token.WebhookUrl = url;
            token.WebhookSalt = salt;
            return true;
        }
    }
}
