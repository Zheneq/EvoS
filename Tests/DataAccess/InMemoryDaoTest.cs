using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using Tests.Lib;

namespace Tests.DataAccess;

/// <summary>
/// The DAOs of the no-database mode keep what they are given for the life of the process, behind the same cached
/// decorators <c>DB</c> puts in front of them. Each test takes a set of its own (<see cref="DB.CreateInMemory"/>).
/// </summary>
public class InMemoryDaoTest
{
    [Fact]
    public void AccountSurvivesCacheEviction()
    {
        AccountDao accounts = DB.CreateInMemory().AccountDao;
        long accountId = TestIds.Next();
        accounts.CreateAccount(MakeAccount(accountId));

        foreach (long other in TestIds.Next(5_000))
        {
            accounts.CreateAccount(MakeAccount(other));
            accounts.GetAccount(other);
        }

        Assert.NotNull(accounts.GetAccount(accountId));
    }

    [Fact]
    public void UpdatedAccountIsTheSameInstance()
    {
        AccountDao accounts = DB.CreateInMemory().AccountDao;
        long accountId = TestIds.Next();
        PersistedAccountData account = MakeAccount(accountId);
        accounts.CreateAccount(account);

        account.Handle = "changed#123";
        accounts.UpdateAccount(account);

        Assert.Same(account, accounts.GetAccount(accountId));
    }

    [Fact]
    public void UserCountCountsCreatedAccounts()
    {
        AccountDao accounts = DB.CreateInMemory().AccountDao;

        foreach (long accountId in TestIds.Next(3))
        {
            accounts.CreateAccount(MakeAccount(accountId));
        }

        Assert.Equal(3, accounts.GetUserCount());
    }

    // The lookup the admin API's match history uses
    [Fact]
    public void SavedMatchesAreFoundBeforeAndAfterATime()
    {
        MatchHistoryDao matches = DB.CreateInMemory().MatchHistoryDao;
        long accountId = TestIds.Next();
        DateTime start = new(2026, 11, 16, 12, 0, 0, DateTimeKind.Utc);
        matches.Save(
        [
            MakeMatch(accountId, "first", start),
            MakeMatch(accountId, "second", start.AddHours(1)),
            MakeMatch(accountId, "third", start.AddHours(2)),
            MakeMatch(TestIds.Next(), "someone else's", start.AddHours(1)),
        ]);

        Assert.Equal(
            ["second", "third"],
            matches.Find(accountId, isAfter: true, start.AddHours(1), 10).Select(m => m.GameServerProcessCode));
        Assert.Equal(
            ["first", "second"],
            matches.Find(accountId, isAfter: false, start.AddHours(1), 10).Select(m => m.GameServerProcessCode));
    }

    [Fact]
    public void InMemorySetsShareNothing()
    {
        DB first = DB.CreateInMemory();
        DB second = DB.CreateInMemory();
        long accountId = TestIds.Next();

        first.AccountDao.CreateAccount(MakeAccount(accountId));

        Assert.NotNull(first.AccountDao.GetAccount(accountId));
        Assert.Null(second.AccountDao.GetAccount(accountId));
        Assert.Null(DB.Get().AccountDao.GetAccount(accountId));
    }

    private static PersistedAccountData MakeAccount(long accountId)
    {
        return TestAccountHelper.MakeAccount(accountId, $"memory{accountId}", 1500, 0, "elo");
    }

    private static MatchHistoryDao.MatchEntry MakeMatch(long accountId, string processCode, DateTime createDate)
    {
        return new MatchHistoryDao.MatchEntry
        {
            AccountId = accountId,
            Data = new PersistedCharacterMatchData { GameServerProcessCode = processCode, CreateDate = createDate },
        };
    }
}
