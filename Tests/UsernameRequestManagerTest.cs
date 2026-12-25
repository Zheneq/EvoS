using CentralServer.LobbyServer;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>Tests for <see cref="UsernameRequestManager"/>: a request is answered once, and Discord hears of it.</summary>
public class UsernameRequestManagerTest : EvosTest
{
    private const long Admin = 1;
    private const ulong DiscordUser = 42;

    private readonly FakeTimeProvider _time = new();
    private readonly DB _db = DB.CreateInMemory();
    private readonly UsernameRequestManager _requests;
    private readonly List<string> _raised = [];

    public UsernameRequestManagerTest(ITestOutputHelper output) : base(output)
    {
        _requests = new UsernameRequestManager(_db.RegistrationCodeDao, _db.LoginDao, _time);
        _requests.OnApproved += entry => _raised.Add($"approved {entry.IssuedTo}");
        _requests.OnDeclined += entry => _raised.Add($"declined {entry.IssuedTo}: {entry.DeclineReason}");
        _db.RegistrationCodeDao.Save(new RegistrationCodeDao.RegistrationCodeEntry
        {
            Code = "code",
            State = RegistrationCodeDao.RegistrationState.Requested,
            IssuedTo = "newbie",
            DiscordUserId = DiscordUser,
        });
    }

    [Fact]
    public void Approve_IssuesTheCode_Once()
    {
        Assert.Equal(UsernameRequestManager.Result.Success, _requests.Approve(DiscordUser, "newbie", Admin, "admin", out _));

        RegistrationCodeDao.RegistrationCodeEntry entry = _db.RegistrationCodeDao.Find("code");
        Assert.Equal(RegistrationCodeDao.RegistrationState.Issued, entry.State);
        Assert.Equal((Admin, _time.GetUtcNow().UtcDateTime), (entry.IssuedBy, entry.IssuedAt));
        Assert.True(entry.ExpiresAt > entry.IssuedAt);

        Assert.Equal(UsernameRequestManager.Result.NotFound, _requests.Approve(DiscordUser, "newbie", Admin, "admin", out _));
        Assert.Equal(["approved newbie"], _raised);
    }

    [Fact]
    public void Approve_UsernameTakenMeanwhile_Refused()
    {
        _db.LoginDao.Save(new LoginDao.LoginEntry { AccountId = TestIds.Next(), Username = "newbie", Salt = "", Hash = "" });

        Assert.Equal(
            UsernameRequestManager.Result.UsernameTaken, _requests.Approve(DiscordUser, "newbie", Admin, "admin", out _));

        Assert.Empty(_raised);
    }

    [Fact]
    public void Decline_KeepsTheReason()
    {
        Assert.Equal(
            UsernameRequestManager.Result.Success,
            _requests.Decline(DiscordUser, "newbie", "too short", Admin, "admin", out _));

        Assert.Equal(["declined newbie: too short"], _raised);
    }
}
