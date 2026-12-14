namespace CentralServer.LobbyServer.CustomGames;

// What a custom game needs from the manager that lists it. CustomGameManager passes itself.
public interface ICustomGameHost
{
    // Whether custom games can be created and started: an admin's pause and a pending shutdown turn it off
    bool Enabled { get; }
    // Sends the list of custom games to the players browsing it
    void NotifyUpdate();
    // Takes the owner's game off the list, if it is there, and terminates it
    void DeleteGame(long owner);
}
