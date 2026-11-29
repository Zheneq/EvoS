using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using log4net;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

public class MatchmakerTest : EvosTest
{
    private static readonly ILog log = LogManager.GetLogger(typeof(MatchmakerTest));
    private const string EloKey = "elo_key";

    private static readonly Dictionary<long, PersistedAccountData> Accounts = new()
    {
        { 1, MakeAccount(1, "Psycho", 2260, 2) },
        { 2, MakeAccount(2, "Donut", 2180, 2) },
        { 3, MakeAccount(3, "Kid", 2070, 2) },
        { 4, MakeAccount(4, "Goose", 2050, 2) },
        { 5, MakeAccount(5, "Joke", 2050, 2) },
        { 6, MakeAccount(6, "Dozen", 2040, 2) },
        { 7, MakeAccount(7, "Script", 1990, 2) },
        { 8, MakeAccount(8, "Dream", 1960, 2) },
        { 9, MakeAccount(9, "Dolly", 1910, 2) },
        { 10, MakeAccount(10, "Darkness", 1860, 2) },
        { 11, MakeAccount(11, "Assault", 1560, 2) },
        { 12, MakeAccount(12, "Grounded", 1550, 2) },
        { 13, MakeAccount(13, "Crossbow", 1500, 2) },
        { 14, MakeAccount(14, "Hammer", 1500, 1) },
        { 15, MakeAccount(15, "Everyone", 1500, 1) },
        { 16, MakeAccount(16, "Cater", 1500, 0) },
        { 17, MakeAccount(17, "Crackle", 1500, 0) },
        { 18, MakeAccount(18, "Doe", 1460, 2) },
        { 19, MakeAccount(19, "Adult", 1450, 2) },
        { 20, MakeAccount(20, "Geek", 1340, 2) },
        { 21, MakeAccount(21, "Pie", 1230, 2) },
        { 22, MakeAccount(22, "Medic", 1060, 2) },
    };

    public MatchmakerTest(ITestOutputHelper testOutputHelper) : base(testOutputHelper)
    {
    }

    [Fact]
    public void Test()
    {
        Matchmaker matchmaker = MakeMatchmaker(new MatchmakingConfiguration
        {
            MaxTeamEloDifferenceStart = 20,
            MaxTeamEloDifference = 70,
            MaxTeamEloDifferenceWaitTime = TimeSpan.FromMinutes(5),

            TeamEloDifferenceWeight = 3,
            TeammateEloDifferenceWeight = 1,
            WaitingTimeWeight = 5,
            WaitingTimeWeightCap = TimeSpan.FromMinutes(15),
            TeammateEloDifferenceWeightCap = 250,
        });

        DateTime now = DateTime.UtcNow;
        int i = 0;
        List<Matchmaker.MatchmakingGroup> queuedGroups =
        [
            new(i++, Players([1, 2]), now - TimeSpan.FromMinutes(2)),
            new(i++, Players([3, 4, 5, 6]), now - TimeSpan.FromMinutes(1)),
            new(i++, Players([7]), now - TimeSpan.FromMinutes(2)),
            new(i++, Players([8]), now - TimeSpan.FromMinutes(2)),
            new(i++, Players([9]), now - TimeSpan.FromMinutes(3)),
            new(i++, Players([10]), now - TimeSpan.FromMinutes(3)),
            new(i++, Players([11]), now - TimeSpan.FromMinutes(4)),
            new(i++, Players([12]), now - TimeSpan.FromMinutes(8))
        ];
        
        List<Matchmaker.ScoredMatch> matchesRanked = matchmaker.GetMatchesRanked(queuedGroups, now);

        foreach (Matchmaker.ScoredMatch match in matchesRanked)
        {
            log.Info($"{match}");
        }
    }

    [Fact]
    public void TestTryToWaitIfUnbalanced()
    {
        Matchmaker matchmaker = MakeMatchmaker(new MatchmakingConfiguration
        {
            MaxTeamEloDifferenceStart = 20,
            MaxTeamEloDifference = 30,
            MaxTeamEloDifferenceWaitTime = TimeSpan.FromMinutes(10),
        });

        DateTime now = DateTime.UtcNow;
        int i = 0;
        List<Matchmaker.MatchmakingGroup> queuedGroups =
        [
            new(i++, Players([1, 2]), now - TimeSpan.FromSeconds(30)),
            new(i++, Players([3, 4, 5, 6]), now - TimeSpan.FromSeconds(1)),
            new(i++, Players([8]), now - TimeSpan.FromSeconds(50)),
            new(i++, Players([9]), now - TimeSpan.FromSeconds(50))
        ];
        
        List<Matchmaker.ScoredMatch> matchesRanked = matchmaker.GetMatchesRanked(queuedGroups, now);
        Assert.Empty(matchesRanked);
        matchesRanked = matchmaker.GetMatchesRanked(queuedGroups,  now + TimeSpan.FromMinutes(10));
        Assert.Single(matchesRanked);
    }

    [Fact]
    public void TestDoNotMatchUnbalanced()
    {
        Matchmaker matchmaker = MakeMatchmaker(new MatchmakingConfiguration
        {
            MaxTeamEloDifferenceStart = 20,
            MaxTeamEloDifference = 20,
            MaxTeamEloDifferenceWaitTime = TimeSpan.FromMinutes(10),
            FallbackTime = TimeSpan.FromMinutes(60),
        });

        DateTime now = DateTime.UtcNow;
        int i = 0;
        List<Matchmaker.MatchmakingGroup> queuedGroups =
        [
            new(i++, Players([1, 2]), now - TimeSpan.FromMinutes(30)),
            new(i++, Players([3, 4, 5, 6]), now - TimeSpan.FromMinutes(30)),
            new(i++, Players([8]), now - TimeSpan.FromMinutes(50)),
            new(i++, Players([9]), now - TimeSpan.FromMinutes(50))
        ];
        
        List<Matchmaker.ScoredMatch> matchesRanked = matchmaker.GetMatchesRanked(queuedGroups, now);
        Assert.Empty(matchesRanked);
    }
    
    [Theory]
    [InlineData(8, 35)]  // = 8!/(4!*4!) / 2
    [InlineData(12, 17325)] // = 12!/(8!*4!) * 8!/(4!*4!) / 2
    // combinations = C^{n}_{4} * C^{n-4}_{4} / 2 (combinations for 1st team * combinations for 2nd team * half for symmetry)
    public void TestCombinations(int players, int combinations)
    {
        Matchmaker matchmaker = MakeMatchmaker(new MatchmakingConfiguration
        {
            MaxTeamEloDifferenceStart = 2000,
            MaxTeamEloDifference = 2000,
        });

        DateTime now = DateTime.UtcNow;
        List<Matchmaker.MatchmakingGroup> queuedGroups = [];
        for (int i = 1; i <= players; i++)
        {
            queuedGroups.Add( new(i, Players([i]), now));
        }
        
        List<Matchmaker.ScoredMatch> matchesRanked = matchmaker.GetMatchesRanked(queuedGroups, now);
        Assert.Equal(combinations, matchesRanked.Count);
    }

    [Theory]
    [InlineData(0f, 0.298)] // sqrt(10² / 5 groups) / 15
    [InlineData(0.5f, 0.413)] // sqrt(2.5 * 10² / 6.5 total weight) / 15
    [InlineData(1f, 0.471)] // sqrt(4 * 10² / 8 players) / 15
    public void TestWaitingTimeGroupMemberFactor(float groupMemberFactor, double expectedScore)
    {
        MatchmakingConfiguration conf = WaitingTimeOnlyConfiguration();
        conf.WaitingTimeWeight = 1;
        conf.WaitingTimeWeightCap = TimeSpan.FromMinutes(15);
        conf.WaitingTimeGroupMemberFactor = groupMemberFactor;
        Matchmaker matchmaker = MakeMatchmaker(conf);

        DateTime now = DateTime.UtcNow;
        int i = 0;
        List<Matchmaker.MatchmakingGroup> queuedGroups =
        [
            new(i++, Players([3, 4, 5, 6]), now - TimeSpan.FromMinutes(10)),
            new(i++, Players([7]), now),
            new(i++, Players([8]), now),
            new(i++, Players([9]), now),
            new(i++, Players([10]), now)
        ];

        List<Matchmaker.ScoredMatch> matchesRanked = matchmaker.GetMatchesRanked(queuedGroups, now);
        Assert.Single(matchesRanked);
        Assert.Equal(expectedScore, matchesRanked[0].Score, 3);
    }

    [Theory]
    [InlineData(0f, 0.083)] // 10/15 / 8 seats
    [InlineData(0.5f, 0.208)] // 2.5 * 10/15 / 8 seats
    [InlineData(1f, 0.333)] // 4 * 10/15 / 8 seats
    public void TestSeatedWaitingTimeGroupMemberFactor(float groupMemberFactor, double expectedScore)
    {
        MatchmakingConfiguration conf = WaitingTimeOnlyConfiguration();
        conf.SeatedWaitingTimeWeight = 1;
        conf.SeatedWaitingTimeWeightCap = TimeSpan.FromMinutes(15);
        conf.WaitingTimeGroupMemberFactor = groupMemberFactor;
        Matchmaker matchmaker = MakeMatchmaker(conf);

        DateTime now = DateTime.UtcNow;
        int i = 0;
        List<Matchmaker.MatchmakingGroup> queuedGroups =
        [
            new(i++, Players([3, 4, 5, 6]), now - TimeSpan.FromMinutes(10)),
            new(i++, Players([7]), now),
            new(i++, Players([8]), now),
            new(i++, Players([9]), now),
            new(i++, Players([10]), now)
        ];

        List<Matchmaker.ScoredMatch> matchesRanked = matchmaker.GetMatchesRanked(queuedGroups, now);
        Assert.Single(matchesRanked);
        Assert.Equal(expectedScore, matchesRanked[0].Score, 3);
    }

    [Fact]
    public void TestSeatedWaitingTimeSeatsEveryLongWaiter()
    {
        // 3 long waiters and 7 fresh solos: every match seats at least one long waiter.
        // Root mean square is capped for matches with 2 and 3 long waiters alike, the seated sum is not.
        MatchmakingConfiguration conf = WaitingTimeOnlyConfiguration();
        conf.SeatedWaitingTimeWeight = 1;
        conf.SeatedWaitingTimeWeightCap = TimeSpan.FromMinutes(15);
        Matchmaker matchmaker = MakeMatchmaker(conf);

        DateTime now = DateTime.UtcNow;
        List<Matchmaker.MatchmakingGroup> queuedGroups = [];
        for (int i = 1; i <= 10; i++)
        {
            queuedGroups.Add(new(i, Players([i]), i <= 3 ? now - TimeSpan.FromMinutes(40) : now));
        }

        List<Matchmaker.ScoredMatch> matchesRanked = matchmaker.GetMatchesRanked(queuedGroups, now);
        const int matchesWithAllLongWaiters = 735; // = 7!/(5!*2!) * 8!/(4!*4!) / 2
        Assert.Equal(0.375, matchesRanked[0].Score, 3); // 3 capped waiters / 8 seats
        Assert.All(
            matchesRanked.Take(matchesWithAllLongWaiters),
            m => Assert.Superset(
                new HashSet<long> { 1, 2, 3 },
                m.Match.TeamA.AccountIds.Concat(m.Match.TeamB.AccountIds).ToHashSet()));
        Assert.Equal(0.25, matchesRanked[matchesWithAllLongWaiters].Score, 3); // 2 capped waiters / 8 seats
    }

    [Fact]
    public void TestUnpickedRemoteCharacterCountsAsFill()
    {
        // A remote slot is None until picked, or after its character is picked for the main slot
        PersistedAccountData remoteAccount = MakeAccount(23, "Remote", 1500, 2);
        remoteAccount.AccountComponent.LastRemoteCharacters = [CharacterType.None];
        Dictionary<long, PersistedAccountData> accounts = new(Accounts) { { 23, remoteAccount } };
        Matchmaker matchmaker = new MatchmakerRanked(
            AccountDaoWith(accounts),
            GameType.PvP,
            new GameSubType
            {
                LocalizedName = "Test",
                TeamAPlayers = 4,
                TeamBPlayers = 4
            },
            () => new MatchmakingConfiguration
            {
                MaxTeamEloDifferenceStart = 2000,
                MaxTeamEloDifference = 2000,
            });

        DateTime now = DateTime.UtcNow;
        List<Matchmaker.MatchmakingGroup> queuedGroups = [new(0, [new QueuePlayerData(23, EloKey, null, 1, 2)], now)];
        for (int i = 1; i <= 6; i++)
        {
            queuedGroups.Add(new(i, Players([i]), now));
        }

        List<Matchmaker.ScoredMatch> matchesRanked = matchmaker.GetMatchesRanked(queuedGroups, now);
        Assert.NotEmpty(matchesRanked);
        Assert.All(
            matchesRanked.SelectMany(m => m.Match.TeamA.MatchPlayerDataList.Concat(m.Match.TeamB.MatchPlayerDataList)),
            data => Assert.DoesNotContain(CharacterType.None, data.SelectedCharacters));
    }

    [Fact]
    public void TestFifo()
    {
        AccountDao dao = AccountDaoWith(Accounts);
        Matchmaker matchmaker = new MatchmakerFifo(
            dao,
            GameType.PvP,
            new GameSubType
            {
                LocalizedName = "Test",
                TeamAPlayers = 1,
                TeamBPlayers = 0
            });

        HelperTestFifo(matchmaker);
    }

    [Fact]
    public void TestSingleGroupFifo()
    {
        AccountDao dao = AccountDaoWith(Accounts);
        Matchmaker matchmaker = new MatchmakerSingleGroup(
            dao,
            GameType.PvP,
            new GameSubType
            {
                LocalizedName = "Test",
                TeamAPlayers = 1,
                TeamBPlayers = 0
            });

        HelperTestFifo(matchmaker);
    }

    private static void HelperTestFifo(Matchmaker matchmaker)
    {
        DateTime now = DateTime.UtcNow;
        int i = 0;
        List<Matchmaker.MatchmakingGroup> queuedGroups =
        [
            new(i++, Players([1]), now - TimeSpan.FromMinutes(2)),
            new(i++, Players([2, 3]), now - TimeSpan.FromMinutes(4)),
            new(i++, Players([4]), now - TimeSpan.FromMinutes(3)),
            new(i++, Players([5]), now - TimeSpan.FromMinutes(1))
        ];
        
        List<Matchmaker.ScoredMatch> matchesRanked = matchmaker.GetMatchesRanked(queuedGroups, now);
        Assert.NotEmpty(matchesRanked);
        Assert.NotEmpty(matchesRanked[0].Match.TeamA.AccountIds);
        Assert.Equal(4, matchesRanked[0].Match.TeamA.AccountIds[0]);
    }

    private static Matchmaker MakeMatchmaker(MatchmakingConfiguration conf)
    {
        AccountDao dao = AccountDaoWith(Accounts);
        Matchmaker matchmaker = new MatchmakerRanked(
            dao,
            GameType.PvP,
            new GameSubType
            {
                LocalizedName = "Test",
                TeamAPlayers = 4,
                TeamBPlayers = 4
            },
            () => conf);
        return matchmaker;
    }

    // Confidence levels are compared by character: a player controlling 3 characters and one more against 4 players,
    // all at the same level, are balanced. Counted by player, the sums would be 4 and 8, and the factor 0.
    [Fact]
    public void TeamConfidenceBalance_PlayerControllingSeveral_CountedByCharacters()
    {
        AccountDao dao = AccountDaoWith(Enumerable.Range(1, 6).ToDictionary(
            id => (long)id,
            id => MakeAccount(id, $"P{id}", 1500, 2)));
        DateTime now = DateTime.UtcNow;
        List<Matchmaker.MatchmakingGroup> teamA =
        [
            new(1, [new QueuePlayerData(1, EloKey, null, 1, 3)], now),
            new(2, Players([2]), now),
        ];
        List<Matchmaker.MatchmakingGroup> teamB = Enumerable.Range(3, 4)
            .Select(id => new Matchmaker.MatchmakingGroup(id, Players([id]), now))
            .ToList();

        float factor = MatchmakerRanked.GetTeamConfidenceBalanceFactor(new Matchmaker.Match(dao, teamA, teamB));

        Assert.Equal(1f, factor);
    }

    // Lets any match through and zeroes every weight, so the score consists of waiting time factors alone
    private static MatchmakingConfiguration WaitingTimeOnlyConfiguration()
    {
        return new MatchmakingConfiguration
        {
            MaxTeamEloDifferenceStart = 2000,
            MaxTeamEloDifference = 2000,
            TeamEloDifferenceWeight = 0,
            TeammateEloDifferenceWeight = 0,
            TeamCompositionWeight = 0,
            TeamBlockWeight = 0,
            WaitingTimeWeight = 0,
            TeamConfidenceBalanceWeight = 0,
            AsymmetricWeight = 0,
            TieBreakerWeight = 0,
        };
    }

    // An in-memory account store of the test's own with these accounts
    private static AccountDao AccountDaoWith(Dictionary<long, PersistedAccountData> accounts)
    {
        AccountDao dao = DB.CreateInMemory().AccountDao;
        foreach (PersistedAccountData account in accounts.Values)
        {
            dao.CreateAccount(account);
        }
        return dao;
    }

    private static PersistedAccountData MakeAccount(long accId, string username, float elo, int eloConfidenceLevel)
    {
        return TestAccountHelper.MakeAccount(accId, username, elo, eloConfidenceLevel, EloKey);
    }

    private static List<QueuePlayerData> Players(List<long> ids)
    {
        return ids.Select(id => new QueuePlayerData(id, EloKey, null, 1, 1)).ToList();
    }
}
