using System;
using System.Collections.Generic;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.BridgeServer;

public class GameFactory(
    IServerPool servers,
    ISessionRegistry sessions,
    IClientNotifier notifier,
    IGameRegistry games,
    IQueuePenaltyManager penalties,
    IQueuePriorityManager priority,
    AccountDao accounts,
    MatchHistoryDao history,
    IGameReports reports,
    TimeProvider time) : IGameFactory
{
    private static readonly ILog log = LogManager.GetLogger(typeof(GameFactory));

    public PvpGame CreatePvpGame()
    {
        BridgeServerProtocol server = servers.GetServer();
        if (server == null)
        {
            log.Info($"No available server for pvp game");
            return null;
        }

        PvpGame game = new PvpGame(
            server, sessions, notifier, games, penalties, priority, accounts, history, reports, time);
        if (!games.RegisterGame(server.ProcessCode, game))
        {
            log.Info($"Failed to register game {server.ProcessCode}");
            server.Shutdown();
            return null;
        }
        return game;
    }

    public CustomGame CreateCustomGame(
        ICustomGameHost host,
        long owner,
        IReadOnlyList<long> teamA,
        LobbyGameConfig gameConfig,
        SubTypeSnapshot subTypes)
    {
        return new CustomGame(
            host, owner, teamA, gameConfig, subTypes,
            servers, sessions, notifier, games, penalties, priority, accounts, history, reports, time);
    }

    public SoloGame CreateSoloGame(
        long owner,
        BridgeServerProtocol server,
        GameType gameType,
        string map,
        List<GameSubType> subTypes,
        LobbyServerPlayerInfo player)
    {
        return new SoloGame(
            owner, server, gameType, map, subTypes, [player],
            sessions, notifier, games, penalties, priority, accounts, history, reports, time);
    }
}
