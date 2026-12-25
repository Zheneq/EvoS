using System.Threading;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.Static;

namespace CentralServer.BridgeServer;

// What choosing characters outside the draft (CharacterSelection, CustomGameSelection) needs from the game. Game
// implements the members it does not already have explicitly.
public interface ICharacterSelectionHost
{
    // Guards the slots: which there are, and their characters and ready states. One per game. Not held while sending or
    // reading the database, nor taken again while held. The slots are read without it: a change swaps in a new object.
    Lock SlotLock { get; }

    LobbyGameInfo GameInfo { get; }
    LobbyServerTeamInfo TeamInfo { get; }
    // The slot of the account itself, not one of the slots it controls
    LobbyServerPlayerInfo GetPlayerInfo(long accountId);
    LobbyServerPlayerInfo GetPlayerById(int playerId);

    void SendGameInfoNotifications();
    void SendGameInfo(IClientConnection client);
}
