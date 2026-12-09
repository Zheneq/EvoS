using EvoS.Framework.DataAccess.Mongo;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests.DataAccess;

/// <summary>
/// <see cref="MongoDao{TKey,TEntry}"/>'s writes and lookups by key (<c>findById</c>, <c>insert</c>,
/// <c>UpdateField</c>), on Mongo (Mongo2Go, <see cref="DbTestFramework"/>). The database is shared, so each DAO uses a
/// collection of its own.
/// </summary>
public class MongoDaoKeyTest(ITestOutputHelper output) : EvosTest(output)
{
    // Its id stored otherwise than a long is by default: as its string
    public class StringStoredEntry
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public long Id;
        public int A;
    }

    // A Guid, which the driver stores in no representation unless the member gives one
    public class GuidEntry
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public Guid Id;
        public int A;
    }

    // No id member: the driver gives each document an ObjectId of its own
    public class NoIdEntry
    {
        public int A;
    }

    private static string NewCollection() => $"key_test_{Guid.NewGuid():N}";

    private static List<BsonDocument> Documents<TEntry>(IMongoCollection<TEntry> collection)
    {
        return collection.Database
            .GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName)
            .Find(FilterDefinition<BsonDocument>.Empty)
            .ToList();
    }

    private sealed class StringStoredDao() : MongoDao<long, StringStoredEntry>(NewCollection())
    {
        private static readonly FieldDefinition<int> FA = new(e => e.A);

        public StringStoredEntry Find(long id) => findById(id);
        public void Save(StringStoredEntry entry) => insert(entry.Id, entry);
        public long SetA(long id, int a) => UpdateField(id, a, FA).ModifiedCount;
        public List<BsonDocument> Stored() => Documents(c);
    }

    private sealed class GuidDao() : MongoDao<Guid, GuidEntry>(NewCollection())
    {
        public GuidEntry Find(Guid id) => findById(id);
        public void Save(GuidEntry entry) => insert(entry.Id, entry);
        public List<BsonDocument> Stored() => Documents(c);
    }

    private sealed class NoIdDao() : MongoDao<long, NoIdEntry>(NewCollection())
    {
        public NoIdEntry Find(long id) => findById(id);
    }

    // The key of another type than the id member's
    private sealed class OtherKeyTypeDao() : MongoDao<string, StringStoredEntry>(NewCollection())
    {
        public StringStoredEntry Find(string id) => findById(id);
    }

    // The key is written as the id member is stored, so the entry is found, updated and replaced by it
    [Fact]
    public void IdStoredOtherwiseThanItsTypesDefault_WrittenAndFoundByKey()
    {
        StringStoredDao dao = new();

        dao.Save(new StringStoredEntry { Id = 5, A = 1 });
        Assert.Equal(new BsonString("5"), Assert.Single(dao.Stored())["_id"]);
        Assert.Equal(1, dao.Find(5)!.A);

        Assert.Equal(1, dao.SetA(5, 2));
        Assert.Equal(2, dao.Find(5)!.A);

        dao.Save(new StringStoredEntry { Id = 5, A = 3 });
        Assert.Equal(3, Assert.Single(dao.Stored())["A"].AsInt32);
    }

    [Fact]
    public void GuidId_WrittenAndFoundByKey()
    {
        GuidDao dao = new();
        Guid id = Guid.NewGuid();

        dao.Save(new GuidEntry { Id = id, A = 1 });

        Assert.Equal(new BsonString(id.ToString()), Assert.Single(dao.Stored())["_id"]);
        Assert.Equal(1, dao.Find(id)!.A);
        Assert.Null(dao.Find(Guid.NewGuid()));
    }

    // No key to look up by: an error, not a lookup that finds nothing
    [Fact]
    public void NoIdMember_KeyThrows()
    {
        Assert.Throws<InvalidOperationException>(() => new NoIdDao().Find(1));
    }

    [Fact]
    public void KeyOfAnotherTypeThanTheIdMember_KeyThrows()
    {
        Assert.Throws<InvalidOperationException>(() => new OtherKeyTypeDao().Find("5"));
    }
}
