using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.DataAccess.Mongo;
using MongoDB.Bson;
using MongoDB.Driver;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests.DataAccess;

public class ServiceTokenMongoDaoTest(ITestOutputHelper testOutputHelper) : EvosTest(testOutputHelper)
{
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static ServiceTokenDao.ServiceToken Token(string id, DateTime createdAt) => new()
    {
        Id = id,
        Name = "site",
        Description = "brackets",
        Secret = "secret-1",
        Scopes = [ServiceScope.LobbyStatus, ServiceScope.Players],
        Renewable = true,
        LifetimeDays = 7,
        CreatedAt = createdAt,
        CreatedByAccountId = 42,
        ExpiresAt = createdAt.AddDays(7),
    };

    private static string NewId() => "token-" + Guid.NewGuid();

    [Fact]
    public void InsertAndFind()
    {
        ServiceTokenMongoDao dao = new ServiceTokenMongoDao();
        string id = NewId();
        dao.Insert(Token(id, CreatedAt));

        ServiceTokenDao.ServiceToken found = dao.Find(id);

        Assert.Equal("site", found.Name);
        Assert.Equal("brackets", found.Description);
        Assert.Equal("secret-1", found.Secret);
        Assert.Equal([ServiceScope.LobbyStatus, ServiceScope.Players], found.Scopes);
        Assert.True(found.Renewable);
        Assert.Equal(7, found.LifetimeDays);
        Assert.Equal(CreatedAt, found.CreatedAt);
        Assert.Equal(42, found.CreatedByAccountId);
        Assert.Equal(CreatedAt.AddDays(7), found.ExpiresAt);
        Assert.Null(found.RenewedAt);
        Assert.Null(found.RevokedAt);
        Assert.Null(dao.Find("does-not-exist"));
    }

    // By name, so that adding a scope or reordering them does not change what a stored token may do
    [Fact]
    public void ScopesAreStoredByName()
    {
        ServiceTokenMongoDao dao = new ServiceTokenMongoDao();
        string id = NewId();
        dao.Insert(Token(id, CreatedAt));

        BsonDocument stored = EvoS.Framework.DataAccess.Mongo.MongoDB.GetDatabase()
            .GetCollection<BsonDocument>("service_tokens")
            .Find(new BsonDocument("_id", id))
            .Single();

        Assert.Equal(new BsonArray { "LobbyStatus", "Players" }, stored["Scopes"].AsBsonArray);
    }

    [Fact]
    public void FindAll_NewestFirst()
    {
        ServiceTokenMongoDao dao = new ServiceTokenMongoDao();
        string[] ids = [NewId(), NewId(), NewId()];
        dao.Insert(Token(ids[0], CreatedAt.AddYears(1).AddSeconds(1)));
        dao.Insert(Token(ids[2], CreatedAt.AddYears(1).AddSeconds(3)));
        dao.Insert(Token(ids[1], CreatedAt.AddYears(1).AddSeconds(2)));

        List<string> all = dao.FindAll().Select(t => t.Id).Where(ids.Contains).ToList();

        Assert.Equal([ids[2], ids[1], ids[0]], all);
    }

    [Fact]
    public void Revoke_OnlyOnce()
    {
        ServiceTokenMongoDao dao = new ServiceTokenMongoDao();
        string id = NewId();
        dao.Insert(Token(id, CreatedAt));

        Assert.True(dao.Revoke(id, CreatedAt.AddHours(1), 5));
        Assert.False(dao.Revoke(id, CreatedAt.AddHours(2), 6));
        Assert.False(dao.Revoke("does-not-exist", CreatedAt, 5));

        ServiceTokenDao.ServiceToken found = dao.Find(id);
        Assert.Equal(CreatedAt.AddHours(1), found.RevokedAt);
        Assert.Equal(5, found.RevokedByAccountId);
    }

    [Fact]
    public void Renew_OnlyWithTheCurrentSecret()
    {
        ServiceTokenMongoDao dao = new ServiceTokenMongoDao();
        string id = NewId();
        dao.Insert(Token(id, CreatedAt));

        Assert.True(dao.Renew(id, "secret-1", "secret-2", CreatedAt.AddDays(1), CreatedAt.AddDays(8)));
        Assert.False(dao.Renew(id, "secret-1", "secret-3", CreatedAt.AddDays(2), CreatedAt.AddDays(9)));

        ServiceTokenDao.ServiceToken found = dao.Find(id);
        Assert.Equal("secret-2", found.Secret);
        Assert.Equal(CreatedAt.AddDays(1), found.RenewedAt);
        Assert.Equal(CreatedAt.AddDays(8), found.ExpiresAt);
    }

    [Fact]
    public void Renew_NotWhenRevoked()
    {
        ServiceTokenMongoDao dao = new ServiceTokenMongoDao();
        string id = NewId();
        dao.Insert(Token(id, CreatedAt));
        dao.Revoke(id, CreatedAt.AddHours(1), 5);

        Assert.False(dao.Renew(id, "secret-1", "secret-2", CreatedAt.AddDays(1), CreatedAt.AddDays(8)));
        Assert.Equal("secret-1", dao.Find(id).Secret);
    }

    [Fact]
    public void SetWebhook_SetsAndClears()
    {
        ServiceTokenMongoDao dao = new ServiceTokenMongoDao();
        string id = NewId();
        dao.Insert(Token(id, CreatedAt));

        Assert.True(dao.SetWebhook(id, "https://hooks.example.com/evos", "salt-1"));
        ServiceTokenDao.ServiceToken found = dao.Find(id);
        Assert.Equal("https://hooks.example.com/evos", found.WebhookUrl);
        Assert.Equal("salt-1", found.WebhookSalt);
        Assert.Equal("secret-1", found.Secret);

        Assert.True(dao.SetWebhook(id, null, null));
        Assert.Null(dao.Find(id).WebhookUrl);
        Assert.Null(dao.Find(id).WebhookSalt);
        // Nothing to change is not a refusal
        Assert.True(dao.SetWebhook(id, null, null));

        Assert.False(dao.SetWebhook("does-not-exist", "https://hooks.example.com/evos", "salt-2"));
    }

    [Fact]
    public void SetWebhook_NotWhenRevoked()
    {
        ServiceTokenMongoDao dao = new ServiceTokenMongoDao();
        string id = NewId();
        dao.Insert(Token(id, CreatedAt));
        dao.SetWebhook(id, "https://hooks.example.com/evos", "salt-1");
        dao.Revoke(id, CreatedAt.AddHours(1), 5);

        Assert.False(dao.SetWebhook(id, "https://other.example.com/evos", "salt-2"));
        Assert.False(dao.SetWebhook(id, null, null));
        Assert.Equal("https://hooks.example.com/evos", dao.Find(id).WebhookUrl);
        Assert.Equal("salt-1", dao.Find(id).WebhookSalt);
    }

    [Fact]
    public void TokenStoredBeforeWebhooks_HasNone()
    {
        ServiceTokenMongoDao dao = new ServiceTokenMongoDao();
        string id = NewId();
        dao.Insert(Token(id, CreatedAt));
        IMongoCollection<BsonDocument> collection = EvoS.Framework.DataAccess.Mongo.MongoDB.GetDatabase()
            .GetCollection<BsonDocument>("service_tokens");
        collection.UpdateOne(
            new BsonDocument("_id", id),
            new BsonDocument("$unset", new BsonDocument { { "WebhookUrl", "" }, { "WebhookSalt", "" } }));
        BsonDocument stored = collection.Find(new BsonDocument("_id", id)).Single();
        Assert.False(stored.Contains("WebhookUrl"));
        Assert.False(stored.Contains("WebhookSalt"));

        ServiceTokenDao.ServiceToken found = dao.Find(id);

        Assert.Null(found.WebhookUrl);
        Assert.Null(found.WebhookSalt);
        Assert.True(dao.SetWebhook(id, "https://hooks.example.com/evos", "salt-1"));
        Assert.Equal("https://hooks.example.com/evos", dao.Find(id).WebhookUrl);
    }
}
