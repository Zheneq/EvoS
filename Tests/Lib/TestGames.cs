using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.Static;

namespace Tests.Lib;

/// <summary>
/// State the <c>PvpGame</c> test subclasses set up by hand. The subclasses stay (they reach protected
/// setters; doc 12, Stage 5) and build their games with these.
/// </summary>
public static class TestGames
{
    /// <summary>A PvP game's info with a process code of its own; the status stays the default unless given.</summary>
    public static LobbyGameInfo PvpGameInfo(GameStatus? status = null)
    {
        var gameInfo = new LobbyGameInfo
        {
            GameConfig = new LobbyGameConfig { GameType = GameType.PvP },
            GameServerProcessCode = $"test-{Guid.NewGuid()}",
        };
        if (status is not null)
        {
            gameInfo.GameStatus = status.Value;
        }
        return gameInfo;
    }

    /// <summary>
    /// Mirrors <c>PvpRosterBuilder</c>: characters a player controls besides their own (<c>ControlAllBots</c>, asymmetric
    /// games), on the player's team.
    /// </summary>
    public static void AddProxies(LobbyServerTeamInfo teamInfo, LobbyServerPlayerInfo controllingPlayer, int count)
    {
        for (int i = 0; i < count; i++)
        {
            teamInfo.TeamPlayerInfo.Add(new LobbyServerPlayerInfo
            {
                AccountId = controllingPlayer.AccountId,
                TeamId = controllingPlayer.TeamId,
                ControllingPlayerInfo = controllingPlayer,
            });
        }
    }

    public static void AddNpcBot(LobbyServerTeamInfo teamInfo, Team team = Team.TeamA)
    {
        teamInfo.TeamPlayerInfo.Add(new LobbyServerPlayerInfo { IsNPCBot = true, TeamId = team });
    }
}
