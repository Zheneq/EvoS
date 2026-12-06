using System;
using System.Collections.Generic;
using EvoS.Framework.DataAccess.Daos;
using MongoDB.Driver;

namespace EvoS.Framework.DataAccess.Mongo;

public class ServiceTokenMongoDao() :
    MongoDao<string, ServiceTokenDao.ServiceToken>(
        "service_tokens",
        new CreateIndexModel<ServiceTokenDao.ServiceToken>(
            Builders<ServiceTokenDao.ServiceToken>.IndexKeys
                .Descending(t => t.CreatedAt))),
    ServiceTokenDao
{
    public ServiceTokenDao.ServiceToken Find(string id)
    {
        return findById(id);
    }

    public List<ServiceTokenDao.ServiceToken> FindAll()
    {
        return c.Find(f.Empty).Sort(s.Descending(t => t.CreatedAt)).ToList();
    }

    public void Insert(ServiceTokenDao.ServiceToken token)
    {
        c.InsertOne(token);
    }

    public bool Revoke(string id, DateTime revokedAt, long revokedByAccountId)
    {
        return c.UpdateOne(
                Key(id) & f.Eq(t => t.RevokedAt, null),
                u.Set(t => t.RevokedAt, revokedAt).Set(t => t.RevokedByAccountId, revokedByAccountId))
            .ModifiedCount == 1;
    }

    public bool Renew(string id, string currentSecret, string newSecret, DateTime renewedAt, DateTime expiresAt)
    {
        return c.UpdateOne(
                Key(id) & f.Eq(t => t.Secret, currentSecret) & f.Eq(t => t.RevokedAt, null),
                u.Set(t => t.Secret, newSecret).Set(t => t.RenewedAt, renewedAt).Set(t => t.ExpiresAt, expiresAt))
            .ModifiedCount == 1;
    }

    public bool SetWebhook(string id, string url, string salt)
    {
        return c.UpdateOne(
                Key(id) & f.Eq(t => t.RevokedAt, null),
                u.Set(t => t.WebhookUrl, url).Set(t => t.WebhookSalt, salt))
            .MatchedCount == 1;
    }
}
