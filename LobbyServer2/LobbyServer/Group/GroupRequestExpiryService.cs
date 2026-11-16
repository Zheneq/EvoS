using System;
using System.Threading.Tasks;
using CentralServer.Utils;

namespace CentralServer.LobbyServer.Group;

/// <summary>Every 5 seconds, expires the group invitations and join requests nobody answered in time.</summary>
public class GroupRequestExpiryService(IGroupRegistry groups, TimeProvider time)
    : PeriodicService(TimeSpan.FromSeconds(5), time)
{
    internal override Task RunOnceAsync()
    {
        groups.PingGroupRequests();
        return Task.CompletedTask;
    }
}
