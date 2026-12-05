using CentralServer.BridgeServer;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Network.Static;

namespace Tests.Lib;

/// <summary>
/// A PvP game with no server that runs nothing, as a fake <c>IMatchmakingManager.StartGame</c> returns it to a match
/// event. A test plays its part: what its start does, what its server reports.
/// </summary>
public sealed class EventGame : PvpGame
{
    public const string TestMap = "TestMap";

    public EventGame() : base(null)
    {
        // As the start leaves it: it waits for the players to pick
        GameInfo = TestGames.PvpGameInfo(GameStatus.FreelancerSelecting);
        Map = TestMap;
    }

    public void SetStatus(GameStatus status) => GameInfo.GameStatus = status;

    // As the game server reports the end, with a summary, or with none (abruptly)
    public void End(GameResult? result, int teamAPoints = 0, int teamBPoints = 0, int turns = 0)
    {
        if (result is not null)
        {
            GameSummary = new LobbyGameSummary
            {
                GameResult = result.Value,
                TeamAPoints = teamAPoints,
                TeamBPoints = teamBPoints,
                NumOfTurns = turns,
            };
        }
        RaiseGameFinished();
    }

    // As a dodge, or a player or the server lost before launch
    public void Cancel() => CancelMatch();
}
