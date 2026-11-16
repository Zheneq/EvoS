using System.Collections.Generic;

namespace CentralServer.BridgeServer;

public interface IGameRegistry
{
    /// <summary>Raised after a game was removed from the registry (not for a process code it did not have).</summary>
    event System.Action OnGameUnregistered;

    PvpGame CreatePvpGame();
    bool RegisterGame(string processCode, Game game);
    bool UnregisterGame(string processCode);
    Game GetGameWithPlayer(long accountId);
    List<Game> GetGames();
    Dictionary<string, int> GetRunningGamesNum(GameType gameType);
    int GetRunningGamesNum();
    void StopAllGames();
}
