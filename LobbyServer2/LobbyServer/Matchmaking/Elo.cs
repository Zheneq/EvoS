using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.Matchmaking;

public static class Elo
{
    private static readonly ILog log = LogManager.GetLogger(typeof(Elo));
    private static readonly Lock EloLock = new();
    
    public static void OnGameEnded(
        LobbyGameInfo gameInfo,
        LobbyGameSummary gameSummary,
        List<MatchPlayerData> players,
        MatchmakingConfiguration conf,
        DateTime now,
        IAccountProvider accountProvider,
        IMatchHistoryProvider matchHistoryProvider,
        IAccountUpdater accountUpdater)
    {
        if (gameSummary is null
            || gameSummary.GameResult != GameResult.TeamAWon && gameSummary.GameResult != GameResult.TeamBWon
            || gameInfo.GameConfig.GameType != GameType.PvP)
        {
            return;
        }
        
        Dictionary<long, MatchPlayerData> matchPlayerDatas = players.ToDictionary(p => p.AccountId);
        List<MatchPlayerData> teamA = gameSummary.PlayerGameSummaryList
            .Where(pgs => pgs.IsInTeamA())
            .DistinctBy(pgs => pgs.AccountId)
            .Select(pgs => matchPlayerDatas[pgs.AccountId])
            .ToList();
        List<MatchPlayerData> teamB = gameSummary.PlayerGameSummaryList
            .Where(pgs => pgs.IsInTeamB())
            .DistinctBy(pgs => pgs.AccountId)
            .Select(pgs => matchPlayerDatas[pgs.AccountId])
            .ToList();
        
        log.Info($"Game {gameInfo.Name} ended, " +
                 $"{string.Join(", ", teamA.Select(acc => acc.Handle))} {(gameSummary.GameResult == GameResult.TeamAWon ? "won" : "lost")}, " +
                 $"{string.Join(", ", teamB.Select(acc => acc.Handle))} {(gameSummary.GameResult == GameResult.TeamBWon ? "won" : "lost")}");

        lock (EloLock)
        {
            // The rewards are scaled by the confidence levels the game leaves, not by the levels at the match's start:
            // a level the game changes applies from this game on, so that the first game after a break, or in a new
            // role, already counts at the decayed level
            Dictionary<long, int> confidenceLevels = teamA.Concat(teamB).ToDictionary(
                data => data.AccountId,
                data => UpdateConfidence(
                    data,
                    GetNumControlledCharacters(gameSummary, data.AccountId),
                    gameInfo.GameConfig.GameType,
                    gameInfo.GameConfig.SelectedSubType.LocalizedName,
                    gameInfo.GameServerProcessCode,
                    conf,
                    now,
                    accountProvider,
                    matchHistoryProvider,
                    accountUpdater));
            int result = gameSummary.GameResult == GameResult.TeamAWon ? 1 : 0;
            float eloChange = GetEloChange(teamA, teamB, confidenceLevels, conf, result);
            AwardEloTeam(teamA, confidenceLevels, conf, eloChange, accountProvider, accountUpdater);
            AwardEloTeam(teamB, confidenceLevels, conf, -eloChange, accountProvider, accountUpdater);
        }
    }

    // Returns the confidence level the game leaves, as the account has it.
    // numControlledCharacters: the player's in this game, as its match history entry will have it
    private static int UpdateConfidence(
        MatchPlayerData player,
        int numControlledCharacters,
        GameType gameType,
        string subType,
        string processCode,
        MatchmakingConfiguration conf,
        DateTime now,
        IAccountProvider accountProvider,
        IMatchHistoryProvider matchHistoryProvider,
        IAccountUpdater accountUpdater)
    {
        PersistedAccountData account = accountProvider(player.AccountId);
        // The player's previous matches in the role this key rates: of the subtype as recorded (an asymmetric game is
        // recorded as its base subtype), controlling as many characters. Otherwise playing one role would build up
        // the confidence of another. Counted from the game summary, not player.NumControlledCharacters, which leaves
        // out the bots a ControlAllBots sub type gives the player. Asked for by role, so that a role played rarely is
        // found however many other matches came after, and only as far back as the longest retention step
        // (GetOldestMatchTime); filtered here as well.
        DateTime oldestMatchTime = GetOldestMatchTime(conf, now);
        List<PersistedCharacterMatchData> matches = matchHistoryProvider(new MatchHistoryDao.SubTypeQuery(
                player.AccountId,
                gameType,
                subType,
                numControlledCharacters,
                GetHistorySince(oldestMatchTime),
                GetHistoryLimit(conf)))
            .Where(m => processCode is null || m.GameServerProcessCode != processCode)
            .Where(m => m.MatchComponent.GameType == gameType
                        && m.MatchComponent.SubTypeLocTag == subType
                        && MatchHistoryDao.CountControlledCharacters(m.MatchComponent) == numControlledCharacters
                        && m.MatchComponent.MatchTime >= oldestMatchTime)
            .ToList();
        PersistedCharacterMatchData lastMatch = matches.FirstOrDefault();

        int confidenceLevelDelta = -100;
        if (lastMatch is not null)
        {
            confidenceLevelDelta = 0;
            TimeSpan timeSinceLastMatch = now - lastMatch.MatchComponent.MatchTime;
            for (int i = conf.EloConfidenceRetention.Count - 1; i >= 0; i--)
            {
                if (timeSinceLastMatch > conf.EloConfidenceRetention[i])
                {
                    confidenceLevelDelta = -i;
                    break;
                }
            }

            int eloConfidenceLevel = player.GetEloConfidenceLevel();
            if (eloConfidenceLevel < conf.EloConfidenceUpgrade.Count)
            {
                int num = matches.Count(m => now - m.MatchComponent.MatchTime < conf.EloConfidenceRetention[0]);
                if (num >= conf.EloConfidenceUpgrade[eloConfidenceLevel])
                {
                    confidenceLevelDelta = 1;
                }
            }
        }

        int currentConfLevel = player.GetEloConfidenceLevel();
        log.Info($"Updating {player.Handle}'s {player.EloKey} elo confidence level " +
                 $"{currentConfLevel} -> {Math.Max(0, currentConfLevel + confidenceLevelDelta)}");
        
        account.ExperienceComponent.EloValues.ApplyDelta(player.EloKey, 0, confidenceLevelDelta);
        accountUpdater(account);

        account.ExperienceComponent.EloValues.GetElo(player.EloKey, out _, out int newConfLevel);
        return Math.Max(newConfLevel, 0);
    }

    // How many of a role's latest matches UpdateConfidence needs: as many as the highest upgrade asks for, the latest
    // match's time among them, and one more for the game being rated, which is in the match history by then
    internal static int GetHistoryLimit(MatchmakingConfiguration conf)
    {
        return Math.Max(1, conf.EloConfidenceUpgrade.DefaultIfEmpty(0).Max()) + 1;
    }

    // The matches UpdateConfidence looks at ended no longer ago than the longest retention step. One older would only
    // decay the level by every step; instead, a role last played before then counts as never played, which resets
    // the level (the same with the default steps and levels), and the history is not searched further back. Nothing
    // is too old if there are no steps, or if the longest reaches back past the earliest date (e.g. TimeSpan.MaxValue
    // for a level that never decays), which the subtraction would overflow.
    internal static DateTime GetOldestMatchTime(MatchmakingConfiguration conf, DateTime now)
    {
        if (conf.EloConfidenceRetention.Count == 0)
        {
            return DateTime.MinValue;
        }

        TimeSpan longestStep = conf.EloConfidenceRetention.Max();
        return longestStep >= now - DateTime.MinValue ? DateTime.MinValue : now - longestStep;
    }

    // The history is searched by when a match was created, the date it is indexed by. A match is created before it
    // ends, and its creation date is saved with no time zone, so it can be read hours off: a day earlier covers both.
    // No earlier than the earliest date, which the subtraction would overflow.
    internal static DateTime GetHistorySince(DateTime oldestMatchTime)
    {
        TimeSpan margin = TimeSpan.FromDays(1);
        return oldestMatchTime - DateTime.MinValue <= margin ? DateTime.MinValue : oldestMatchTime - margin;
    }

    // As the match's history entry counts them (MatchHistoryDao.CountControlledCharacters): one actor for each of the
    // player's summaries
    private static int GetNumControlledCharacters(LobbyGameSummary gameSummary, long accountId)
    {
        return Math.Max(1, gameSummary.PlayerGameSummaryList.Count(pgs => pgs.AccountId == accountId));
    }

    // The team's average of a value of its players, each counted once for each character they control. Every team
    // average here is one of these, so that a player controlling several characters weighs as much in each.
    private static float GetTeamAverage(List<MatchPlayerData> team, Func<MatchPlayerData, float> value)
    {
        return team.Sum(p => value(p) * p.NumControlledCharacters) / team.Sum(p => p.NumControlledCharacters);
    }

    public static float GetTeamElo(List<MatchPlayerData> team)
    {
        return GetTeamAverage(team, p => p.GetElo());
    }

    private static float GetTeamConfidenceFactor(
        List<MatchPlayerData> team,
        Dictionary<long, int> confidenceLevels,
        MatchmakingConfiguration conf)
    {
        return GetTeamAverage(team, p => GetEloConfidenceFactor(confidenceLevels[p.AccountId], conf));
    }

    private static float GetEloChange(
        List<MatchPlayerData> teamA,
        List<MatchPlayerData> teamB,
        Dictionary<long, int> confidenceLevels,
        MatchmakingConfiguration conf,
        int result)
    {
        float k = conf.EloBasePot * (GetTeamConfidenceFactor(teamA, confidenceLevels, conf)
                                     + GetTeamConfidenceFactor(teamB, confidenceLevels, conf)) / 2;
        return k * (result - GetPrediction(teamA, teamB));
    }

    private static float GetPrediction(List<MatchPlayerData> teamA, List<MatchPlayerData> teamB)
    {
        return GetPrediction(GetTeamElo(teamA), GetTeamElo(teamB));
    }

    public static float GetPrediction(float teamAElo, float teamBElo)
    {
        return 1.0f / (1 + MathF.Pow(10, (teamBElo - teamAElo) / 400.0f));
    }

    private static float GetEloConfidenceFactor(int confidenceLevel, MatchmakingConfiguration conf)
    {
        return conf.EloConfidenceFactor[Math.Clamp(confidenceLevel, 0, conf.EloConfidenceFactor.Count-1)];
    }

    private static void AwardElo(MatchPlayerData data, string eloKey, float delta, IAccountProvider accountProvider, IAccountUpdater accountUpdater)
    {
        float currentElo = data.GetElo();
        log.Info($"Updating {data.Handle}'s {eloKey} elo {currentElo} -> {currentElo + delta}");
        var acc = accountProvider(data.AccountId);
        acc.ExperienceComponent.EloValues.ApplyDelta(eloKey, delta, 0);
        accountUpdater(acc);
    }

    // Seeds the Elo under eloKey if the account has none. A sub type's (baseEloKey is null) starts from the game type's,
    // the Elo from before each sub type had its own. An asymmetric sub type's starts from its base sub type's
    // (baseEloKey), or, if the account has none yet, from what the base's would start from, the game type's. If the
    // account has no Elo to start from, the key stays unset, which reads as the default.
    public static void InitElo(long accountId, string eloKey, string baseEloKey, IAccountProvider accountProvider, IAccountUpdater accountUpdater)
    {
        PersistedAccountData account = accountProvider(accountId);
        EloValues eloValues = account.ExperienceComponent.EloValues;

        if (eloValues.Values.ContainsKey(eloKey))
        {
            return;
        }

        string[] fallbackEloKeys = baseEloKey is null
            ? [GetFallbackEloKey(eloKey)]
            : [baseEloKey, GetFallbackEloKey(baseEloKey)];
        foreach (string fallbackEloKey in fallbackEloKeys)
        {
            if (fallbackEloKey is not null && eloValues.Values.TryGetValue(fallbackEloKey, out EloDatum fallbackValue))
            {
                eloValues.Values[eloKey] = (EloDatum)fallbackValue.Clone();
                accountUpdater(account);
                return;
            }
        }
    }

    // Each player's share is scaled by their confidence factor and the number of characters they control, so the
    // team's total is eloDelta for each of its characters
    private static void AwardEloTeam(List<MatchPlayerData> team, Dictionary<long, int> confidenceLevels, MatchmakingConfiguration conf, float eloDelta, IAccountProvider accountProvider, IAccountUpdater accountUpdater)
    {
        float Factor(MatchPlayerData data) => GetEloConfidenceFactor(confidenceLevels[data.AccountId], conf);

        float avgConf = GetTeamConfidenceFactor(team, confidenceLevels, conf);
        foreach (MatchPlayerData data in team)
        {
            AwardElo(data, data.EloKey, eloDelta * Factor(data) * data.NumControlledCharacters / avgConf, accountProvider, accountUpdater);
        }
    }

    // TODO make it a type outside, only convert to string inside Elo class
    public static string GetEloKey(GameType gameType, GameSubType gameSubType)
    {
        return $"{gameType}${gameSubType.LocalizedName}";
    }

    private static string GetFallbackEloKey(string eloKey)
    {
        int indexOf = eloKey.IndexOf('$');
        return indexOf < 0 ? null : eloKey[..indexOf];
    }
}