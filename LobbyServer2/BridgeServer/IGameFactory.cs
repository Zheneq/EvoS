using System.Collections.Generic;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.Gamemode;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Network.Static;

namespace CentralServer.BridgeServer;

/// <summary>Creates the games, with the services each of them uses.</summary>
public interface IGameFactory
{
    /// <summary>Reserves a server for a PvP game and registers it. Null if no server is free.</summary>
    PvpGame CreatePvpGame();

    /// <summary>
    /// A custom game in its lobby, not registered; it has no server until it starts. <paramref name="teamA"/> is the
    /// owner's group, whose online members are assigned to the game.
    /// </summary>
    CustomGame CreateCustomGame(
        ICustomGameHost host,
        long owner,
        IReadOnlyList<long> teamA,
        LobbyGameConfig gameConfig,
        SubTypeSnapshot subTypes);

    /// <summary>A solo game on a server reserved for it, neither registered nor started.</summary>
    SoloGame CreateSoloGame(
        long owner,
        BridgeServerProtocol server,
        GameType gameType,
        string map,
        List<GameSubType> subTypes,
        LobbyServerPlayerInfo player);
}
