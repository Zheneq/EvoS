using System;
using System.Threading.Tasks;
using CentralServer.LobbyServer.Session;
using CentralServer.Utils;

namespace CentralServer.LobbyServer.Admin;

/// <summary>Every 5 minutes, lifts the mutes of online players that have run out.</summary>
public class MuteExpiryService(ISessionRegistry sessions, AccountPenaltyExpiry penaltyExpiry, TimeProvider time)
    : PeriodicService(TimeSpan.FromMinutes(5), time)
{
    internal override Task RunOnceAsync()
    {
        foreach (long accountId in sessions.GetOnlinePlayers())
        {
            penaltyExpiry.RefreshMute(accountId);
        }
        return Task.CompletedTask;
    }
}
