using System;
using System.Collections.Generic;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Network.Static;

namespace CentralServer.BridgeServer;

// What the end of a game (MatchFinalizer) needs from the game. Game implements the members it does not already have
// explicitly.
//
// Future (doc 12, 4c and 3d):
// - PardonQueuePenalties and GrantQueuePriorityToInnocents are transitional and go in 4c.
//   - The pardon pass is a callback because IQueuePenaltyManager.OnGameEnded takes the Game. 4c makes the penalty
//     state (today Game.PenalizedPlayers, guarded by the game object) an object of its own, held by the game; the
//     finalizer then takes the penalty manager and hands it that state and the match facts (MatchStarted, HasResult,
//     EndedNaturally).
//   - Queue priority compensation also runs when a match is cancelled, so 4c makes it a small component that both
//     MatchCancellation and the finalizer call.
// - RaiseGameFinished stays. In 3d the Elo update subscribes to OnGameFinished instead of being called by the
//   finalizer; check then that no handler needs Elo updated first. SubTypeSnapshot stays: the Elo update reads its
//   config from it, wherever the update is.
// - The finalizer's services (MatchFinalizer's other parameters) come from the game factory in 3d, not from statics.
// - The rest stays: what the game is, the summary and stop time it ends with, its own notifications and termination.
//   GetClients narrows when the connection gets role interfaces (doc 12, B4).
public interface IFinalizationHost
{
    // Null before the game started assembling
    LobbyGameInfo GameInfo { get; }
    GameSubType GameSubType { get; }
    string ProcessCode { get; }
    // The result changes nobody's Elo, and the game is saved to the match history as unrated
    bool SkipEloUpdate { get; }
    // The players the match was made with; none for a custom or solo game
    IEnumerable<MatchPlayerData> Players { get; }
    // The sub types the match was made with, whose matchmaking config the Elo update takes; null for a game of sub types
    // that are not the catalog's
    SubTypeSnapshot SubTypeSnapshot { get; }

    // The game server, for the logs and the reports; null if the game has none
    string ServerName { get; }
    string ServerAddress { get; }
    string ServerBuildVersion { get; }

    // What the game server reported at the end; null if it was lost
    LobbyGameSummary GameSummary { get; set; }
    // Until when a player who leaves after the end is still blocked for leaving (QueuePenaltyManager)
    DateTime StopTime { get; set; }

    // The connections of the game's humans who have not left it
    List<IClientConnection> GetClients();
    // No bots, no characters controlled by another player, no spectators
    IEnumerable<LobbyServerPlayerInfo> GetHumanPlayerInfos();

    // Raises Game.OnGameFinished: once, and not for a game that has not begun
    void RaiseGameFinished();
    // Sends each player the game info; once the game is Stopped, the client leaves the game on it
    void SendGameInfoNotifications();
    // Shuts the game server down and unregisters the game
    void Terminate();

    // Transitional, until 4c (see above)
    void GrantQueuePriorityToInnocents();
    void PardonQueuePenalties();
}
