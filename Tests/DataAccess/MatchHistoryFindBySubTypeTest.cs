using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.DataAccess.Mongo;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests.DataAccess;

/// <summary>
/// <see cref="MatchHistoryDao.FindBySubType"/> on the Mongo DAO (Mongo2Go, <see cref="DbTestFramework"/>) and on the
/// no-database set (the cached DAO in front of the in-memory one, <see cref="DB.CreateInMemory"/>), which answer
/// alike. The Mongo collection is shared, so each test uses accounts of its own.
/// </summary>
public class MatchHistoryFindBySubTypeTest(ITestOutputHelper output) : EvosTest(output)
{
    private const string SubType = "Deathmatch@SubTypes";
    private static readonly DateTime Start = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    public static TheoryData<string> Daos => new() { "mongo", "memory" };

    private static MatchHistoryDao MakeDao(string kind)
    {
        return kind == "mongo" ? new MatchHistoryMongoDao() : DB.CreateInMemory().MatchHistoryDao;
    }

    // processCode names the match. numControlledCharacters: the player's actors, recorded with an opponent's; no
    // actors at all if null.
    private static MatchHistoryDao.MatchEntry Match(
        long accountId,
        string processCode,
        int hoursAfterStart,
        GameType gameType = GameType.PvP,
        string subType = SubType,
        int? numControlledCharacters = 1)
    {
        return new MatchHistoryDao.MatchEntry
        {
            AccountId = accountId,
            Data = new PersistedCharacterMatchData
            {
                GameServerProcessCode = processCode,
                CreateDate = Start.AddHours(hoursAfterStart),
                MatchComponent = new MatchComponent
                {
                    GameType = gameType,
                    SubTypeLocTag = subType,
                    MatchTime = Start.AddHours(hoursAfterStart),
                    Actors = numControlledCharacters is null
                        ? null
                        :
                        [
                            ..Enumerable.Repeat(
                                new MatchComponent.Actor { Character = CharacterType.Scoundrel, IsPlayer = true },
                                numControlledCharacters.Value),
                            new MatchComponent.Actor { Character = CharacterType.Tracker, IsPlayer = false },
                        ],
                },
            },
        };
    }

    // since: none if null
    private static List<string> Find(
        MatchHistoryDao dao,
        long accountId,
        int numControlledCharacters,
        int limit = 10,
        DateTime? since = null)
    {
        return dao.FindBySubType(new MatchHistoryDao.SubTypeQuery(
                accountId, GameType.PvP, SubType, numControlledCharacters, since ?? DateTime.MinValue, limit))
            .Select(match => match.GameServerProcessCode)
            .ToList();
    }

    // Of the game type and sub type, with as many of the player's actors (a match recorded without actors counts as
    // one), newest first
    [Theory]
    [MemberData(nameof(Daos))]
    public void FindBySubType_OnlyMatchesOfTheSubTypeWithAsManyCharacters(string kind)
    {
        MatchHistoryDao dao = MakeDao(kind);
        long accountId = TestIds.Next();
        dao.Save(
        [
            Match(accountId, "oldest", 0),
            Match(accountId, "three characters", 1, numControlledCharacters: 3),
            Match(accountId, "other sub type", 2, subType: "Other@SubTypes"),
            Match(accountId, "coop", 3, gameType: GameType.Coop),
            Match(accountId, "no actors", 4, numControlledCharacters: null),
            Match(accountId, "newest", 5),
            Match(TestIds.Next(), "someone else's", 6),
        ]);

        Assert.Equal(["newest", "no actors", "oldest"], Find(dao, accountId, 1));
        Assert.Equal(["three characters"], Find(dao, accountId, 3));
    }

    [Theory]
    [MemberData(nameof(Daos))]
    public void FindBySubType_Limited_TheNewest(string kind)
    {
        MatchHistoryDao dao = MakeDao(kind);
        long accountId = TestIds.Next();
        dao.Save([Match(accountId, "oldest", 0), Match(accountId, "middle", 1), Match(accountId, "newest", 2)]);

        Assert.Equal(["newest", "middle"], Find(dao, accountId, 1, limit: 2));
    }

    // Created at the start time or later
    [Theory]
    [MemberData(nameof(Daos))]
    public void FindBySubType_CreatedBeforeSince_LeftOut(string kind)
    {
        MatchHistoryDao dao = MakeDao(kind);
        long accountId = TestIds.Next();
        dao.Save([Match(accountId, "oldest", 0), Match(accountId, "middle", 1), Match(accountId, "newest", 2)]);

        Assert.Equal(["newest", "middle"], Find(dao, accountId, 1, since: Start.AddHours(1)));
    }

    // What it is for: the latest matches of any kind (Find) can leave out every match of a role played rarely
    [Theory]
    [MemberData(nameof(Daos))]
    public void FindBySubType_MatchBehindTheLatestOfAnyKind_Found(string kind)
    {
        MatchHistoryDao dao = MakeDao(kind);
        long accountId = TestIds.Next();
        dao.Save(
        [
            Match(accountId, "three characters", 0, numControlledCharacters: 3),
            ..Enumerable.Range(1, MatchHistoryDao.LIMIT).Select(i => Match(accountId, $"one character {i}", i)),
        ]);

        Assert.DoesNotContain(dao.Find(accountId), match => match.GameServerProcessCode == "three characters");
        Assert.Equal(["three characters"], Find(dao, accountId, 3));
    }
}
