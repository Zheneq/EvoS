using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using CentralServer.Utils;
using EvoS.Framework.Constants.Enums;
using log4net;
using Prometheus;

namespace CentralServer.BridgeServer;

public class GameManager : IGameRegistry
{
    private static readonly ILog log = LogManager.GetLogger(typeof(GameManager));

    public static GameManager Instance { get; internal set; } =
        new GameManager(ServerManager.Instance);

    private readonly IServerPool _serverPool;
    private readonly ConcurrentDictionary<string, Game> _games = new ConcurrentDictionary<string, Game>();

    internal static readonly Gauge GameNum = Metrics
        .CreateGauge(
            "evos_lobby_games",
            "Number of ongoing games.",
            "gameType",
            "subType");

    private static readonly GameType[] GameTypesForStats = { GameType.PvP, GameType.Custom, GameType.Coop };

    public event Action OnGameUnregistered;

    public GameManager(IServerPool serverPool)
    {
        _serverPool = serverPool;
        _serverPool.OnServerReconnected += ReconnectServer;
    }

    // Called before each scrape, see LobbyMetrics
    internal void CollectMetrics()
    {
        GameNum.Zero();
        foreach (GameType gameType in GameTypesForStats)
        {
            foreach (var (subType, runningGamesNum) in GetRunningGamesNum(gameType))
            {
                GameNum.WithLabels(gameType.ToString(), subType).Set(runningGamesNum);
            }
        }
        GameNum.WithLabels("Total", "").Set(GetRunningGamesNum());
    }

    public bool RegisterGame(string processCode, Game game)
    {
        if (processCode is null)
        {
            log.Error("Attempting to register game with no process code");
            return false;
        }
        return _games.TryAdd(processCode, game);
    }

    public bool UnregisterGame(string processCode)
    {
        bool success = false;
        if (processCode is null)
        {
            log.Error("Attempting to unregister game with no process code");
        }
        else
        {
            success = _games.TryRemove(processCode, out var game);
        }

        if (success)
        {
            OnGameUnregistered?.Invoke();
        }

        return success;
    }

    public Game GetGameWithPlayer(long accountId)
    {
        foreach (Game game in _games.Values)
        {
            if (game.GameStatus is >= GameStatus.Launched and < GameStatus.Stopped
                && game.Server is { IsConnected: true })
            {
                foreach (long player in game.GetPlayers())
                {
                    if (player.Equals(accountId))
                    {
                        return game;
                    }
                }
            }
        }

        return null;
    }

    private void ReconnectServer(BridgeServerProtocol server)
    {
        if (_games.TryGetValue(server.ProcessCode, out Game game))
        {
            game.AssignServer(server);
        }
        else if (server.IsPrivate)
        {
            log.Warn($"Server {server.ProcessCode} reconnected, but we can't find its game");
        }
    }

    public List<Game> GetGames()
    {
        return _games.Values.ToList();
    }

    public Dictionary<string, int> GetRunningGamesNum(GameType gameType)
    {
        return _games.Values
            .Where(g => g.GameInfo?.GameConfig?.GameType == gameType && g.GameStatus == GameStatus.Started)
            .GroupBy(g => g.GameInfo.GameConfig.SelectedSubType?.LocalizedName)
            .ToDictionary(g => g.Key, g => g.Count());
    }

    public int GetRunningGamesNum()
    {
        return _games.Values.Count(g => g.GameStatus == GameStatus.Started);
    }

    public void StopAllGames()
    {
        foreach (Game game in _games.Values)
        {
            game.StopForShutdown();
        }
    }
}
