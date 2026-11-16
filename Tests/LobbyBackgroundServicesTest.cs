using CentralServer;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// One run of the hosted services <see cref="LobbyServices.AddLobbyBackgroundServices"/> registers (the group request
/// expiry is in <see cref="GroupManagerTest"/>). The only test class that reads the audience gauge (doc 11).
/// </summary>
public class LobbyBackgroundServicesTest(ITestOutputHelper output) : EvosTest(output)
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task MatchmakingService_UpdatesTheQueues()
    {
        Mock<IMatchmakingManager> matchmaking = new();

        await new MatchmakingService(matchmaking.Object, _time).RunOnceAsync();

        matchmaking.Verify(manager => manager.Update(), Times.Once);
    }

    [Fact]
    public async Task ServerStatisticsService_CountsLoginsPerWindow()
    {
        AccountDao accounts = DB.CreateInMemory().AccountDao;
        TimeSpan[] lastLogins = [TimeSpan.FromHours(2), TimeSpan.FromDays(3), TimeSpan.FromDays(10), TimeSpan.FromDays(40)];
        foreach (TimeSpan ago in lastLogins)
        {
            long accountId = TestIds.Next();
            PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"audience{accountId}", 1500, 0, "elo");
            account.AdminComponent.LastLogin = _time.GetUtcNow().UtcDateTime - ago;
            accounts.CreateAccount(account);
        }

        await new ServerStatisticsService(accounts, _time).RunOnceAsync();

        Assert.Equal(4, ServerStatisticsService.Audience.WithLabels("allTime").Value);
        Assert.Equal(3, ServerStatisticsService.Audience.WithLabels("month").Value);
        Assert.Equal(2, ServerStatisticsService.Audience.WithLabels("week").Value);
        Assert.Equal(1, ServerStatisticsService.Audience.WithLabels("day").Value);
    }
}
