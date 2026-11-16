using System;
using System.Threading.Tasks;
using CentralServer.Utils;

namespace CentralServer.LobbyServer.Matchmaking;

/// <summary>Every 20 seconds, updates the matchmaking queues: the matchmaking tick.</summary>
public class MatchmakingService(IMatchmakingManager matchmaking, TimeProvider time)
    : PeriodicService(TimeSpan.FromSeconds(20), time)
{
    internal override Task RunOnceAsync()
    {
        matchmaking.Update();
        return Task.CompletedTask;
    }
}
