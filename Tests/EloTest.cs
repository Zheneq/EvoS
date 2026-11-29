using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

public class EloTest(ITestOutputHelper output) : EvosTest(output)
{
    private const string EloKey = "pvp";
    private const string OtherKey = "other";
    private const string SubType = "testSubType";
    private const string ProcessCode = "test"; // of the game being rated

    // --- GetPrediction (public, testable directly) ---

    [Fact]
    public void GetPrediction_EqualElo_IsHalf()
    {
        Assert.Equal(0.5f, Elo.GetPrediction(1500f, 1500f), precision: 4);
    }

    [Fact]
    public void GetPrediction_HigherEloTeam_IsAboveHalf()
    {
        Assert.True(Elo.GetPrediction(2000f, 1500f) > 0.5f);
    }

    [Fact]
    public void GetPrediction_Symmetry()
    {
        float a = 1800f, b = 1400f;
        Assert.Equal(1.0f, Elo.GetPrediction(a, b) + Elo.GetPrediction(b, a), precision: 4);
    }

    // --- ELO change math ---

    [Fact]
    public void EloChange_EqualTeams_HighConfidence()
    {
        // confidence=2 → factor=0.5; k = 64*(0.5/2 + 0.5/2) = 32; change = 32*(1-0.5) = 16
        const float expectedChange = 16f;

        var (teamA, teamB) = MakeSymmetricTeams(1500f, 1500f, 2, 2);
        RunGame(teamA, teamB, GameResult.TeamAWon, out float[] gainA, out float[] lossB);

        Assert.Equal(expectedChange, gainA[0], precision: 3);
        Assert.Equal(-expectedChange, lossB[0], precision: 3);
    }

    [Fact]
    public void EloChange_EqualTeams_LowConfidence()
    {
        // confidence=0 → factor=1.0; k = 64*(1.0/2 + 1.0/2) = 64; change = 64*(1-0.5) = 32
        const float expectedChange = 32f;

        var (teamA, teamB) = MakeSymmetricTeams(1500f, 1500f, 0, 0);
        RunGame(teamA, teamB, GameResult.TeamAWon, out float[] gainA, out float[] lossB);

        Assert.Equal(expectedChange, gainA[0], precision: 3);
        Assert.Equal(-expectedChange, lossB[0], precision: 3);
    }

    [Fact]
    public void EloChange_HighConfidence_SmallerThanLowConfidence()
    {
        var (teamAHigh, teamBHigh) = MakeSymmetricTeams(1500f, 1500f, 2, 2);
        var (teamALow, teamBLow) = MakeSymmetricTeams(1500f, 1500f, 0, 0);

        RunGame(teamAHigh, teamBHigh, GameResult.TeamAWon, out float[] highGain, out _);
        RunGame(teamALow, teamBLow, GameResult.TeamAWon, out float[] lowGain, out _);

        Assert.True(Math.Abs(highGain[0]) < Math.Abs(lowGain[0]));
    }

    [Fact]
    public void EloChange_FavoriteWins_SmallerGainThanEqualTeams()
    {
        // High ELO team wins: prediction > 0.5, so gain = k*(1-prediction) < k*0.5
        var (equalA, equalB) = MakeSymmetricTeams(1500f, 1500f, 2, 2);
        var teamFav = new[] { MakePlayer(1, "Fav", 2000f, 2) };
        var teamUnder = new[] { MakePlayer(2, "Under", 1500f, 2) };

        RunGame(equalA, equalB, GameResult.TeamAWon, out float[] equalGain, out _);
        RunGame(teamFav, teamUnder, GameResult.TeamAWon, out float[] favGain, out _);

        Assert.True(favGain[0] < equalGain[0]);
    }

    [Fact]
    public void EloChange_UnderdogWins_LargerGainThanEqualTeams()
    {
        // Low ELO team wins: prediction < 0.5, so gain = k*(1-prediction) > k*0.5
        var (equalA, equalB) = MakeSymmetricTeams(1500f, 1500f, 2, 2);
        var teamUnder = new[] { MakePlayer(1, "Under", 1000f, 2) };
        var teamFav = new[] { MakePlayer(2, "Fav", 2000f, 2) };

        RunGame(equalA, equalB, GameResult.TeamAWon, out float[] equalGain, out _);
        RunGame(teamUnder, teamFav, GameResult.TeamAWon, out float[] underdogGain, out _);

        Assert.True(underdogGain[0] > equalGain[0]);
    }

    [Fact]
    public void EloChange_MixedConfidenceTeam_ProportionalDistribution()
    {
        // Team of 2: player1 confidence=0 (factor=1.0), player2 confidence=2 (factor=0.5)
        // avgConf = (1.0+0.5)/2 = 0.75
        // player1 share = 1.0/0.75 ≈ 1.333, player2 share = 0.5/0.75 ≈ 0.667
        // player1 gets ~2x what player2 gets
        var player1 = MakePlayer(1, "Low", 1500f, 0);
        var player2 = MakePlayer(2, "High", 1500f, 2);
        var teamA = new[] { player1, player2 };
        var teamB = new[] { MakePlayer(3, "Opp", 1500f, 2) };

        RunGame(teamA, teamB, GameResult.TeamAWon, out float[] gainA, out _);

        // player1 gain should be ~2x player2 gain (factor ratio 1.0/0.5 = 2)
        Assert.True(gainA[0] > gainA[1]);
        Assert.Equal(1.0f / 0.5f, gainA[0] / gainA[1], precision: 3);
    }

    // --- eloKey correctness ---

    [Fact]
    public void EloKey_OnlyCorrectKeyUpdated()
    {
        var player = MakePlayer(1, "P1", 1500f, 2);
        player.ExperienceComponent.EloValues.UpdateElo(OtherKey, 1800f, 2);
        var opponent = MakePlayer(2, "P2", 1500f, 2);
        opponent.ExperienceComponent.EloValues.UpdateElo(OtherKey, 1800f, 2);

        RunGame([player], [opponent], GameResult.TeamAWon, out _, out _);

        // eloKey value changed
        player.ExperienceComponent.EloValues.GetElo(EloKey, out float newElo, out _);
        Assert.NotEqual(1500f, newElo);

        // the other key unchanged
        player.ExperienceComponent.EloValues.GetElo(OtherKey, out float otherElo, out _);
        Assert.Equal(1800f, otherElo);
    }

    [Fact]
    public void EloKey_CalculationUsesCorrectKey()
    {
        // If we set up eloKey values as equal (1500 vs. 1500) but otherKey as very unequal (2000 vs. 1000),
        // the ELO change should match the equal-ELO prediction (≈32 for confidence=0), not the unequal one.
        var p1 = MakePlayer(1, "P1", 1500f, 0);
        p1.ExperienceComponent.EloValues.UpdateElo(OtherKey, 2000f, 0);
        var p2 = MakePlayer(2, "P2", 1500f, 0);
        p2.ExperienceComponent.EloValues.UpdateElo(OtherKey, 1000f, 0);

        RunGame([p1], [p2], GameResult.TeamAWon, out float[] gain, out _);

        // With equal eloKey ELOs, expected change = 64 * 1.0 * (1 - 0.5) = 32
        Assert.Equal(32f, gain[0], precision: 3);
    }

    // --- skip conditions ---

    [Fact]
    public void SkipNonPvP_NoEloChange()
    {
        var p1 = MakePlayer(1, "P1", 1500f, 2);
        var p2 = MakePlayer(2, "P2", 1500f, 2);

        int updaterCallCount = 0;
        RunGameCustom(
            [p1],
            [p2],
            GameResult.TeamAWon,
            gameType: GameType.Ranked,
            updaterCallCount: ref updaterCallCount);

        Assert.Equal(0, updaterCallCount);
        p1.ExperienceComponent.EloValues.GetElo(EloKey, out float elo, out _);
        Assert.Equal(1500f, elo);
    }

    [Fact]
    public void SkipNonDecisiveResult_NoEloChange()
    {
        var p1 = MakePlayer(1, "P1", 1500f, 2);
        var p2 = MakePlayer(2, "P2", 1500f, 2);

        int updaterCallCount = 0;
        RunGameCustom(
            [p1],
            [p2],
            GameResult.TieGame,
            gameType: GameType.PvP,
            updaterCallCount: ref updaterCallCount);

        Assert.Equal(0, updaterCallCount);
        p1.ExperienceComponent.EloValues.GetElo(EloKey, out float elo, out _);
        Assert.Equal(1500f, elo);
    }

    [Fact]
    public void SkipNullSummary_NoException()
    {
        int updaterCallCount = 0;
        var p1 = MakePlayer(1, "P1", 1500f, 2);
        var p2 = MakePlayer(2, "P2", 1500f, 2);
        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            null,
            [MakeMatchPlayerData(p1), MakeMatchPlayerData(p2)],
            DefaultConf(),
            DateTime.UtcNow,
            _ => null,
            _ => [],
            Updater);

        Assert.Equal(0, updaterCallCount);
        return;
        void Updater(PersistedAccountData _) => updaterCallCount++;
    }

    // --- confidence update logic ---

    [Fact]
    public void Confidence_SavedThroughUpdater()
    {
        // Both players drop from confidence=2 to 0 (no match history), then their elo changes
        var p1 = MakePlayer(1, "P1", 1500f, 2);
        var p2 = MakePlayer(2, "P2", 1500f, 2);
        List<(long AccountId, float Elo, int Confidence)> saved = [];

        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, [p1.AccountId], [p2.AccountId]),
            [MakeMatchPlayerData(p1), MakeMatchPlayerData(p2)],
            DefaultConf(),
            DateTime.UtcNow,
            id => id == p1.AccountId ? p1 : p2,
            _ => [],
            account =>
            {
                account.ExperienceComponent.EloValues.GetElo(EloKey, out float elo, out int confidence);
                saved.Add((account.AccountId, elo, confidence));
            });

        // The new confidence, saved before the elo changes
        Assert.Equal(new[] { (p1.AccountId, 1500f, 0), (p2.AccountId, 1500f, 0) }, saved.Take(2));
        // Then the elo change
        Assert.Equal(new[] { p1.AccountId, p2.AccountId }, saved.Skip(2).Select(s => s.AccountId));
    }

    [Fact]
    public void Confidence_NoHistory_DropsToZero()
    {
        // Player starts at confidence=2, no match history → delta=-100 → clamped to 0
        var p1 = MakePlayer(1, "P1", 1500f, 2);
        var p2 = MakePlayer(2, "P2", 1500f, 2);

        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, [p1.AccountId], [p2.AccountId]),
            [MakeMatchPlayerData(p1), MakeMatchPlayerData(p2)],
            DefaultConf(),
            DateTime.UtcNow,
            id => id == p1.AccountId ? p1 : p2,
            _ => [],
            _ => { });

        p1.ExperienceComponent.EloValues.GetElo(EloKey, out _, out int cf);
        Assert.Equal(0, cf);
    }

    [Fact]
    public void Confidence_RecentMatches_Upgrades()
    {
        // Player at confidence=0 with 10 recent PvP matches → upgrade threshold met → level becomes 1
        var now = DateTime.UtcNow;
        var p1 = MakePlayer(1, "P1", 1500f, 0);
        var p2 = MakePlayer(2, "P2", 1500f, 0);

        var history = Enumerable.Range(0, 10)
            .Select(_ => MakeMatch(GameType.PvP, now - TimeSpan.FromDays(1)))
            .ToList();

        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, [p1.AccountId], [p2.AccountId]),
            [MakeMatchPlayerData(p1), MakeMatchPlayerData(p2)],
            DefaultConf(),
            now,
            id => id == p1.AccountId ? p1 : p2,
            _ => history,
            _ => { });

        p1.ExperienceComponent.EloValues.GetElo(EloKey, out _, out int cf);
        Assert.Equal(1, cf);
    }

    [Fact]
    public void Confidence_OldMatch_ResetsAsNeverPlayed()
    {
        // Player at confidence=1; last match was 200 days ago, before the longest retention step (180d): the role
        // counts as never played → reset to 0 (decaying by every step, -2, would have ended at 0 too)
        var now = DateTime.UtcNow;
        var p1 = MakePlayer(1, "P1", 1500f, 1);
        var p2 = MakePlayer(2, "P2", 1500f, 1);

        // verify initial confidence
        p1.ExperienceComponent.EloValues.GetElo(EloKey, out _, out int initialCf);
        Assert.Equal(1, initialCf);

        var history = new List<PersistedCharacterMatchData>
        {
            MakeMatch(GameType.PvP, now - TimeSpan.FromDays(200))
        };

        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, [p1.AccountId], [p2.AccountId]),
            [MakeMatchPlayerData(p1), MakeMatchPlayerData(p2)],
            new MatchmakingConfiguration(),
            now,
            id => id == p1.AccountId ? p1 : p2,
            _ => history,
            _ => { });

        p1.ExperienceComponent.EloValues.GetElo(EloKey, out _, out int cf);
        Assert.Equal(0, cf);
    }

    [Fact]
    public void Confidence_RatedGameInHistory_NotThePreviousMatch()
    {
        // Game saves the match to the history before it is rated. Player at confidence=2; the match before this one
        // was 200 days ago, before the longest retention step → the role counts as never played → level becomes 0.
        // Taken as the previous match, the game being rated would have kept it at 2.
        var now = DateTime.UtcNow;
        var p1 = MakePlayer(1, "P1", 1500f, 2);
        var p2 = MakePlayer(2, "P2", 1500f, 0);
        var history = new List<PersistedCharacterMatchData>
        {
            MakeMatch(GameType.PvP, now, ProcessCode),
            MakeMatch(GameType.PvP, now - TimeSpan.FromDays(200))
        };

        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, [p1.AccountId], [p2.AccountId]),
            [MakeMatchPlayerData(p1), MakeMatchPlayerData(p2)],
            DefaultConf(),
            now,
            id => id == p1.AccountId ? p1 : p2,
            _ => history,
            _ => { });

        p1.ExperienceComponent.EloValues.GetElo(EloKey, out _, out int cf);
        Assert.Equal(0, cf);
    }

    [Fact]
    public void Confidence_OldMatches_NotCountedForUpgrade()
    {
        // Player at confidence=0: the last match was a day ago, the 10 before it 60 days ago (>EloConfidenceRetention[0]
        // =30d) → 1 recent match, under the threshold of 10 → no upgrade
        var now = DateTime.UtcNow;
        var p1 = MakePlayer(1, "P1", 1500f, 0);
        var p2 = MakePlayer(2, "P2", 1500f, 0);
        var history = Enumerable.Range(0, 10)
            .Select(_ => MakeMatch(GameType.PvP, now - TimeSpan.FromDays(60)))
            .Prepend(MakeMatch(GameType.PvP, now - TimeSpan.FromDays(1)))
            .ToList();

        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, [p1.AccountId], [p2.AccountId]),
            [MakeMatchPlayerData(p1), MakeMatchPlayerData(p2)],
            DefaultConf(),
            now,
            id => id == p1.AccountId ? p1 : p2,
            _ => history,
            _ => { });

        p1.ExperienceComponent.EloValues.GetElo(EloKey, out _, out int cf);
        Assert.Equal(0, cf);
    }

    // The reward is scaled by the confidence the game leaves, also when the match's Elo values are a snapshot of their
    // own, not the account's (the account was reloaded during the game)
    [Fact]
    public void Confidence_ChangedByTheGame_ScalesItsReward()
    {
        // 1v1 at 1500, both at confidence=2 (factor 0.5). P1's previous match was 200 days ago, before the longest
        // retention step → level 0 (factor 1.0),
        // P2's an hour ago → stays 2. k = 64 * (1.0/2 + 0.5/2) = 48 → P1 wins 48 * 0.5 = 24, not 16 at the old level
        var now = DateTime.UtcNow;
        var p1 = MakePlayer(1, "P1", 1500f, 2);
        var p2 = MakePlayer(2, "P2", 1500f, 2);

        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, [p1.AccountId], [p2.AccountId]),
            [Snapshot(p1), Snapshot(p2)],
            DefaultConf(),
            now,
            id => id == p1.AccountId ? p1 : p2,
            query => [MakeMatch(GameType.PvP, now - (query.AccountId == p1.AccountId ? TimeSpan.FromDays(200) : TimeSpan.FromHours(1)))],
            _ => { });

        p1.ExperienceComponent.EloValues.GetElo(EloKey, out float elo, out int cf);
        Assert.Equal(0, cf);
        Assert.Equal(1524f, elo, precision: 3);

        static MatchPlayerData Snapshot(PersistedAccountData player)
        {
            player.ExperienceComponent.EloValues.GetElo(EloKey, out float elo, out int confidence);
            EloValues eloValues = new();
            eloValues.UpdateElo(EloKey, elo, confidence);
            return MakeMatchPlayerData(player) with { EloValues = eloValues };
        }
    }

    // A key's confidence is judged by the player's matches in the role it rates: the subtype, controlling as many
    // characters

    [Fact]
    public void Confidence_OtherSubTypeMatches_NotCounted()
    {
        // Player at confidence=0: 1 recent match of the subtype, 10 of another → under the threshold of 10
        var now = DateTime.UtcNow;
        var p1 = MakePlayer(1, "P1", 1500f, 0);
        var p2 = MakePlayer(2, "P2", 1500f, 0);
        var history = Enumerable.Range(0, 10)
            .Select(_ => MakeMatch(GameType.PvP, now - TimeSpan.FromDays(1), subType: "otherSubType"))
            .Prepend(MakeMatch(GameType.PvP, now - TimeSpan.FromDays(1)))
            .ToList();

        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, [p1.AccountId], [p2.AccountId]),
            [MakeMatchPlayerData(p1), MakeMatchPlayerData(p2)],
            DefaultConf(),
            now,
            id => id == p1.AccountId ? p1 : p2,
            _ => history,
            _ => { });

        p1.ExperienceComponent.EloValues.GetElo(EloKey, out _, out int cf);
        Assert.Equal(0, cf);
    }

    [Fact]
    public void Confidence_MatchesControllingOtherNumberOfCharacters_NotCounted()
    {
        // Player at confidence=0 has only played asymmetric games, recorded as the same subtype, controlling 3
        // characters → no previous match controlling 1 → level stays 0
        var now = DateTime.UtcNow;
        var p1 = MakePlayer(1, "P1", 1500f, 0);
        var p2 = MakePlayer(2, "P2", 1500f, 0);
        var history = Enumerable.Range(0, 10)
            .Select(_ => MakeMatch(GameType.PvP, now - TimeSpan.FromDays(1), numControlledCharacters: 3))
            .ToList();

        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, [p1.AccountId], [p2.AccountId]),
            [MakeMatchPlayerData(p1), MakeMatchPlayerData(p2)],
            DefaultConf(),
            now,
            id => id == p1.AccountId ? p1 : p2,
            _ => history,
            _ => { });

        p1.ExperienceComponent.EloValues.GetElo(EloKey, out _, out int cf);
        Assert.Equal(0, cf);
    }

    [Fact]
    public void Confidence_MatchesControllingAsManyCharacters_Counted()
    {
        // Player at confidence=0 controlling 3 characters, with 10 recent matches controlling 3 → level becomes 1
        var now = DateTime.UtcNow;
        var p1 = MakePlayer(1, "P1", 1500f, 0);
        var p2 = MakePlayer(2, "P2", 1500f, 0);
        var history = Enumerable.Range(0, 10)
            .Select(_ => MakeMatch(GameType.PvP, now - TimeSpan.FromDays(1), numControlledCharacters: 3))
            .ToList();

        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, Actors(p1.AccountId, 3), [p2.AccountId]),
            [MakeMatchPlayerDataWithChars(p1, 3), MakeMatchPlayerData(p2)],
            DefaultConf(),
            now,
            id => id == p1.AccountId ? p1 : p2,
            _ => history,
            _ => { });

        p1.ExperienceComponent.EloValues.GetElo(EloKey, out _, out int cf);
        Assert.Equal(1, cf);
    }

    [Fact]
    public void Confidence_ControlAllBotsMatches_CountedByActors()
    {
        // A ControlAllBots sub type (AllFourCharacters): the player is matched with one character and given the bots
        // in the game, so the game summary and the history have 4 actors for them. Player at confidence=0 with 10
        // recent such matches → level becomes 1
        var now = DateTime.UtcNow;
        var p1 = MakePlayer(1, "P1", 1500f, 0);
        var p2 = MakePlayer(2, "P2", 1500f, 0);
        var history = Enumerable.Range(0, 10)
            .Select(_ => MakeMatch(GameType.PvP, now - TimeSpan.FromDays(1), numControlledCharacters: 4))
            .ToList();

        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, Actors(p1.AccountId, 4), Actors(p2.AccountId, 4)),
            [MakeMatchPlayerData(p1), MakeMatchPlayerData(p2)],
            DefaultConf(),
            now,
            id => id == p1.AccountId ? p1 : p2,
            _ => history,
            _ => { });

        p1.ExperienceComponent.EloValues.GetElo(EloKey, out _, out int cf);
        Assert.Equal(1, cf);
    }

    // --- GetTeamElo ---

    [Fact]
    public void GetTeamElo_SinglePlayer_ReturnsPlayerElo()
    {
        var p = MakeMatchPlayerDataWithChars(MakePlayer(1, "P", 1700f, 0), 1);
        Assert.Equal(1700f, Elo.GetTeamElo([p]), precision: 3);
    }

    [Fact]
    public void GetTeamElo_TwoPlayers_ReturnsArithmeticMean()
    {
        var p1 = MakeMatchPlayerDataWithChars(MakePlayer(1, "A", 1000f, 0), 1);
        var p2 = MakeMatchPlayerDataWithChars(MakePlayer(2, "B", 2000f, 0), 1);
        Assert.Equal(1500f, Elo.GetTeamElo([p1, p2]), precision: 3);
    }

    [Fact]
    public void GetTeamElo_WeightedByNumControlledCharacters()
    {
        // p1 controls 2 chars at 2000, p2 controls 1 char at 1000
        // weighted mean = (2000*2 + 1000*1) / (2+1) = 5000/3
        var p1 = MakeMatchPlayerDataWithChars(MakePlayer(1, "A", 2000f, 0), 2);
        var p2 = MakeMatchPlayerDataWithChars(MakePlayer(2, "B", 1000f, 0), 1);
        Assert.Equal(5000f / 3f, Elo.GetTeamElo([p1, p2]), precision: 3);
    }

    [Fact]
    public void EloChange_ControllerOfMultipleCharacters_GetsScaledDelta()
    {
        // 1v1, equal ELOs, cf=0: k=64, eloChange=32, AwardEloTeam gain = 32*factor*numChars/avgConf
        // numChars=2 → gain = 64, vs. numChars=1 → gain = 32
        var multiCharPlayer = MakePlayer(1, "Multi", 1500f, 0);
        var opponent = MakePlayer(2, "Opp", 1500f, 0);
        var now = DateTime.UtcNow;
        var allPlayers = new[] { multiCharPlayer, opponent }.ToDictionary(p => p.AccountId);
        var stableHistory = new List<PersistedCharacterMatchData>
        {
            MakeMatch(GameType.PvP, now - TimeSpan.FromHours(1))
        };

        multiCharPlayer.ExperienceComponent.EloValues.GetElo(EloKey, out float before, out _);
        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, [multiCharPlayer.AccountId], [opponent.AccountId]),
            [MakeMatchPlayerDataWithChars(multiCharPlayer, 2), MakeMatchPlayerData(opponent)],
            DefaultConf(),
            now,
            id => allPlayers[id],
            _ => stableHistory,
            _ => { });

        multiCharPlayer.ExperienceComponent.EloValues.GetElo(EloKey, out float after, out _);
        Assert.Equal(64f, after - before, precision: 3);
    }

    // k averages the confidence factors by character, as the team's Elo and the rewards do. Team A: a player
    // controlling 3 characters at confidence 0 (factor 1.0) and one at 2 (0.5), so (3 * 1.0 + 0.5) / 4 = 0.875; team B:
    // 4 players at 2 (0.5). k = 64 * (0.875 + 0.5) / 2 = 44, change = 44 * (1 - 0.5) = 22 for each of B's players.
    // Averaged by player, A's factor would be 0.75, k 40 and the change 20.
    [Fact]
    public void EloChange_PlayerControllingSeveral_ConfidenceWeightedByCharacters()
    {
        var now = DateTime.UtcNow;
        var multiCharPlayer = MakePlayer(1, "Multi", 1500f, 0);
        PersistedAccountData[] others = Enumerable.Range(2, 5)
            .Select(id => MakePlayer(id, $"P{id}", 1500f, 2))
            .ToArray();
        PersistedAccountData[] allPlayers = [multiCharPlayer, ..others];
        Dictionary<long, float> before = allPlayers.ToDictionary(p => p.AccountId, GetElo);

        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(
                GameResult.TeamAWon,
                [..Actors(multiCharPlayer.AccountId, 3), others[0].AccountId],
                others.Skip(1).Select(p => p.AccountId).ToArray()),
            [MakeMatchPlayerDataWithChars(multiCharPlayer, 3), ..others.Select(MakeMatchPlayerData)],
            DefaultConf(),
            now,
            id => allPlayers.Single(p => p.AccountId == id),
            // A recent match in each player's role, so that no confidence changes
            query => [MakeMatch(GameType.PvP, now - TimeSpan.FromHours(1), numControlledCharacters: query.AccountId == multiCharPlayer.AccountId ? 3 : 1)],
            _ => { });

        Assert.All(others.Skip(1), p => Assert.Equal(-22f, GetElo(p) - before[p.AccountId], precision: 3));
        // A's 4 characters share 4 * 22, by factor: 3 * 1.0 / 0.875 and 0.5 / 0.875 of 22
        Assert.Equal(22f * 3 / 0.875f, GetElo(multiCharPlayer) - before[multiCharPlayer.AccountId], precision: 3);
        Assert.Equal(22f * 0.5f / 0.875f, GetElo(others[0]) - before[others[0].AccountId], precision: 3);

        static float GetElo(PersistedAccountData player)
        {
            player.ExperienceComponent.EloValues.GetElo(EloKey, out float elo, out _);
            return elo;
        }
    }

    // The match history is asked for each player's role (MatchHistoryDao.FindBySubType), so that a role played rarely
    // is found behind any number of other matches; for matches created since a day before the longest retention step
    // (180 days in DefaultConf); and for enough of them to settle an upgrade to any level: the highest of DefaultConf
    // asks for 25, and the game being rated is among them
    [Fact]
    public void Confidence_HistoryAskedForEachPlayersRole()
    {
        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        var multiCharPlayer = MakePlayer(1, "Multi", 1500f, 0);
        var opponent = MakePlayer(2, "Opp", 1500f, 0);
        var allPlayers = new[] { multiCharPlayer, opponent }.ToDictionary(p => p.AccountId);
        List<MatchHistoryDao.SubTypeQuery> queries = [];

        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, Actors(multiCharPlayer.AccountId, 2), [opponent.AccountId]),
            [MakeMatchPlayerDataWithChars(multiCharPlayer, 2), MakeMatchPlayerData(opponent)],
            DefaultConf(),
            now,
            id => allPlayers[id],
            query =>
            {
                queries.Add(query);
                return [];
            },
            _ => { });

        DateTime since = now - TimeSpan.FromDays(181);
        Assert.Equal(
            [
                new MatchHistoryDao.SubTypeQuery(multiCharPlayer.AccountId, GameType.PvP, SubType, 2, since, 26),
                new MatchHistoryDao.SubTypeQuery(opponent.AccountId, GameType.PvP, SubType, 1, since, 26),
            ],
            queries);
    }

    // How far back the history is looked at comes from the retention steps: with a longest step of 400 days, a match
    // 300 days ago is found and decays the level by one step (it is past the 90-day one), where with DefaultConf's
    // 180 days the role would count as never played (Confidence_OldMatch_ResetsAsNeverPlayed)
    [Fact]
    public void Confidence_LongerRetention_OlderMatchesLookedAt()
    {
        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        var p1 = MakePlayer(1, "P1", 1500f, 2);
        var p2 = MakePlayer(2, "P2", 1500f, 0);
        MatchmakingConfiguration conf = DefaultConf();
        conf.EloConfidenceRetention = [TimeSpan.FromDays(30), TimeSpan.FromDays(90), TimeSpan.FromDays(400)];
        List<DateTime> since = [];

        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, [p1.AccountId], [p2.AccountId]),
            [MakeMatchPlayerData(p1), MakeMatchPlayerData(p2)],
            conf,
            now,
            id => id == p1.AccountId ? p1 : p2,
            query =>
            {
                since.Add(query.Since);
                return [MakeMatch(GameType.PvP, now - TimeSpan.FromDays(300))];
            },
            _ => { });

        Assert.All(since, s => Assert.Equal(now - TimeSpan.FromDays(401), s));
        p1.ExperienceComponent.EloValues.GetElo(EloKey, out _, out int cf);
        Assert.Equal(1, cf);
    }

    // A longest step reaching back past the earliest date (TimeSpan.MaxValue, a level that never decays), or to within
    // the history search's one-day margin of it, has the whole history looked at, where computing the dates would
    // overflow and fail the update: a match 1000 days ago is found and decays the level by one step
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Confidence_RetentionReachingTheEarliestDate_WholeHistoryLookedAt(bool pastTheEarliestDate)
    {
        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        var p1 = MakePlayer(1, "P1", 1500f, 2);
        var p2 = MakePlayer(2, "P2", 1500f, 0);
        MatchmakingConfiguration conf = DefaultConf();
        TimeSpan longestStep = pastTheEarliestDate
            ? TimeSpan.MaxValue
            : now - DateTime.MinValue - TimeSpan.FromHours(12);
        conf.EloConfidenceRetention = [TimeSpan.FromDays(30), TimeSpan.FromDays(90), longestStep];
        List<DateTime> since = [];

        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, [p1.AccountId], [p2.AccountId]),
            [MakeMatchPlayerData(p1), MakeMatchPlayerData(p2)],
            conf,
            now,
            id => id == p1.AccountId ? p1 : p2,
            query =>
            {
                since.Add(query.Since);
                return [MakeMatch(GameType.PvP, now - TimeSpan.FromDays(1000))];
            },
            _ => { });

        Assert.Equal([DateTime.MinValue, DateTime.MinValue], since);
        p1.ExperienceComponent.EloValues.GetElo(EloKey, out float elo, out int cf);
        Assert.Equal(1, cf);
        Assert.True(elo > 1500f);
    }

    // --- InitElo ---

    [Fact]
    public void InitElo_KeyAlreadyExists_NoUpdate()
    {
        var account = MakePlayer(1, "P1", 1500f, 2);
        int updaterCount = 0;
        Elo.InitElo(account.AccountId, EloKey, null, _ => account, _ => updaterCount++);
        Assert.Equal(0, updaterCount);
        account.ExperienceComponent.EloValues.GetElo(EloKey, out float elo, out _);
        Assert.Equal(1500f, elo);
    }

    [Fact]
    public void InitElo_NoFallbackKey_NoUpdate()
    {
        // "PvP$ranked" absent; fallback "PvP" also absent (account only has lowercase "pvp" key)
        var account = MakePlayer(1, "P1", 1500f, 2);
        int updaterCount = 0;
        Elo.InitElo(account.AccountId, "PvP$ranked", null, _ => account, _ => updaterCount++);
        Assert.Equal(0, updaterCount);
        Assert.False(account.ExperienceComponent.EloValues.Values.ContainsKey("PvP$ranked"));
    }

    [Fact]
    public void InitElo_FallbackExists_CopiesAndUpdates()
    {
        var account = MakePlayer(1, "P1", 1500f, 0);
        account.ExperienceComponent.EloValues.UpdateElo("PvP", 1800f, 1);
        int updaterCount = 0;
        Elo.InitElo(account.AccountId, "PvP$ranked", null, _ => account, _ => updaterCount++);
        Assert.Equal(1, updaterCount);
        account.ExperienceComponent.EloValues.GetElo("PvP$ranked", out float elo, out int cf);
        Assert.Equal(1800f, elo);
        Assert.Equal(1, cf);
    }

    [Fact]
    public void InitElo_CopiedDatumIsIndependent()
    {
        // EloDatum.Clone() must produce an independent copy so mutating the fallback doesn't affect the new key
        var account = MakePlayer(1, "P1", 1500f, 0);
        account.ExperienceComponent.EloValues.UpdateElo("PvP", 1800f, 1);
        Elo.InitElo(account.AccountId, "PvP$ranked", null, _ => account, _ => { });
        account.ExperienceComponent.EloValues.UpdateElo("PvP", 2000f, 0);
        account.ExperienceComponent.EloValues.GetElo("PvP$ranked", out float elo, out int cf);
        Assert.Equal(1800f, elo);
        Assert.Equal(1, cf);
    }

    [Fact]
    public void InitElo_AsymmetricWithBaseKey_CopiesBaseNotGameType()
    {
        var account = MakePlayer(1, "P1", 1500f, 0);
        account.ExperienceComponent.EloValues.UpdateElo("PvP", 1800f, 1);
        account.ExperienceComponent.EloValues.UpdateElo("PvP$base", 1900f, 2);
        int updaterCount = 0;
        Elo.InitElo(account.AccountId, "PvP$asymmetric", "PvP$base", _ => account, _ => updaterCount++);
        Assert.Equal(1, updaterCount);
        account.ExperienceComponent.EloValues.GetElo("PvP$asymmetric", out float elo, out int cf);
        Assert.Equal(1900f, elo);
        Assert.Equal(2, cf);
    }

    [Fact]
    public void InitElo_AsymmetricWithoutBaseKey_CopiesGameType()
    {
        // What the base sub type's Elo would start from; the base's is not created
        var account = MakePlayer(1, "P1", 1500f, 0);
        account.ExperienceComponent.EloValues.UpdateElo("PvP", 1800f, 1);
        int updaterCount = 0;
        Elo.InitElo(account.AccountId, "PvP$asymmetric", "PvP$base", _ => account, _ => updaterCount++);
        Assert.Equal(1, updaterCount);
        account.ExperienceComponent.EloValues.GetElo("PvP$asymmetric", out float elo, out int cf);
        Assert.Equal(1800f, elo);
        Assert.Equal(1, cf);
        Assert.False(account.ExperienceComponent.EloValues.Values.ContainsKey("PvP$base"));
    }

    [Fact]
    public void InitElo_AsymmetricWithNeitherKey_StaysDefault()
    {
        var account = MakePlayer(1, "P1", 1500f, 0);
        int updaterCount = 0;
        Elo.InitElo(account.AccountId, "PvP$asymmetric", "PvP$base", _ => account, _ => updaterCount++);
        Assert.Equal(0, updaterCount);
        Assert.False(account.ExperienceComponent.EloValues.Values.ContainsKey("PvP$asymmetric"));
    }

    // --- GetEloKey format ---

    [Fact]
    public void GetEloKey_Format()
    {
        var subType = new GameSubType { LocalizedName = "5v5" };
        Assert.Equal("PvP$5v5", Elo.GetEloKey(GameType.PvP, subType));
    }

    // --- additional confidence update logic ---

    [Fact]
    public void Confidence_MatchAt60Days_NoDecay()
    {
        // 30d < 60d < 90d: loop hits i=0 → delta = -0 = 0; upgrade skipped (cf=2 is max)
        var now = DateTime.UtcNow;
        var p1 = MakePlayer(1, "P1", 1500f, 2);
        var p2 = MakePlayer(2, "P2", 1500f, 0);
        var history = new List<PersistedCharacterMatchData>
        {
            MakeMatch(GameType.PvP, now - TimeSpan.FromDays(60))
        };
        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, [p1.AccountId], [p2.AccountId]),
            [MakeMatchPlayerData(p1), MakeMatchPlayerData(p2)],
            DefaultConf(),
            now,
            id => id == p1.AccountId ? p1 : p2,
            _ => history,
            _ => { });
        p1.ExperienceComponent.EloValues.GetElo(EloKey, out _, out int cf);
        Assert.Equal(2, cf);
    }

    [Fact]
    public void Confidence_MatchAt120Days_DecaysByOne()
    {
        // 90d < 120d < 180d: loop hits i=1 → delta = -1; 2-1 = 1
        var now = DateTime.UtcNow;
        var p1 = MakePlayer(1, "P1", 1500f, 2);
        var p2 = MakePlayer(2, "P2", 1500f, 0);
        var history = new List<PersistedCharacterMatchData>
        {
            MakeMatch(GameType.PvP, now - TimeSpan.FromDays(120))
        };
        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, [p1.AccountId], [p2.AccountId]),
            [MakeMatchPlayerData(p1), MakeMatchPlayerData(p2)],
            DefaultConf(),
            now,
            id => id == p1.AccountId ? p1 : p2,
            _ => history,
            _ => { });
        p1.ExperienceComponent.EloValues.GetElo(EloKey, out _, out int cf);
        Assert.Equal(1, cf);
    }

    [Fact]
    public void Confidence_AlreadyAtMaxLevel_NoUpgrade()
    {
        // cf=2 equals EloConfidenceUpgrade.Count=2, so the upgrade branch is never entered
        var now = DateTime.UtcNow;
        var p1 = MakePlayer(1, "P1", 1500f, 2);
        var p2 = MakePlayer(2, "P2", 1500f, 0);
        var history = Enumerable.Range(0, 30)
            .Select(_ => MakeMatch(GameType.PvP, now - TimeSpan.FromHours(12)))
            .ToList();
        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, [p1.AccountId], [p2.AccountId]),
            [MakeMatchPlayerData(p1), MakeMatchPlayerData(p2)],
            DefaultConf(),
            now,
            id => id == p1.AccountId ? p1 : p2,
            _ => history,
            _ => { });
        p1.ExperienceComponent.EloValues.GetElo(EloKey, out _, out int cf);
        Assert.Equal(2, cf);
    }

    [Fact]
    public void Confidence_UpgradeFromLevelOne_ToLevelTwo()
    {
        // cf=1, 25 recent PvP matches → EloConfidenceUpgrade[1]=25 threshold met → cf becomes 2
        var now = DateTime.UtcNow;
        var p1 = MakePlayer(1, "P1", 1500f, 1);
        var p2 = MakePlayer(2, "P2", 1500f, 0);
        var history = Enumerable.Range(0, 25)
            .Select(_ => MakeMatch(GameType.PvP, now - TimeSpan.FromHours(12)))
            .ToList();
        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, [p1.AccountId], [p2.AccountId]),
            [MakeMatchPlayerData(p1), MakeMatchPlayerData(p2)],
            DefaultConf(),
            now,
            id => id == p1.AccountId ? p1 : p2,
            _ => history,
            _ => { });
        p1.ExperienceComponent.EloValues.GetElo(EloKey, out _, out int cf);
        Assert.Equal(2, cf);
    }

    [Fact]
    public void Confidence_MatchOfDifferentSubType_TreatedAsNoHistory()
    {
        // No match with the correct subtype → lastMatch=null → delta=-100 → cf drops to 0
        var now = DateTime.UtcNow;
        var p1 = MakePlayer(1, "P1", 1500f, 2);
        var p2 = MakePlayer(2, "P2", 1500f, 0);
        var history = Enumerable.Range(0, 30)
            .Select(_ => new PersistedCharacterMatchData
            {
                MatchComponent = new MatchComponent
                {
                    GameType = GameType.PvP,
                    MatchTime = now - TimeSpan.FromHours(1),
                    SubTypeLocTag = "wrongSubType"
                }
            })
            .ToList();
        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(GameResult.TeamAWon, [p1.AccountId], [p2.AccountId]),
            [MakeMatchPlayerData(p1), MakeMatchPlayerData(p2)],
            DefaultConf(),
            now,
            id => id == p1.AccountId ? p1 : p2,
            _ => history,
            _ => { });
        p1.ExperienceComponent.EloValues.GetElo(EloKey, out _, out int cf);
        Assert.Equal(0, cf);
    }

    // --- ELO conservation ---

    [Fact]
    public void EloChange_TotalEloConserved()
    {
        // For equal-size teams, the total ELO gain across all players is zero
        var (teamA, teamB) = MakeSymmetricTeams(1800f, 1400f, 1, 2);
        RunGame(teamA, teamB, GameResult.TeamBWon, out float[] gainA, out float[] gainB);
        Assert.Equal(0f, gainA.Sum() + gainB.Sum(), precision: 3);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(2, 0)]
    public void EloChange_PlayerControllingSeveralWithOtherConfidence_TotalEloConserved(
        int multiCharConfidence,
        int othersConfidence)
    {
        // Team A: a player controlling 3 characters and one controlling 1; team B: 4 players
        var now = DateTime.UtcNow;
        var multiCharPlayer = MakePlayer(1, "Multi", 1500f, multiCharConfidence);
        PersistedAccountData[] others = Enumerable.Range(2, 5)
            .Select(id => MakePlayer(id, $"P{id}", 1500f, othersConfidence))
            .ToArray();
        PersistedAccountData[] allPlayers = [multiCharPlayer, ..others];
        Dictionary<long, float> before = allPlayers.ToDictionary(p => p.AccountId, GetElo);

        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(
                GameResult.TeamAWon,
                [..Actors(multiCharPlayer.AccountId, 3), others[0].AccountId],
                others.Skip(1).Select(p => p.AccountId).ToArray()),
            [MakeMatchPlayerDataWithChars(multiCharPlayer, 3), ..others.Select(MakeMatchPlayerData)],
            DefaultConf(),
            now,
            id => allPlayers.Single(p => p.AccountId == id),
            // A recent match in each player's role, so that no confidence changes
            query => [MakeMatch(GameType.PvP, now - TimeSpan.FromHours(1), numControlledCharacters: query.AccountId == multiCharPlayer.AccountId ? 3 : 1)],
            _ => { });

        multiCharPlayer.ExperienceComponent.EloValues.GetElo(EloKey, out _, out int cf);
        Assert.Equal(multiCharConfidence, cf);
        Assert.Equal(0f, allPlayers.Sum(p => GetElo(p) - before[p.AccountId]), precision: 3);

        static float GetElo(PersistedAccountData player)
        {
            player.ExperienceComponent.EloValues.GetElo(EloKey, out float elo, out _);
            return elo;
        }
    }

    // --- fixture helpers ---

    private static PersistedAccountData MakePlayer(long id, string name, float elo, int confidence)
        => TestAccountHelper.MakeAccount(id, name, elo, confidence, EloKey);

    private static MatchPlayerData MakeMatchPlayerData(PersistedAccountData player) =>
        new(
            player.AccountId,
            player.Handle,
            EloKey,
            player.ExperienceComponent.EloValues,
            1,
            [CharacterType.PendingWillFill],
            []);

    private static MatchPlayerData MakeMatchPlayerDataWithChars(PersistedAccountData player, int numChars) =>
        new(
            player.AccountId,
            player.Handle,
            EloKey,
            player.ExperienceComponent.EloValues,
            1,
            Enumerable.Repeat(CharacterType.PendingWillFill, numChars).ToList(),
            []);

    private static (PersistedAccountData[], PersistedAccountData[]) MakeSymmetricTeams(
        float eloA, float eloB, int confidenceA, int confidenceB)
    {
        return (
            [MakePlayer(1, "A", eloA, confidenceA)],
            [MakePlayer(2, "B", eloB, confidenceB)]
        );
    }

    private static void RunGame(
        PersistedAccountData[] teamA,
        PersistedAccountData[] teamB,
        GameResult result,
        out float[] gainA,
        out float[] gainB)
    {
        var now = DateTime.UtcNow;
        var allPlayers = teamA.Concat(teamB).ToDictionary(p => p.AccountId);
        var beforeA = teamA.Select(p => { p.ExperienceComponent.EloValues.GetElo(EloKey, out float e, out _); return e; }).ToArray();
        var beforeB = teamB.Select(p => { p.ExperienceComponent.EloValues.GetElo(EloKey, out float e, out _); return e; }).ToArray();

        // Provide one recent match per player so confidence doesn't change (upgrade threshold not met)
        var stableHistory = new List<PersistedCharacterMatchData>
        {
            MakeMatch(GameType.PvP, now - TimeSpan.FromHours(1))
        };

        Elo.OnGameEnded(
            MakeGameInfo(GameType.PvP),
            MakeSummary(result, teamA.Select(p => p.AccountId).ToArray(), teamB.Select(p => p.AccountId).ToArray()),
            teamA.Concat(teamB).Select(MakeMatchPlayerData).ToList(),
            DefaultConf(),
            now,
            id => allPlayers[id],
            _ => stableHistory,
            _ => { });

        gainA = teamA.Select((p, i) =>
        {
            p.ExperienceComponent.EloValues.GetElo(EloKey, out float e, out _);
            return e - beforeA[i];
        }).ToArray();

        gainB = teamB.Select((p, i) =>
        {
            p.ExperienceComponent.EloValues.GetElo(EloKey, out float e, out _);
            return e - beforeB[i];
        }).ToArray();
    }

    private void RunGameCustom(
        PersistedAccountData[] teamA,
        PersistedAccountData[] teamB,
        GameResult result,
        GameType gameType,
        ref int updaterCallCount)
    {
        var allPlayers = teamA.Concat(teamB).ToDictionary(p => p.AccountId);
        int count = 0;

        Elo.OnGameEnded(
            MakeGameInfo(gameType),
            MakeSummary(result, teamA.Select(p => p.AccountId).ToArray(), teamB.Select(p => p.AccountId).ToArray()),
            teamA.Concat(teamB).Select(MakeMatchPlayerData).ToList(),
            DefaultConf(),
            DateTime.UtcNow,
            id => allPlayers[id],
            _ => [],
            Updater);

        updaterCallCount = count;
        return;

        void Updater(PersistedAccountData _) => count++;
    }

    private static LobbyGameInfo MakeGameInfo(GameType gameType) => new()
    {
        GameServerProcessCode = ProcessCode,
        GameConfig = new LobbyGameConfig
        {
            GameType = gameType,
            SubTypes = [ new GameSubType { LocalizedName = SubType}],
            InstanceSubTypeBit = 1,
        }
    };

    // A player's ids for MakeSummary: the game server reports a summary for each character a player controls
    private static long[] Actors(long accountId, int numControlledCharacters) =>
        Enumerable.Repeat(accountId, numControlledCharacters).ToArray();

    // teamAIds, teamBIds: an id for each summary (Actors)
    private static LobbyGameSummary MakeSummary(GameResult result, long[] teamAIds, long[] teamBIds)
    {
        var summary = new LobbyGameSummary { GameResult = result };
        foreach (long id in teamAIds)
        {
            summary.PlayerGameSummaryList.Add(new PlayerGameSummary { AccountId = id, Team = 0 });
        }
        foreach (long id in teamBIds)
        {
            summary.PlayerGameSummaryList.Add(new PlayerGameSummary { AccountId = id, Team = 1 });
        }
        return summary;
    }

    private static GameSubType MakePvPSubType(bool fourlancer = false) => new()
    {
        LocalizedName = "Test",
        Mods = fourlancer
            ? [GameSubType.SubTypeMods.ControlAllBots]
            : []
    };

    private static MatchmakingConfiguration DefaultConf() => new()
    {
        EloBasePot = 64f,
        EloConfidenceFactor = [1.0f, 0.75f, 0.5f],
        EloConfidenceRetention =
        [
            TimeSpan.FromDays(30),
            TimeSpan.FromDays(90),
            TimeSpan.FromDays(180)
        ],
        EloConfidenceUpgrade = [10, 25]
    };

    // processCode: the game server's; ProcessCode for the game being rated.
    // numControlledCharacters: the player's actors, and an opponent's; none recorded if null.
    private static PersistedCharacterMatchData MakeMatch(
        GameType gameType,
        DateTime time,
        string? processCode = null,
        string subType = SubType,
        int? numControlledCharacters = null) => new()
    {
        GameServerProcessCode = processCode,
        MatchComponent = new MatchComponent
        {
            GameType = gameType,
            MatchTime = time,
            SubTypeLocTag = subType,
            Actors = numControlledCharacters is null
                ? []
                : Enumerable.Repeat(new MatchComponent.Actor { IsPlayer = true }, numControlledCharacters.Value)
                    .Append(new MatchComponent.Actor { IsPlayer = false })
                    .ToList()
        }
    };
}
