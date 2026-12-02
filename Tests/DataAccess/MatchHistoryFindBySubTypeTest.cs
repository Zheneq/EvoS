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
    internal const string SubType = "Deathmatch@SubTypes";
    // Played as by a player controlling three characters, in a game played and recorded as SubType
    internal const string Asymmetric = "Asymmetric3Deathmatch@SubTypes";
    private static readonly DateTime Start = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    public static TheoryData<string> Daos => new() { "mongo", "memory" };

    private static MatchHistoryDao MakeDao(string kind)
    {
        return kind == "mongo" ? new MatchHistoryMongoDao() : DB.CreateInMemory().MatchHistoryDao;
    }

    // processCode names the match. subType: the game's, as recorded (none if null); playedAs: the account's, subType if
    // null. numControlledCharacters: the player's actors, recorded with an opponent's; no actors at all if null.
    internal static MatchHistoryDao.MatchEntry Match(
        long accountId,
        string processCode,
        int hoursAfterStart,
        GameType gameType = GameType.PvP,
        string? subType = SubType,
        string? playedAs = null,
        int? numControlledCharacters = 1)
    {
        return new MatchHistoryDao.MatchEntry
        {
            AccountId = accountId,
            SubType = playedAs ?? subType,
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
        string subType = SubType,
        int limit = 10,
        DateTime? since = null)
    {
        return dao.FindBySubType(new MatchHistoryDao.SubTypeQuery(
                accountId, GameType.PvP, subType, since ?? DateTime.MinValue, limit))
            .Select(match => match.GameServerProcessCode)
            .ToList();
    }

    // Of the game type, played as the sub type (not as recorded), newest first
    [Theory]
    [MemberData(nameof(Daos))]
    public void FindBySubType_OnlyMatchesPlayedAsTheSubType(string kind)
    {
        MatchHistoryDao dao = MakeDao(kind);
        long accountId = TestIds.Next();
        dao.Save(
        [
            Match(accountId, "oldest", 0),
            Match(accountId, "asymmetric", 1, playedAs: Asymmetric, numControlledCharacters: 3),
            Match(accountId, "other sub type", 2, subType: "Other@SubTypes"),
            Match(accountId, "coop", 3, gameType: GameType.Coop),
            Match(accountId, "newest", 4),
            Match(TestIds.Next(), "someone else's", 5),
        ]);

        Assert.Equal(["newest", "oldest"], Find(dao, accountId));
        Assert.Equal(["asymmetric"], Find(dao, accountId, Asymmetric));
    }

    [Theory]
    [MemberData(nameof(Daos))]
    public void FindBySubType_Limited_TheNewest(string kind)
    {
        MatchHistoryDao dao = MakeDao(kind);
        long accountId = TestIds.Next();
        dao.Save([Match(accountId, "oldest", 0), Match(accountId, "middle", 1), Match(accountId, "newest", 2)]);

        Assert.Equal(["newest", "middle"], Find(dao, accountId, limit: 2));
    }

    // Created at the start time or later
    [Theory]
    [MemberData(nameof(Daos))]
    public void FindBySubType_CreatedBeforeSince_LeftOut(string kind)
    {
        MatchHistoryDao dao = MakeDao(kind);
        long accountId = TestIds.Next();
        dao.Save([Match(accountId, "oldest", 0), Match(accountId, "middle", 1), Match(accountId, "newest", 2)]);

        Assert.Equal(["newest", "middle"], Find(dao, accountId, since: Start.AddHours(1)));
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
            Match(accountId, "asymmetric", 0, playedAs: Asymmetric, numControlledCharacters: 3),
            ..Enumerable.Range(1, MatchHistoryDao.LIMIT).Select(i => Match(accountId, $"base {i}", i)),
        ]);

        Assert.DoesNotContain(dao.Find(accountId), match => match.GameServerProcessCode == "asymmetric");
        Assert.Equal(["asymmetric"], Find(dao, accountId, Asymmetric));
    }
}
