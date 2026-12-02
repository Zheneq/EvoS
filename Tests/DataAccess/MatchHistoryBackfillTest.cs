using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.DataAccess.Mongo;
using MongoDB.Bson;
using MongoDB.Driver;
using Tests.Lib;
using Xunit.Abstractions;
using static Tests.DataAccess.MatchHistoryFindBySubTypeTest;

namespace Tests.DataAccess;

/// <summary>
/// <see cref="MatchHistoryDao.MatchEntry.SubType"/> on the Mongo DAO (Mongo2Go,
/// <see cref="DbTestFramework"/>): filled in at the start for the matches saved without it, and the index that
/// <see cref="MatchHistoryDao.FindBySubType"/> and the start's check for those matches read. The collection is shared,
/// so each test uses accounts of its own. This is the only class that leaves matches without the field there, and its
/// tests run one after another, so no match is missing it when the check is explained.
/// </summary>
public class MatchHistoryBackfillTest(ITestOutputHelper output) : EvosTest(output)
{
    private static readonly string[] FindBySubTypeIndex =
    [
        "SubType",
        "AccountId",
        "Data.MatchComponent.GameType",
        "Data.CreateDate",
    ];

    private static IMongoCollection<MatchHistoryDao.MatchEntry> Collection =>
        EvoS.Framework.DataAccess.Mongo.MongoDB.GetDatabase().GetCollection<MatchHistoryDao.MatchEntry>("match_history");

    private static FilterDefinitionBuilder<MatchHistoryDao.MatchEntry> F => Builders<MatchHistoryDao.MatchEntry>.Filter;

    // The account's matches as stored, oldest first: the match's name, the sub type played (the field) and the one
    // recorded
    private static List<(string, string, string)> Stored(long accountId)
    {
        return Collection.Find(F.Eq(e => e.AccountId, accountId))
            .SortBy(e => e.Data.CreateDate)
            .ToList()
            .Select(e => (e.Data.GameServerProcessCode, e.SubType, e.Data.MatchComponent.SubTypeLocTag))
            .ToList();
    }

    // The find command's execution stats; sorted as FindBySubType sorts if sorted
    private static BsonDocument Explain(FilterDefinition<MatchHistoryDao.MatchEntry> filter, bool sorted, int limit)
    {
        IMongoCollection<MatchHistoryDao.MatchEntry> collection = Collection;
        RenderArgs<MatchHistoryDao.MatchEntry> args = new(collection.DocumentSerializer, collection.Settings.SerializerRegistry);
        BsonDocument find = new()
        {
            { "find", collection.CollectionNamespace.CollectionName },
            { "filter", filter.Render(args) },
        };
        if (sorted)
        {
            find.Add("sort", Builders<MatchHistoryDao.MatchEntry>.Sort.Descending(e => e.Data.CreateDate).Render(args));
        }
        find.Add("limit", limit);
        return collection.Database.RunCommand<BsonDocument>(new BsonDocument
        {
            { "explain", find },
            { "verbosity", "executionStats" },
        });
    }

    // The keys of the indexes the winning plan scans
    private static List<List<string>> ScannedIndexes(BsonDocument explain)
    {
        return Stages(explain["queryPlanner"]["winningPlan"].AsBsonDocument)
            .Where(stage => stage["stage"] == "IXSCAN")
            .Select(stage => stage["keyPattern"].AsBsonDocument.Names.ToList())
            .ToList();
    }

    private static IEnumerable<BsonDocument> Stages(BsonDocument stage)
    {
        yield return stage;
        List<BsonValue> inputs = [];
        if (stage.TryGetValue("inputStage", out BsonValue input))
        {
            inputs.Add(input);
        }
        if (stage.TryGetValue("inputStages", out BsonValue many))
        {
            inputs.AddRange(many.AsBsonArray);
        }
        foreach (BsonDocument inner in inputs.SelectMany(i => Stages(i.AsBsonDocument)))
        {
            yield return inner;
        }
    }

    private static long ExecutionStat(BsonDocument explain, string name)
    {
        return explain["executionStats"][name].ToInt64();
    }

    // As a build before the field left them, or one rolled back to: a PvP match recorded as the base of asymmetric sub
    // types or as one of them (until 2026-11-28 a game could be recorded as the sub type of any of its players) was
    // played as the one for the player's characters, the base for one, and is now recorded as the base; any other was
    // played as recorded
    [Fact]
    public void Start_EntriesWithoutField_Filled()
    {
        long accountId = TestIds.Next();
        new MatchHistoryMongoDao().Save(
        [
            Match(accountId, "one character", 0),
            Match(accountId, "no actors", 1, numControlledCharacters: null),
            Match(accountId, "asymmetric deathmatch", 2, numControlledCharacters: 3),
            Match(accountId, "asymmetric draft", 3, subType: "RankedCustom@SubTypes", numControlledCharacters: 2),
            Match(accountId, "ranked custom", 4, subType: "RankedCustom@SubTypes"),
            Match(accountId, "control all bots", 5, subType: "AllFourCharacters@SubTypes", numControlledCharacters: 4),
            Match(accountId, "custom game", 6, gameType: GameType.Custom, numControlledCharacters: 3),
            Match(accountId, "recorded as asymmetric, one character", 7, subType: Asymmetric),
            Match(accountId, "recorded as asymmetric, as many characters", 8, subType: Asymmetric, numControlledCharacters: 3),
            Match(accountId, "recorded as another asymmetric", 9, subType: Asymmetric, numControlledCharacters: 2),
            Match(accountId, "recorded as asymmetric draft", 10, subType: "Asymmetric4Draft@SubTypes"),
        ]);
        UpdateResult unset = Collection.UpdateMany(
            F.Eq(e => e.AccountId, accountId),
            Builders<MatchHistoryDao.MatchEntry>.Update.Unset(e => e.SubType));
        Assert.Equal(11, unset.ModifiedCount);

        MatchHistoryMongoDao dao = new();

        Assert.Equal(
            [
                ("one character", SubType, SubType),
                ("no actors", SubType, SubType),
                ("asymmetric deathmatch", Asymmetric, SubType),
                ("asymmetric draft", "Asymmetric2Draft@SubTypes", "RankedCustom@SubTypes"),
                ("ranked custom", "RankedCustom@SubTypes", "RankedCustom@SubTypes"),
                ("control all bots", "AllFourCharacters@SubTypes", "AllFourCharacters@SubTypes"),
                ("custom game", SubType, SubType),
                ("recorded as asymmetric, one character", SubType, SubType),
                ("recorded as asymmetric, as many characters", Asymmetric, SubType),
                ("recorded as another asymmetric", "Asymmetric2Deathmatch@SubTypes", SubType),
                ("recorded as asymmetric draft", "RankedCustom@SubTypes", "RankedCustom@SubTypes"),
            ],
            Stored(accountId));
        Assert.Equal(
            ["recorded as asymmetric, as many characters", "asymmetric deathmatch"],
            dao.FindBySubType(new MatchHistoryDao.SubTypeQuery(accountId, GameType.PvP, Asymmetric, DateTime.MinValue, 10))
                .Select(match => match.GameServerProcessCode));
    }

    // Once everything is filled in, the check on every start reads no matches, however many there are. The ones filled
    // in with null, with no sub type recorded (PvP matches from before sub types were, custom games), are skipped on
    // the index: fewer keys are read than there are of them.
    [Fact]
    public void Start_NothingToFill_CheckReadsNoDocuments()
    {
        long accountId = TestIds.Next();
        MatchHistoryMongoDao dao = new();
        DateTime before = MatchHistoryMongoDao.SubTypesRecordedSince.AddDays(-1);
        List<MatchHistoryDao.MatchEntry> unrecorded =
        [
            ..Enumerable.Range(0, 10).Select(i => At(
                Match(accountId, $"old pvp {i}", 0, subType: null),
                before.AddHours(-i))),
            ..Enumerable.Range(0, 10).Select(i => Match(accountId, $"custom {i}", i, GameType.Custom, subType: null)),
        ];
        dao.Save(unrecorded);
        Assert.Equal(
            unrecorded.Count,
            Collection.CountDocuments(F.And(F.Eq(e => e.AccountId, accountId), F.Eq(e => e.SubType, null))));

        BsonDocument explain = Explain(MatchHistoryMongoDao.ToFillIn, sorted: false, limit: 1);

        Assert.Equal(FindBySubTypeIndex, Assert.Single(ScannedIndexes(explain)));
        Assert.Equal(0L, ExecutionStat(explain, "totalDocsExamined"));
        Assert.InRange(ExecutionStat(explain, "totalKeysExamined"), 0L, unrecorded.Count - 1);
    }

    // The match, created and ended at the time given
    private static MatchHistoryDao.MatchEntry At(MatchHistoryDao.MatchEntry match, DateTime time)
    {
        match.Data.CreateDate = time;
        match.Data.MatchComponent.MatchTime = time;
        return match;
    }

    // The match of 2026-11-30: an asymmetric sub type played rarely among the account's matches recorded as its base.
    // Only its matches are read.
    [Fact]
    public void FindBySubType_OtherSubTypesNotRead()
    {
        MatchHistoryMongoDao dao = new();
        long accountId = TestIds.Next();
        dao.Save(
        [
            ..Enumerable.Range(0, 30).Select(i => Match(accountId, $"base {i}", i)),
            Match(accountId, "asymmetric 1", 30, playedAs: Asymmetric, numControlledCharacters: 3),
            Match(accountId, "asymmetric 2", 31, playedAs: Asymmetric, numControlledCharacters: 3),
        ]);
        MatchHistoryDao.SubTypeQuery query = new(accountId, GameType.PvP, Asymmetric, DateTime.MinValue, 10);

        BsonDocument explain = Explain(MatchHistoryMongoDao.SubTypeFilter(query), sorted: true, query.Limit);

        Assert.Equal(FindBySubTypeIndex, Assert.Single(ScannedIndexes(explain)));
        Assert.Equal(2L, ExecutionStat(explain, "totalDocsExamined"));
    }
}
