using System;
using System.Collections.Generic;
using System.Linq;
using CentralServer.LobbyServer.Character;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.Matchmaking;

public class MatchmakerRanked : MatchmakerBase
{
    private static readonly ILog log = LogManager.GetLogger(typeof(Matchmaker));

    
    private readonly Func<MatchmakingConfiguration> _conf;
    protected MatchmakingConfiguration Conf => _conf();
    
    private readonly Random rand = new Random();
    
    public MatchmakerRanked(
        AccountDao accountDao,
        GameType gameType,
        GameSubType subType,
        Func<MatchmakingConfiguration> conf)
        : base(accountDao, gameType, subType)
    {
        _conf = conf;
    }

    protected override bool IgnoreFiltering(List<MatchmakingGroup> queuedGroups, DateTime now)
    {
        double waitTime = Math.Sqrt(queuedGroups.Select(g => Math.Pow((now - g.QueueTime).TotalSeconds, 2)).Average());
        return waitTime > Conf.FallbackTime.TotalSeconds;
    }

    protected override bool FilterMatch(Match match, DateTime now)
    {
        double waitingTime = GetReferenceTime(match, now);
        int maxEloDiff = Conf.MaxTeamEloDifferenceStart +
                         Convert.ToInt32((Conf.MaxTeamEloDifference - Conf.MaxTeamEloDifferenceStart)
                                         * Math.Clamp(waitingTime / Conf.MaxTeamEloDifferenceWaitTime.TotalSeconds, 0, 1));

        float eloDiff = Math.Abs(match.TeamA.Elo - match.TeamB.Elo);
        bool result = eloDiff <= maxEloDiff;
        return result;
    }

    private static double GetReferenceTime(Match match, DateTime now)
    {
        int cutoff = int.Max(1, Convert.ToInt32(MathF.Floor(match.Groups.Count() / 2.0f))); // don't want to keep the first ones to queue waiting for too long
        double waitingTime = match.Groups
            .Select(g => (now - g.QueueTime).TotalSeconds)
            .Order()
            .TakeLast(cutoff)
            .Average();
        return waitingTime;
    }

    public override List<ScoredMatch> GetMatchesRanked(List<MatchmakingGroup> queuedGroups, DateTime now)
    {
        InitElo(queuedGroups);
        return base.GetMatchesRanked(queuedGroups.Take(12).ToList(), now);
    }

    // Under the key each player is rated by, which is not this matchmaker's in an asymmetric sub type's pool: there,
    // a player is rated as the sub type they queued for, an asymmetric one or the base
    private void InitElo(List<MatchmakingGroup> queuedGroups)
    {
        IEnumerable<QueuePlayerData> players = queuedGroups
            .SelectMany(g => g.Members)
            .DistinctBy(data => (data.AccountId, data.EloKey));

        foreach (QueuePlayerData data in players)
        {
            Elo.InitElo(
                data.AccountId,
                data.EloKey,
                data.BaseEloKey,
                _accountDao.GetAccount,
                (accountId, change) => _accountDao.Update(accountId, AccountParts.Experience, change));
        }
    }

    protected override ScoredMatch RankMatch(Match match, DateTime now)
    {
        float teamEloDifferenceFactor = 1 - Cap(Math.Abs(match.TeamA.Elo - match.TeamB.Elo) / Conf.MaxTeamEloDifference);
        float teammateEloDifferenceAFactor = 1 - Cap((match.TeamA.MaxElo - match.TeamA.MinElo) / Conf.TeammateEloDifferenceWeightCap);
        float teammateEloDifferenceBFactor = 1 - Cap((match.TeamB.MaxElo - match.TeamB.MinElo) / Conf.TeammateEloDifferenceWeightCap);
        float teammateEloDifferenceFactor = (teammateEloDifferenceAFactor + teammateEloDifferenceBFactor) * 0.5f;
        List<(double Weight, double Seconds)> waitTimes = GetWaitTimes(match, now);
        double waitTime = Math.Sqrt(waitTimes.Sum(w => w.Weight * Math.Pow(w.Seconds, 2)) / waitTimes.Sum(w => w.Weight));
        // heavily favors those who has waited longer, but satisfied if even just one of them is picked
        float waitTimeFactor = Cap((float)(waitTime / Conf.WaitingTimeWeightCap.TotalSeconds));
        // a plain sum, so leaving a waiter out costs the same no matter who else is seated
        float seatedWaitTimeFactor = (float)(waitTimes.Sum(w => w.Weight * Cap((float)(w.Seconds / Conf.SeatedWaitingTimeWeightCap.TotalSeconds)))
                                             / match.Groups.Sum(g => g.Slots));
        // TODO team composition does not matter for ranked
        float teamCompositionFactor = (GetTeamCompositionFactor(match.TeamA) + GetTeamCompositionFactor(match.TeamB)) * 0.5f;
        float teamBlockFactor = (GetBlocksFactor(match.TeamA) + GetBlocksFactor(match.TeamB)) * 0.5f;
        float teamConfidenceBalanceFactor = GetTeamConfidenceBalanceFactor(match);
        float asymmetricFactor = GetAsymmetricFactor(match);
        float tieBreakerFactor = GetTieBreakerFactor(match);
        
        // TODO balance max - min elo in the team
        // TODO recently canceled matches factor
        // TODO match-to-match variance factor
        // TODO accumulated wait time (time spent in queue for the last hour?)
        // TODO win history factor (too many losses - try not to put into a disadvantaged team)?
        // TODO non-linearity?
        
        // TODO if you are waiting for 20 minutes, you must be in the next game
        // TODO overrides like "we must have this player in the next match" & "we must start next match by specific time"

        float teamEloDifferenceFactorWeighted = teamEloDifferenceFactor * Conf.TeamEloDifferenceWeight;
        float teammateEloDifferenceFactorWeighted = teammateEloDifferenceFactor * Conf.TeammateEloDifferenceWeight;
        float waitTimeFactorWeighted = waitTimeFactor * Conf.WaitingTimeWeight;
        float seatedWaitTimeFactorWeighted = seatedWaitTimeFactor * Conf.SeatedWaitingTimeWeight;
        float teamCompositionFactorWeighted = teamCompositionFactor * Conf.TeamCompositionWeight;
        float teamBlockFactorWeighted = teamBlockFactor * Conf.TeamBlockWeight;
        float teamConfidenceBalanceFactorWeighted = teamConfidenceBalanceFactor * Conf.TeamConfidenceBalanceWeight;
        float asymmetricFactorWeighted = asymmetricFactor * Conf.AsymmetricWeight;
        float tieBreakerFactorWeighted = tieBreakerFactor * Conf.TieBreakerWeight;
        float score =
            teamEloDifferenceFactorWeighted
            + teammateEloDifferenceFactorWeighted
            + waitTimeFactorWeighted
            + seatedWaitTimeFactorWeighted
            + teamCompositionFactorWeighted
            + teamBlockFactorWeighted
            + teamConfidenceBalanceFactorWeighted
            + asymmetricFactorWeighted
            + tieBreakerFactorWeighted;
        
        string description = $"Score {score:0.00} " +
                  $"(tElo:{teamEloDifferenceFactorWeighted:0.00} [{teamEloDifferenceFactor:0.00}], " +
                  $"tmElo:{teammateEloDifferenceFactorWeighted:0.00} [{teammateEloDifferenceFactor:0.00}], " +
                  $"q:{waitTimeFactorWeighted:0.00} [{waitTimeFactor:0.00}], " +
                  $"qS:{seatedWaitTimeFactorWeighted:0.00} [{seatedWaitTimeFactor:0.00}], " +
                  $"tComp:{teamCompositionFactorWeighted:0.00} [{teamCompositionFactor:0.00}], " +
                  $"blocks:{teamBlockFactorWeighted:0.00} [{teamBlockFactor:0.00}], " +
                  $"tConf:{teamConfidenceBalanceFactorWeighted:0.00} [{teamConfidenceBalanceFactor:0.00}], " +
                  $"asymm:{asymmetricFactorWeighted:0.00} [{asymmetricFactor:0.00}], " +
                  $"tieBr:{tieBreakerFactorWeighted:0.00} [{tieBreakerFactor:0.00}]" +
                  ")";

        return new ScoredMatch(match, score, description);
    }

    private static float Cap(float factor)
    {
        return Math.Clamp(factor, 0, 1);
    }

    private List<(double Weight, double Seconds)> GetWaitTimes(Match match, DateTime now)
    {
        return match.Groups
            .Select(g => (
                Weight: 1.0 + Conf.WaitingTimeGroupMemberFactor * (g.Players - 1),
                Seconds: (now - g.QueueTime).TotalSeconds))
            .ToList();
    }

    private static float GetTeamCompositionFactor(Match.Team team)
    {
        if (team.Groups.Count == 1)
        {
            return 1;
        }
        
        float score = 0;
        Dictionary<CharacterRole,int> roles = team.MatchPlayerDatas.Values
            .SelectMany(acc => acc.SelectedCharacters)
            .Select(ch => CharacterConfigs.Characters[ch].CharacterRole)
            .GroupBy(role => role)
            .ToDictionary(el => el.Key, el => el.Count());
        
        if (roles.ContainsKey(CharacterRole.Tank))
        {
            score += 0.3f;
        }
        if (roles.ContainsKey(CharacterRole.Support))
        {
            score += 0.3f;
        }
        if (roles.TryGetValue(CharacterRole.Assassin, out int flNum))
        {
            score += 0.2f * Math.Min(flNum, 2);
        }
        if (roles.TryGetValue(CharacterRole.None, out int fillNum))
        {
            score += 0.27f * Math.Min(fillNum, 4);
        }

        return Math.Min(score, 1);
    }

    private static float GetBlocksFactor(Match.Team team)
    {
        if (team.Groups.Count == 1)
        {
            return 1;
        }
        
        int totalBlocks = team.MatchPlayerDatas.Values
            .Select(data => team.AccountIds.Count(accId => data.BlockedAccounts.Contains(accId)))
            .Sum();

        return 1 - Math.Min(totalBlocks * 0.125f, 1);
    }

    // Internal for MatchmakerTest
    internal static float GetTeamConfidenceBalanceFactor(Match match)
    {
        int diff = Math.Abs(GetTeamConfidence(match.TeamA) - GetTeamConfidence(match.TeamB));
        return 1 - Cap(diff * 0.33f);
    }

    // A player's confidence level is counted once for each character they control, as their Elo is in the team's
    // (Elo.GetTeamElo). The teams have as many characters each, so their sums compare as averages would.
    // TODO reuse Elo.cs implementation
    private static int GetTeamConfidence(Match.Team team)
    {
        return team.MatchPlayerDatas.Values.Sum(data => data.EloConfidenceLevel * data.NumControlledCharacters);
    }

    private float GetAsymmetricFactor(Match match)
    {
        int extraControlledCharacters = match.Groups.Select(g => g.Slots - g.Players).Sum();
        int maxExtraControlledCharacters = match.Groups.Select(g => g.Slots - g.Players).Max();
        return 1 - Cap((extraControlledCharacters + maxExtraControlledCharacters) * 0.083f);
    }

    private float GetTieBreakerFactor(Match match)
    {
        return rand.NextSingle();
    }
}