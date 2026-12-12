using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.DataAccess.Mongo;
using MongoDB.Bson;
using MongoDB.Driver;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests.DataAccess;

/// <summary>
/// <see cref="MiscDao"/>'s tournament entry and its deletes, on Mongo (Mongo2Go, <see cref="DbTestFramework"/>) and in
/// memory (<see cref="DB.CreateInMemory"/>, the mock DAO behind its cache), which answer alike. The Mongo collection is
/// shared, so each test uses keys of its own.
/// </summary>
public class MiscDaoTest(ITestOutputHelper output) : EvosTest(output)
{
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    public static TheoryData<string> Daos => new() { "mongo", "memory" };

    private static MiscDao MakeDao(string kind)
    {
        return kind == "mongo" ? new MiscMongoDao() : DB.CreateInMemory().MiscDao;
    }

    private static string NewKey() => "test-" + Guid.NewGuid();

    // A service's
    private static MiscDao.TournamentEntry Tournament(string key) => new()
    {
        _id = key,
        TournamentId = Guid.NewGuid(),
        Name = "Spring Cup",
        CreatedAt = CreatedAt,
        Owner = new ServiceTokenOwner("token id", "Bracket"),
    };

    private static (Guid, string, DateTime, ServiceTokenOwner?, long?) Fields(MiscDao.Entry? entry)
    {
        MiscDao.TournamentEntry tournament = Assert.IsType<MiscDao.TournamentEntry>(entry);
        return (tournament.TournamentId, tournament.Name, tournament.CreatedAt, tournament.Owner,
            tournament.CreatedByAccountId);
    }

    [Theory]
    [MemberData(nameof(Daos))]
    public void TournamentEntry_ReadAsSaved(string kind)
    {
        MiscDao dao = MakeDao(kind);
        MiscDao.TournamentEntry services = Tournament(NewKey());
        MiscDao.TournamentEntry admins = Tournament(NewKey());
        admins.Owner = null;
        admins.CreatedByAccountId = 42;

        dao.SaveEntry(services);
        dao.SaveEntry(admins);

        Assert.Equal(Fields(services), Fields(dao.GetEntry(services.Key)));
        Assert.Equal(Fields(admins), Fields(dao.GetEntry(admins.Key)));
    }

    [Theory]
    [MemberData(nameof(Daos))]
    public void DeleteEntry_TheEntryIsGone(string kind)
    {
        MiscDao dao = MakeDao(kind);
        MiscDao.TournamentEntry deleted = Tournament(NewKey());
        MiscDao.TournamentEntry kept = Tournament(NewKey());
        dao.SaveEntry(deleted);
        dao.SaveEntry(kept);
        // Cached, where there is a cache
        Assert.NotNull(dao.GetEntry(deleted.Key));

        dao.DeleteEntry(deleted.Key);

        Assert.Null(dao.GetEntry(deleted.Key));
        Assert.Equal(Fields(kept), Fields(dao.GetEntry(kept.Key)));
    }

    [Theory]
    [MemberData(nameof(Daos))]
    public void DeleteEntry_NoSuchEntry_DoesNothing(string kind)
    {
        MiscDao dao = MakeDao(kind);
        string key = NewKey();

        dao.DeleteEntry(key);

        Assert.Null(dao.GetEntry(key));
    }

    // The id as a string, as the prompts' are, and the owner with no id of its own
    [Fact]
    public void TournamentEntry_OnMongo_StoredWithItsFields()
    {
        MiscDao.TournamentEntry tournament = Tournament(NewKey());
        new MiscMongoDao().SaveEntry(tournament);

        BsonDocument stored = EvoS.Framework.DataAccess.Mongo.MongoDB.GetDatabase()
            .GetCollection<BsonDocument>("misc")
            .Find(new BsonDocument("_id", tournament.Key))
            .Single();

        Assert.Equal(tournament.TournamentId.ToString(), stored["TournamentId"].AsString);
        Assert.Equal(new BsonDocument { { "Id", "token id" }, { "Name", "Bracket" } }, stored["Owner"].AsBsonDocument);
    }
}
