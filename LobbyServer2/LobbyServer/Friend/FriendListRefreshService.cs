using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CentralServer.LobbyServer.Session;
using CentralServer.Utils;
using log4net;

namespace CentralServer.LobbyServer.Friend;

/// <summary>
/// Every 5 seconds, sends the friend list to the online friends of the players whose status or look has changed
/// (<see cref="FriendManager.MarkForUpdate"/>).
/// </summary>
public class FriendListRefreshService(
    FriendManager friends,
    ISessionRegistry sessions,
    IClientNotifier notifier,
    TimeProvider time)
    : PeriodicService(TimeSpan.FromSeconds(5), time)
{
    private static readonly ILog log = LogManager.GetLogger(typeof(FriendListRefreshService));

    internal override Task RunOnceAsync()
    {
        HashSet<long> pendingUpdate = friends.GetAndResetPendingUpdate();
        HashSet<long> onlinePlayers = sessions.GetOnlinePlayers().ToHashSet();
        HashSet<long> receivers = pendingUpdate
            .SelectMany(friends.GetFriends)
            .Where(onlinePlayers.Contains)
            .ToHashSet();
        log.Debug($"Got {pendingUpdate.Count} updates total for {receivers.Count} players");
        foreach (long accId in receivers)
        {
            notifier.RefreshFriendList(accId);
        }

        return Task.CompletedTask;
    }
}
