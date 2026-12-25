using System;
using System.Collections.Generic;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Network.Static;

namespace CentralServer.BridgeServer;

// What the end of a game (MatchFinalizer) needs from the game. Game implements the members it does not already have
// explicitly.
public interface IFinalizationHost : IMatchFacts
{
    // The result changes nobody's Elo, and the game is saved to the match history as unrated
    bool SkipEloUpdate { get; }
    // The players the match was made with; none for a custom or solo game
    IEnumerable<MatchPlayerData> Players { get; }

    // The game server, for the logs and the reports; null if the game has none
    string ServerName { get; }
    string ServerAddress { get; }
    string ServerBuildVersion { get; }

    // What the game server reported at the end; null if it was lost
    LobbyGameSummary GameSummary { get; set; }
    new DateTime StopTime { get; set; }

    // The connections of the game's humans who have not left it
    List<IClientConnection> GetClients();

    // Raises Game.OnGameFinished: once, and not for a game that has not begun
    void RaiseGameFinished();
    // Sends each player the game info; once the game is Stopped, the client leaves the game on it
    void SendGameInfoNotifications();
    // Shuts the game server down and unregisters the game
    void Terminate();
}
