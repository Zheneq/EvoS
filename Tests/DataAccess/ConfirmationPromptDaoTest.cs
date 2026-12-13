using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.DataAccess.Mongo;
using MongoDB.Bson;
using MongoDB.Driver;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests.DataAccess;

/// <summary>
/// <see cref="ConfirmationPromptDao"/> on Mongo (Mongo2Go, <see cref="DbTestFramework"/>) and in memory
/// (<see cref="DB.CreateInMemory"/>), which answer alike. The Mongo collection is shared, so each test uses accounts
/// of its own and looks only at its own prompts.
/// </summary>
public class ConfirmationPromptDaoTest(ITestOutputHelper output) : EvosTest(output)
{
    private const string Collection = "confirmation_prompts";
    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    public static TheoryData<string> Daos => new() { "mongo", "memory" };

    private static ConfirmationPromptDao MakeDao(string kind)
    {
        return kind == "mongo" ? new ConfirmationPromptMongoDao() : DB.CreateInMemory().ConfirmationPromptDao;
    }

    // Created minutes after Start, expiring 5 minutes later
    private static ConfirmationPromptDao.ConfirmationPrompt Prompt(long accountId, int minutes) => new()
    {
        Id = Guid.NewGuid(),
        AccountId = accountId,
        Text = "Play for team A?",
        State = ConfirmationPromptState.Pending,
        CreatedAt = Start.AddMinutes(minutes),
        CreatedByAccountId = 42,
        ExpiresAt = Start.AddMinutes(minutes + 5),
    };

    // Created at Start by the service token "site"
    private static ConfirmationPromptDao.ConfirmationPrompt ServicesPrompt(long accountId)
    {
        ConfirmationPromptDao.ConfirmationPrompt prompt = Prompt(accountId, 0);
        prompt.CreatedByAccountId = null;
        prompt.Owner = new ConfirmationPromptDao.PromptOwner { Id = "token id", Name = "site" };
        return prompt;
    }

    // Created minutes after Start, for a player of its own, by the service token of that id
    private static ConfirmationPromptDao.ConfirmationPrompt TokensPrompt(string tokenId, int minutes = 0)
    {
        ConfirmationPromptDao.ConfirmationPrompt prompt = Prompt(TestIds.Next(), minutes);
        prompt.CreatedByAccountId = null;
        prompt.Owner = new ConfirmationPromptDao.PromptOwner { Id = tokenId, Name = "site" };
        return prompt;
    }

    // The test's own prompts among those found, in the order found
    private static List<Guid> Ids(IEnumerable<ConfirmationPromptDao.ConfirmationPrompt> found, params Guid[] own)
    {
        return found.Select(p => p.Id).Where(own.Contains).ToList();
    }

    // The prompt as Mongo has it, looked up by its id as stored: its string
    private static BsonDocument Stored(ConfirmationPromptDao.ConfirmationPrompt prompt)
    {
        return EvoS.Framework.DataAccess.Mongo.MongoDB.GetDatabase()
            .GetCollection<BsonDocument>(Collection)
            .Find(new BsonDocument("_id", prompt.Id.ToString()))
            .Single();
    }

    [Theory]
    [MemberData(nameof(Daos))]
    public void InsertAndFind(string kind)
    {
        ConfirmationPromptDao dao = MakeDao(kind);
        long accountId = TestIds.Next();
        ConfirmationPromptDao.ConfirmationPrompt prompt = Prompt(accountId, 0);
        dao.Insert(prompt);

        ConfirmationPromptDao.ConfirmationPrompt found = dao.Find(prompt.Id)!;

        Assert.Equal(accountId, found.AccountId);
        Assert.Equal("Play for team A?", found.Text);
        Assert.Equal(ConfirmationPromptState.Pending, found.State);
        Assert.Equal(Start, found.CreatedAt);
        Assert.Equal(42, found.CreatedByAccountId);
        Assert.Null(found.Owner);
        Assert.Equal(Start.AddMinutes(5), found.ExpiresAt);
        Assert.Null(found.FinishedAt);
        Assert.Null(dao.Find(Guid.NewGuid()));
    }

    [Theory]
    [MemberData(nameof(Daos))]
    public void InsertAndFind_AServicesPrompt(string kind)
    {
        ConfirmationPromptDao dao = MakeDao(kind);
        ConfirmationPromptDao.ConfirmationPrompt prompt = ServicesPrompt(TestIds.Next());
        dao.Insert(prompt);

        ConfirmationPromptDao.ConfirmationPrompt found = dao.Find(prompt.Id)!;

        Assert.Null(found.CreatedByAccountId);
        Assert.Equal(("token id", "site"), (found.Owner!.Id, found.Owner.Name));
    }

    // Changing a prompt that was found, or one after inserting it, changes nothing stored
    [Theory]
    [MemberData(nameof(Daos))]
    public void StoresCopies(string kind)
    {
        ConfirmationPromptDao dao = MakeDao(kind);
        ConfirmationPromptDao.ConfirmationPrompt prompt = ServicesPrompt(TestIds.Next());
        dao.Insert(prompt);
        prompt.Text = "changed after inserting";
        prompt.Owner!.Name = "changed after inserting";
        ConfirmationPromptDao.ConfirmationPrompt changed = dao.Find(prompt.Id)!;
        changed.State = ConfirmationPromptState.Confirmed;
        changed.Owner!.Name = "changed after finding";

        ConfirmationPromptDao.ConfirmationPrompt found = dao.Find(prompt.Id)!;

        Assert.Equal("Play for team A?", found.Text);
        Assert.Equal(ConfirmationPromptState.Pending, found.State);
        Assert.Equal("site", found.Owner!.Name);
    }

    // The owner's fields by their names: its Id is not a document id
    [Fact]
    public void OwnerIsStoredWithItsIdAndName()
    {
        ConfirmationPromptMongoDao dao = new ConfirmationPromptMongoDao();
        ConfirmationPromptDao.ConfirmationPrompt prompt = ServicesPrompt(TestIds.Next());
        dao.Insert(prompt);

        Assert.Equal(
            new BsonDocument { { "Id", "token id" }, { "Name", "site" } },
            Stored(prompt)["Owner"].AsBsonDocument);
    }

    // As its string, so that it reads as it did when it was one, and as the API shows it
    [Fact]
    public void IdIsStoredAsItsString()
    {
        ConfirmationPromptMongoDao dao = new ConfirmationPromptMongoDao();
        ConfirmationPromptDao.ConfirmationPrompt prompt = Prompt(TestIds.Next(), 0);
        dao.Insert(prompt);

        Assert.Equal(prompt.Id.ToString(), Stored(prompt)["_id"].AsString);
    }

    // By name, so that adding a state or reordering them does not change what a stored prompt is
    [Fact]
    public void StateIsStoredByName()
    {
        ConfirmationPromptMongoDao dao = new ConfirmationPromptMongoDao();
        ConfirmationPromptDao.ConfirmationPrompt prompt = Prompt(TestIds.Next(), 0);
        dao.Insert(prompt);
        dao.Finish(prompt.Id, ConfirmationPromptState.Declined, Start.AddMinutes(1));

        Assert.Equal("Declined", Stored(prompt)["State"].AsString);
    }

    [Theory]
    [MemberData(nameof(Daos))]
    public void FindPending_ThePlayersOldestFirst(string kind)
    {
        ConfirmationPromptDao dao = MakeDao(kind);
        long accountId = TestIds.Next();
        ConfirmationPromptDao.ConfirmationPrompt second = Prompt(accountId, 2);
        ConfirmationPromptDao.ConfirmationPrompt first = Prompt(accountId, 1);
        ConfirmationPromptDao.ConfirmationPrompt answered = Prompt(accountId, 0);
        ConfirmationPromptDao.ConfirmationPrompt someoneElses = Prompt(TestIds.Next(), 0);
        dao.Insert(second);
        dao.Insert(first);
        dao.Insert(answered);
        dao.Insert(someoneElses);
        dao.Finish(answered.Id, ConfirmationPromptState.Confirmed, Start.AddMinutes(1));

        Assert.Equal([first.Id, second.Id], dao.FindPending(accountId).Select(p => p.Id));
    }

    [Theory]
    [MemberData(nameof(Daos))]
    public void FindExpired_PendingWhoseTimeIsUp(string kind)
    {
        ConfirmationPromptDao dao = MakeDao(kind);
        long accountId = TestIds.Next();
        ConfirmationPromptDao.ConfirmationPrompt older = Prompt(accountId, 0);   // expires at 5
        ConfirmationPromptDao.ConfirmationPrompt newer = Prompt(accountId, 1);   // expires at 6, now
        ConfirmationPromptDao.ConfirmationPrompt notYet = Prompt(accountId, 2);  // expires at 7
        ConfirmationPromptDao.ConfirmationPrompt cancelled = Prompt(accountId, 0);
        foreach (ConfirmationPromptDao.ConfirmationPrompt prompt in new[] { newer, notYet, older, cancelled })
        {
            dao.Insert(prompt);
        }
        dao.Finish(cancelled.Id, ConfirmationPromptState.Cancelled, Start.AddMinutes(1));

        List<Guid> expired = Ids(
            dao.FindExpired(Start.AddMinutes(6)),
            older.Id, newer.Id, notYet.Id, cancelled.Id);

        Assert.Equal([older.Id, newer.Id], expired);
    }

    [Theory]
    [MemberData(nameof(Daos))]
    public void FindRecent_PendingAndRecentlyFinishedNewestFirst(string kind)
    {
        ConfirmationPromptDao dao = MakeDao(kind);
        long accountId = TestIds.Next();
        ConfirmationPromptDao.ConfirmationPrompt finishedLongAgo = Prompt(accountId, 0);
        ConfirmationPromptDao.ConfirmationPrompt finishedJustNow = Prompt(accountId, 1);
        ConfirmationPromptDao.ConfirmationPrompt pending = Prompt(accountId, 2);
        ConfirmationPromptDao.ConfirmationPrompt someoneElses = Prompt(TestIds.Next(), 3);
        foreach (ConfirmationPromptDao.ConfirmationPrompt prompt in new[] { finishedJustNow, pending, finishedLongAgo, someoneElses })
        {
            dao.Insert(prompt);
        }
        dao.Finish(finishedLongAgo.Id, ConfirmationPromptState.Expired, Start.AddMinutes(5));
        dao.Finish(finishedJustNow.Id, ConfirmationPromptState.Confirmed, Start.AddMinutes(10));

        List<Guid> recent = Ids(
            dao.FindRecent(Start.AddMinutes(10), null),
            finishedLongAgo.Id, finishedJustNow.Id, pending.Id, someoneElses.Id);

        Assert.Equal([someoneElses.Id, pending.Id, finishedJustNow.Id], recent);
    }

    // As every prompt's are found, of that token only: not another token's, nor an admin's
    [Theory]
    [MemberData(nameof(Daos))]
    public void FindRecent_OfAToken_OnlyItsOwn(string kind)
    {
        ConfirmationPromptDao dao = MakeDao(kind);
        string tokenId = $"token {Guid.NewGuid()}";
        ConfirmationPromptDao.ConfirmationPrompt finishedLongAgo = TokensPrompt(tokenId, 0);
        ConfirmationPromptDao.ConfirmationPrompt finishedJustNow = TokensPrompt(tokenId, 1);
        ConfirmationPromptDao.ConfirmationPrompt pending = TokensPrompt(tokenId, 2);
        ConfirmationPromptDao.ConfirmationPrompt anotherTokens = TokensPrompt($"token {Guid.NewGuid()}", 3);
        ConfirmationPromptDao.ConfirmationPrompt anAdmins = Prompt(TestIds.Next(), 4);
        foreach (ConfirmationPromptDao.ConfirmationPrompt prompt in
                 new[] { finishedJustNow, anAdmins, pending, anotherTokens, finishedLongAgo })
        {
            dao.Insert(prompt);
        }
        dao.Finish(finishedLongAgo.Id, ConfirmationPromptState.Expired, Start.AddMinutes(5));
        dao.Finish(finishedJustNow.Id, ConfirmationPromptState.Confirmed, Start.AddMinutes(10));

        Assert.Equal(
            [pending.Id, finishedJustNow.Id],
            dao.FindRecent(Start.AddMinutes(10), tokenId).Select(p => p.Id));
    }

    // Not its finished ones, another token's, nor an admin's
    [Theory]
    [MemberData(nameof(Daos))]
    public void CountPending_ATokensPendingOnly(string kind)
    {
        ConfirmationPromptDao dao = MakeDao(kind);
        string tokenId = $"token {Guid.NewGuid()}";
        ConfirmationPromptDao.ConfirmationPrompt answered = TokensPrompt(tokenId);
        foreach (ConfirmationPromptDao.ConfirmationPrompt prompt in new[]
                 {
                     TokensPrompt(tokenId), TokensPrompt(tokenId), answered, TokensPrompt($"token {Guid.NewGuid()}"),
                     Prompt(TestIds.Next(), 0),
                 })
        {
            dao.Insert(prompt);
        }
        dao.Finish(answered.Id, ConfirmationPromptState.Declined, Start.AddMinutes(1));

        Assert.Equal(2, dao.CountPending(tokenId));
        Assert.Equal(0, dao.CountPending($"token {Guid.NewGuid()}"));
    }

    [Theory]
    [MemberData(nameof(Daos))]
    public void Finish_OnlyOnce(string kind)
    {
        ConfirmationPromptDao dao = MakeDao(kind);
        ConfirmationPromptDao.ConfirmationPrompt prompt = Prompt(TestIds.Next(), 0);
        dao.Insert(prompt);

        Assert.True(dao.Finish(prompt.Id, ConfirmationPromptState.Confirmed, Start.AddMinutes(1)));
        Assert.False(dao.Finish(prompt.Id, ConfirmationPromptState.Cancelled, Start.AddMinutes(2)));
        Assert.False(dao.Finish(Guid.NewGuid(), ConfirmationPromptState.Cancelled, Start.AddMinutes(2)));

        ConfirmationPromptDao.ConfirmationPrompt found = dao.Find(prompt.Id)!;
        Assert.Equal(ConfirmationPromptState.Confirmed, found.State);
        Assert.Equal(Start.AddMinutes(1), found.FinishedAt);
    }

    // Mongo deletes a finished prompt FinishedLifetime after it finished, and keeps a pending one, which has no
    // FinishedAt. The deletion itself is Mongo's, once a minute, so only the index is checked.
    [Fact]
    public void FinishedPromptsAreDeletedByTheTtlIndex()
    {
        _ = new ConfirmationPromptMongoDao();

        BsonDocument ttl = EvoS.Framework.DataAccess.Mongo.MongoDB.GetDatabase()
            .GetCollection<BsonDocument>(Collection)
            .Indexes.List().ToList()
            .Single(index => index.Contains("expireAfterSeconds"));

        Assert.Equal(new BsonDocument("FinishedAt", 1), ttl["key"].AsBsonDocument);
        Assert.Equal(ConfirmationPromptDao.FinishedLifetime.TotalSeconds, ttl["expireAfterSeconds"].ToDouble());
    }

    // So that a token's prompts are found without reading everyone's
    [Fact]
    public void TokensPromptsAreIndexed()
    {
        _ = new ConfirmationPromptMongoDao();

        List<BsonDocument> keys = EvoS.Framework.DataAccess.Mongo.MongoDB.GetDatabase()
            .GetCollection<BsonDocument>(Collection)
            .Indexes.List().ToList()
            .Select(index => index["key"].AsBsonDocument)
            .ToList();

        Assert.Contains(new BsonDocument { { "Owner.Id", 1 }, { "State", 1 } }, keys);
    }
}
