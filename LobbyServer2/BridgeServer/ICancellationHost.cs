using System.Collections.Generic;
using CentralServer.LobbyServer.Session;

namespace CentralServer.BridgeServer;

// What the cancellation of a match (MatchCancellation) needs from the game. Game implements the members it does not
// already have explicitly.
public interface ICancellationHost : IMatchFacts
{
    // Logs why not
    bool IsServerConnected();

    // The connections of the game's humans who have not left it
    List<IClientConnection> GetClients();
    bool IsPlaying(IClientConnection client);
    // False if the player is not in the game any more, and maybe in another
    bool TakeOut(IClientConnection client);
    void UpdateFriendStatuses();

    // The end of the cancelled match: MatchFinalizer.EndCancelled
    void EndCancelled();
}
