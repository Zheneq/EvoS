using CentralServer.BridgeServer;
using CentralServer.LobbyServer.TrustWar;
using EvoS.Framework;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="TrustWarManager.CalculateTrustWar"/>.
/// </summary>
public class TrustWarManagerTest(ITestOutputHelper output) : EvosTest(output)
{
    private const int RibbonId = 1;
    private const int FactionId = 1;

    private readonly DB _db = DB.CreateInMemory();
    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingClientNotifier _notifier = new();

    private sealed class TestGame : PvpGame
    {
        public TestGame() : base(null)
        {
            GameInfo = TestGames.PvpGameInfo();
            TeamInfo = new LobbyServerTeamInfo { TeamPlayerInfo = [] };
        }

        public LobbyServerPlayerInfo AddPlayer(long accountId, Team team)
        {
            LobbyServerPlayerInfo player = new() { AccountId = accountId, TeamId = team };
            TeamInfo.TeamPlayerInfo.Add(player);
            return player;
        }

        public void AddProxies(LobbyServerPlayerInfo controllingPlayer, int count) =>
            TestGames.AddProxies(TeamInfo, controllingPlayer, count);

        public void AddNpcBot(Team team) => TestGames.AddNpcBot(TeamInfo, team);
    }

    private long MakeAccount()
    {
        long accountId = TestIds.Next();
        PersistedAccountData account = new()
        {
            AccountId = accountId,
            Handle = $"TestTrustWar#{accountId}",
            UserName = $"TestTrustWar{accountId}",
            AccountComponent = new AccountComponent
            {
                SelectedRibbonID = RibbonId,
                FactionCompetitionData =
                {
                    [0] = new PlayerFactionCompetitionData
                    {
                        CompetitionID = 1,
                        Factions = new Dictionary<int, FactionPlayerData>
                        {
                            { 0, new FactionPlayerData { FactionID = 1 } },
                            { 1, new FactionPlayerData { FactionID = 2 } },
                            { 2, new FactionPlayerData { FactionID = 3 } },
                        }
                    }
                }
            },
        };
        _db.AccountDao.CreateAccount(account);
        return accountId;
    }

    private int FactionXp(long accountId)
    {
        return TrustWarManager.GetTotalXPByFactionID(_db.AccountDao.GetAccount(accountId), FactionId);
    }

    [Fact]
    public void OnlyHumanPlayersEarnPoints_OncePerPlayer()
    {
        long winner = MakeAccount();
        long loser = MakeAccount();
        long spectator = MakeAccount();
        TestGame game = new();
        game.AddProxies(game.AddPlayer(winner, Team.TeamA), 2);
        game.AddPlayer(loser, Team.TeamB);
        game.AddNpcBot(Team.TeamB);
        game.AddPlayer(spectator, Team.Spectator);

        TrustWarManager trustWar = new(_db.AccountDao, _db.MiscDao, _sessions, _notifier);
        _sessions.StartSession(spectator);

        trustWar.CalculateTrustWar(
            game.GameInfo, game.GetHumanPlayerInfos(), new LobbyGameSummary { GameResult = GameResult.TeamAWon });

        Assert.Equal(LobbyConfiguration.GetTrustWarGameWonPoints(), FactionXp(winner));
        Assert.Equal(LobbyConfiguration.GetTrustWarGamePlayedPoints(), FactionXp(loser));
        Assert.Equal(0, FactionXp(spectator));
        Assert.Equal(
            [winner, loser],
            _notifier.Sent
                .Where(s => s.Message is PlayerFactionContributionChangeNotification)
                .Select(s => s.AccountId));

        // Every online player is told the new score
        int points = LobbyConfiguration.GetTrustWarGameWonPoints() + LobbyConfiguration.GetTrustWarGamePlayedPoints();
        Assert.Equal(points, trustWar.GetTrustWarEntry().Points[FactionId]);
        (long to, FactionCompetitionNotification score) = Assert.Single(
            _notifier.Sent
                .Where(s => s.Message is FactionCompetitionNotification)
                .Select(s => (s.AccountId, (FactionCompetitionNotification)s.Message)));
        Assert.Equal(spectator, to);
        Assert.Equal(points, score.Scores[FactionId]);
    }
}
