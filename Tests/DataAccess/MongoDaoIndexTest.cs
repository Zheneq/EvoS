using EvoS.Framework.DataAccess.Mongo;
using MongoDB.Driver;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests.DataAccess;

/// <summary>
/// The indexes a <see cref="MongoDao{TKey,TEntry}"/> creates when it starts, on Mongo (Mongo2Go,
/// <see cref="DbTestFramework"/>). The database is shared, so each test uses a collection of its own.
/// </summary>
public class MongoDaoIndexTest(ITestOutputHelper output) : EvosTest(output)
{
    public class Entry
    {
        public long Id;
        public int A;
        public int B;
    }

    private sealed class IndexedDao(string collectionName, params CreateIndexModel<Entry>[] indices)
        : MongoDao<long, Entry>(collectionName, indices);

    private static readonly CreateIndexModel<Entry> ByA = new(Builders<Entry>.IndexKeys.Ascending(e => e.A));
    private static readonly CreateIndexModel<Entry> ByB = new(Builders<Entry>.IndexKeys.Ascending(e => e.B));

    // A collection as an earlier version of the DAO left it, with the indexes given
    private static IMongoCollection<Entry> ExistingCollection(params CreateIndexModel<Entry>[] indices)
    {
        IMongoDatabase mongo = EvoS.Framework.DataAccess.Mongo.MongoDB.GetDatabase();
        string name = $"index_test_{Guid.NewGuid():N}";
        mongo.CreateCollection(name);
        IMongoCollection<Entry> collection = mongo.GetCollection<Entry>(name);
        collection.Indexes.CreateMany(indices);
        return collection;
    }

    private static List<string> IndexNames(IMongoCollection<Entry> collection)
    {
        return collection.Indexes.List().ToList().Select(index => index["name"].AsString).Order(StringComparer.Ordinal).ToList();
    }

    // An index added to the DAO since the collection was created is created; the ones there are kept, and a start
    // finding them all there changes nothing
    [Fact]
    public void ExistingCollection_MissingIndexCreated()
    {
        IMongoCollection<Entry> collection = ExistingCollection(ByB);

        _ = new IndexedDao(collection.CollectionNamespace.CollectionName, ByA, ByB);
        _ = new IndexedDao(collection.CollectionNamespace.CollectionName, ByA, ByB);

        Assert.Equal(["A_1", "B_1", "_id_"], IndexNames(collection));
    }

    // An index on the same keys under another name conflicts with the DAO's, which fails the start
    [Fact]
    public void ExistingCollection_ConflictingIndex_Throws()
    {
        IMongoCollection<Entry> collection = ExistingCollection(
            new CreateIndexModel<Entry>(Builders<Entry>.IndexKeys.Ascending(e => e.A), new CreateIndexOptions { Name = "by_a" }));

        MongoCommandException e = Assert.Throws<MongoCommandException>(
            () => new IndexedDao(collection.CollectionNamespace.CollectionName, ByA));

        Assert.Equal("IndexOptionsConflict", e.CodeName);
    }
}
