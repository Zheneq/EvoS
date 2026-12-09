using System;
using System.Threading.Tasks;
using CentralServer.Utils;

namespace CentralServer.LobbyServer.Chat;

/// <summary>
/// Every 5 seconds, makes the map bans and picks whose time is up at random
/// (<see cref="MapPickBanManager.ProcessDue"/>).
/// </summary>
public class MapPickBanService(MapPickBanManager pickBans, TimeProvider time)
    : PeriodicService(TimeSpan.FromSeconds(5), time, logRuns: false)
{
    internal override Task RunOnceAsync()
    {
        pickBans.ProcessDue();
        return Task.CompletedTask;
    }
}
