using CentralServer.LobbyServer.Admin;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="AccountPenaltyExpiry"/>, each on an instance of its own with an in-memory account store and a
/// fake clock.
/// </summary>
public class AccountPenaltyExpiryTest : EvosTest
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly AccountDao _accounts = DB.CreateInMemory().AccountDao;
    private readonly AccountPenaltyExpiry _expiry;

    public AccountPenaltyExpiryTest(ITestOutputHelper output) : base(output)
    {
        _expiry = new AccountPenaltyExpiry(_accounts, _time);
    }

    private PersistedAccountData MakeAccount()
    {
        long accountId = TestIds.Next();
        PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"penalty{accountId}", 1500, 0, "elo");
        _accounts.CreateAccount(account);
        return account;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    [Fact]
    public void Ban_ClearedWhenItRunsOut()
    {
        PersistedAccountData account = MakeAccount();
        account.AdminComponent.Locked = true;
        account.AdminComponent.LockedUntil = Now.AddHours(1);

        _time.Advance(TimeSpan.FromHours(1) - TimeSpan.FromTicks(1));
        _expiry.RefreshBan(account.AccountId);
        Assert.True(_accounts.GetAccount(account.AccountId).AdminComponent.Locked);

        _time.Advance(TimeSpan.FromTicks(1));
        _expiry.RefreshBan(account.AccountId);
        Assert.False(_accounts.GetAccount(account.AccountId).AdminComponent.Locked);
    }

    [Fact]
    public void Mute_ClearedWhenItRunsOut()
    {
        PersistedAccountData account = MakeAccount();
        account.AdminComponent.Muted = true;
        account.AdminComponent.MutedUntil = Now.AddHours(1);

        _time.Advance(TimeSpan.FromHours(1) - TimeSpan.FromTicks(1));
        _expiry.RefreshMute(account.AccountId);
        Assert.True(_accounts.GetAccount(account.AccountId).AdminComponent.Muted);

        _time.Advance(TimeSpan.FromTicks(1));
        _expiry.RefreshMute(account.AccountId);
        Assert.False(_accounts.GetAccount(account.AccountId).AdminComponent.Muted);
    }

    [Fact]
    public void Refresh_ClearsBothBanAndMute()
    {
        PersistedAccountData account = MakeAccount();
        account.AdminComponent.Locked = true;
        account.AdminComponent.LockedUntil = Now;
        account.AdminComponent.Muted = true;
        account.AdminComponent.MutedUntil = Now;

        _expiry.Refresh(account.AccountId);

        PersistedAccountData after = _accounts.GetAccount(account.AccountId);
        Assert.False(after.AdminComponent.Locked);
        Assert.False(after.AdminComponent.Muted);
    }

    [Fact]
    public void UnknownAccount_WarnsAndDoesNothing()
    {
        long accountId = TestIds.Next();
        using var logs = new LogCapture();

        _expiry.Refresh(accountId);

        Assert.Equal(2, logs.WarningsAbout(accountId).Count);
        Assert.Null(_accounts.GetAccount(accountId));
    }

    // The cached DAO stamps UpdateDate on every save
    [Fact]
    public void NotBannedOrMuted_NotSaved()
    {
        PersistedAccountData account = MakeAccount();
        account.UpdateDate = DateTime.MinValue;

        _expiry.Refresh(account.AccountId);

        Assert.Equal(DateTime.MinValue, account.UpdateDate);
    }
}
