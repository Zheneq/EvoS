using System;
using System.Threading.Tasks;
using CentralServer.Utils;
using EvoS.Framework.DataAccess.Daos;
using Prometheus;

namespace CentralServer;

/// <summary>Every 30 minutes, publishes how many players have logged in within a day, a week, a month and ever.</summary>
public class ServerStatisticsService(AccountDao accounts, TimeProvider time)
    : PeriodicService(TimeSpan.FromMinutes(30), time)
{
    internal static readonly Gauge Audience = Metrics
        .CreateGauge(
            "evos_lobby_audience",
            "Number of people logged in within a specified window.",
            "window");

    internal override Task RunOnceAsync()
    {
        DateTime now = time.GetUtcNow().UtcDateTime;
        long total = accounts.GetUserCount();
        long mau = accounts.GetUserCountWithLoginsSince(now - TimeSpan.FromDays(30));
        long wau = accounts.GetUserCountWithLoginsSince(now - TimeSpan.FromDays(7));
        long dau = accounts.GetUserCountWithLoginsSince(now - TimeSpan.FromDays(1));

        Audience.WithLabels("allTime").Set(total);
        Audience.WithLabels("month").Set(mau);
        Audience.WithLabels("week").Set(wau);
        Audience.WithLabels("day").Set(dau);

        return Task.CompletedTask;
    }
}
