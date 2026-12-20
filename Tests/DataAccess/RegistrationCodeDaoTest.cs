using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.DataAccess.Mongo;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests.DataAccess;

/// <summary>
/// <see cref="RegistrationCodeDao"/> on Mongo (Mongo2Go, <see cref="DbTestFramework"/>) and in memory
/// (<see cref="DB.CreateInMemory"/>), which answer alike. The Mongo collection is shared, so each test uses Discord
/// users of its own.
/// </summary>
public class RegistrationCodeDaoTest(ITestOutputHelper output) : EvosTest(output)
{
    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    public static TheoryData<string> Daos => new() { "mongo", "memory" };

    private static RegistrationCodeDao MakeDao(string kind)
    {
        return kind == "mongo" ? new RegistrationCodeMongoDao() : DB.CreateInMemory().RegistrationCodeDao;
    }

    private static ulong NewDiscordUserId() => (ulong)TestIds.Next();

    private static RegistrationCodeDao.RegistrationCodeEntry Code(
        ulong discordUserId,
        RegistrationCodeDao.RegistrationState state = RegistrationCodeDao.RegistrationState.Issued) => new()
    {
        Code = Guid.NewGuid().ToString(),
        State = state,
        IssuedTo = "requested",
        RequestedAt = Start,
        IssuedAt = Start,
        ExpiresAt = Start.AddDays(1),
        DiscordUserId = discordUserId,
    };

    // Registered with the given hours after Start
    private static RegistrationCodeDao.RegistrationCodeEntry Used(RegistrationCodeDao.RegistrationCodeEntry code, int hours)
    {
        code.UsedBy = TestIds.Next();
        code.UsedAt = Start.AddHours(hours);
        return code;
    }

    [Theory]
    [MemberData(nameof(Daos))]
    public void FindUsedByDiscordUser_FindsTheUsersUsedCodesEarliestFirst(string kind)
    {
        RegistrationCodeDao dao = MakeDao(kind);
        ulong discordUserId = NewDiscordUserId();
        RegistrationCodeDao.RegistrationCodeEntry later = Used(Code(discordUserId), hours: 2);
        RegistrationCodeDao.RegistrationCodeEntry earlier = Used(Code(discordUserId), hours: 1);
        dao.Save(later);
        dao.Save(earlier);
        dao.Save(Code(discordUserId));
        dao.Save(Code(discordUserId, RegistrationCodeDao.RegistrationState.Requested));
        dao.Save(Code(discordUserId, RegistrationCodeDao.RegistrationState.Declined));
        dao.Save(Used(Code(NewDiscordUserId()), hours: 1));

        Assert.Equal(
            [earlier.Code, later.Code],
            dao.FindUsedByDiscordUser(discordUserId, 10).Select(e => e.Code));
        Assert.Empty(dao.FindUsedByDiscordUser(NewDiscordUserId(), 10));
    }

    [Theory]
    [MemberData(nameof(Daos))]
    public void FindUsedByDiscordUser_FindsNoMoreThanTheLimit(string kind)
    {
        RegistrationCodeDao dao = MakeDao(kind);
        ulong discordUserId = NewDiscordUserId();
        RegistrationCodeDao.RegistrationCodeEntry first = Used(Code(discordUserId), hours: 1);
        RegistrationCodeDao.RegistrationCodeEntry second = Used(Code(discordUserId), hours: 2);
        dao.Save(first);
        dao.Save(second);
        dao.Save(Used(Code(discordUserId), hours: 3));

        Assert.Equal(
            [first.Code, second.Code],
            dao.FindUsedByDiscordUser(discordUserId, 2).Select(e => e.Code));
    }
}
