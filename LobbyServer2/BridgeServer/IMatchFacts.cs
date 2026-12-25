using System;
using System.Collections.Generic;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.Static;

namespace CentralServer.BridgeServer;

// What the rules about leavers (QueuePenaltyManager, QueuePriorityCompensation) need to know about a match. They change
// none of it but LeaverPenalties.
public interface IMatchFacts
{
    // Null before the game started assembling
    LobbyGameInfo GameInfo { get; }
    string ProcessCode { get; }
    GameStatus GameStatus { get; }
    bool IsDraft { get; }
    // The game server has reported Started
    bool MatchStarted { get; }
    // The match has ended with a win or a tie
    bool HasResult { get; }
    // A team has won the match by itself
    bool EndedNaturally { get; }
    // Leaving the match is not held against anyone
    bool SkipQueuePenalties { get; }
    // Until when a player who leaves after the end is still blocked for leaving
    DateTime StopTime { get; }

    LobbyServerTeamInfo TeamInfo { get; }
    // The slot of the account itself, not one of the slots it controls
    LobbyServerPlayerInfo GetPlayerInfo(long accountId);
    // No bots, no characters controlled by another player, no spectators
    IEnumerable<LobbyServerPlayerInfo> GetHumanPlayerInfos();

    // When the players matched from the queue had joined it
    IReadOnlyDictionary<long, DateTime> QueueEntryTimes { get; }

    // The penalties given for leaving the match
    LeaverPenalties LeaverPenalties { get; }
}
