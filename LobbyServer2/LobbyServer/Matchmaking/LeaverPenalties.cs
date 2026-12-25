using System.Collections.Generic;
using System.Threading;

namespace CentralServer.LobbyServer.Matchmaking;

/// <summary>
/// The penalties players got for leaving one match, which holds them: so that a block can be re-applied if the player
/// leaves again, or pardoned later. Only <see cref="QueuePenaltyManager"/> reads and changes them.
/// </summary>
public class LeaverPenalties
{
    // Guards Entries, and is held while the accounts' blocks change with them. Not while notifying anyone.
    internal Lock Lock { get; } = new();

    // By account id
    internal Dictionary<long, QueuePenaltyManager.GamePenalty> Entries { get; } = new();
}
