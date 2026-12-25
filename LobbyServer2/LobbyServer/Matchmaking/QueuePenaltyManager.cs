using System;
using System.Collections.Generic;
using System.Linq;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.Matchmaking;

public class QueuePenaltyManager(AccountDao accounts, IGroupRegistry groups, IClientNotifier notifier, TimeProvider time)
    : IQueuePenaltyManager
{
    private static readonly ILog log = LogManager.GetLogger(typeof(QueuePenaltyManager));

    // Shared by tests, so it notifies through ClientNotifier.Ambient, which a ClientNotifierScope reaches
    public static QueuePenaltyManager Instance { get; internal set; } =
        new QueuePenaltyManager(DB.Get().AccountDao, GroupManager.Instance, ClientNotifier.Ambient, TimeProvider.System);

    public enum PardonReason
    {
        EveryoneLeft, // everyone left the match, so it must have broken
        NoResult, // the game ended without a result
        CameBack, // the leaver came back and stayed until the end
        LeftNearEnd, // the match was won right after they left
    }

    // LeftAgain: the player has left the same game again, so the block is re-applied, but it is the same offense
    public record PenaltyReport(long AccountId, Game Game, TimeSpan Duration, int OffenseCount, bool LeftAgain);
    public record PardonReport(long AccountId, Game Game, PardonReason Reason, int OffenseCount);

    // A penalty for leaving a game: the block the player got, and when they last left
    public record GamePenalty(TimeSpan AppliedSpan, DateTime LeftAt);

    public event Action<PenaltyReport> OnPenalty = delegate { };
    public event Action<PardonReport> OnPardon = delegate { };
    public event Action<long> QueueBlockApplied = delegate { };

    // ---- Static forwarders, for callers that are not converted yet: Game, AdminController ----

    public static void IssueQueuePenalties(long accountId, Game game) => Instance.IssueQueuePenaltiesCore(accountId, game);

    public static void OnGameEnded(Game game) => Instance.OnGameEndedCore(game);

    public static bool ClearQueuePenalties(long accountId) => Instance.ClearQueuePenaltiesCore(accountId);

    // ---- Explicit IQueuePenaltyManager implementation of the forwarded methods ----

    void IQueuePenaltyManager.IssueQueuePenalties(long accountId, Game game) => IssueQueuePenaltiesCore(accountId, game);
    void IQueuePenaltyManager.OnGameEnded(Game game) => OnGameEndedCore(game);
    bool IQueuePenaltyManager.ClearQueuePenalties(long accountId) => ClearQueuePenaltiesCore(accountId);

    private DateTime UtcNow => time.GetUtcNow().UtcDateTime;

    private void IssueQueuePenaltiesCore(long accountId, Game game)
    {
        if (!LobbyConfiguration.GetMatchAbandoningPenalty() ||
            game.SkipQueuePenalties ||
            game.GameInfo?.GameConfig is null ||
            game.GameInfo.GameConfig.GameType != GameType.PvP)
        {
            return;
        }

        lock (game)
        {
            // Leaving character select (duplicate freelancer resolution or loadout selection) outside of Draft
            // cancels the match before anyone has started loading, so it only gets a short block that doesn't escalate.
            if (!game.IsDraft && game.GameStatus is GameStatus.FreelancerSelecting or GameStatus.LoadoutSelecting)
            {
                SetQueuePenalty(
                    accountId,
                    GameType.PvP,
                    LobbyConfiguration.GetQueuePenaltyCharacterSelectDuration(),
                    escalate: false);
                return;
            }

            // Otherwise, only leaving a started match is penalized, plus leaving the draft itself in Draft.
            // Dropping while loading is way more likely to be a technical issue than malice.
            bool leftDraft = game.IsDraft && game.GameStatus is >= GameStatus.FreelancerSelecting and <= GameStatus.Launching;
            if (!game.MatchStarted && !leftDraft)
            {
                return;
            }
            // Everyone leaving a running match, suggesting the game has broken rather than been abandoned
            if (game.GameStatus != GameStatus.Stopped
                && game.GetHumanPlayerInfos().All(p => p.ReplacedWithBots))
            {
                PardonQueuePenalties(game, PardonReason.EveryoneLeft);
                return;
            }

            // Once enough players have left, the game has collapsed and further leavers are not to blame
            int alreadyReplacedNum = game.TeamInfo.TeamPlayerInfo.Count(p => p.ReplacedWithBots && p.AccountId != accountId);
            if (alreadyReplacedNum >= LobbyConfiguration.GetQueuePenaltyCollapseThreshold())
            {
                return;
            }
            if (game.GameStatus != GameStatus.Stopped)
            {
                //Left in Draft, punish harder, no leaving Draft cause they dont like the map or the Draft
                TimeSpan baseDuration = game.IsDraft
                    ? LobbyConfiguration.GetQueuePenaltyDraftBaseDuration()
                    : LobbyConfiguration.GetQueuePenaltyPvPBaseDuration();
                PenalizeLeaver(accountId, game, baseDuration);
            }
            else if (game.HasResult && game.StopTime > UtcNow)
            {
                SetQueuePenalty(accountId, GameType.PvP, UtcNow.Subtract(game.StopTime).Add(TimeSpan.FromSeconds(30)), escalate: false);
            }
        }
    }

    // Leaving the same game again re-applies the block, but it's still one offense
    private void PenalizeLeaver(long accountId, Game game, TimeSpan baseDuration)
    {
        bool leftAgain = game.PenalizedPlayers.TryGetValue(accountId, out GamePenalty penalty);
        PenaltyEvaluation? eval = leftAgain
            ? SetQueuePenalty(accountId, GameType.PvP, penalty.AppliedSpan)
            : SetQueuePenalty(accountId, GameType.PvP, baseDuration, escalate: true);
        if (eval is null)
        {
            return;
        }

        game.PenalizedPlayers[accountId] = new GamePenalty(eval.Value.AppliedSpan, UtcNow);
        OnPenalty(new PenaltyReport(accountId, game, eval.Value.AppliedSpan, eval.Value.Count, leftAgain));
    }

    private void OnGameEndedCore(Game game)
    {
        // A canceled match has no result, but whoever caused the cancellation is to blame for that,
        // so only started matches count
        if (!game.MatchStarted)
        {
            return;
        }

        if (!game.HasResult)
        {
            // Leaving a game that ended without a result is not penalized
            PardonQueuePenalties(game, PardonReason.NoResult);
        }
        else
        {
            // Leavers who came back and stayed until the end are forgiven
            PardonQueuePenalties(game, PardonReason.CameBack);
            // and so are those who left right before the match was won (e.g. quit on the end screen,
            // as the game server sends the result a few seconds after the match ends)
            if (game.EndedNaturally)
            {
                PardonQueuePenalties(game, PardonReason.LeftNearEnd);
            }
        }
    }

    // Forgives players penalized for leaving this game: the offense no longer counts towards escalation,
    // and the block is cut down to a few seconds. Each penalty is pardoned at most once.
    public void PardonQueuePenalties(Game game, PardonReason reason)
    {
        lock (game)
        {
            DateTime now = UtcNow;
            TimeSpan lateLeaveWindow = LobbyConfiguration.GetQueuePenaltyLateLeaveWindow();
            List<long> players = game.PenalizedPlayers
                .Where(entry => reason switch
                {
                    PardonReason.CameBack => game.GetPlayerInfo(entry.Key)?.ReplacedWithBots == false,
                    PardonReason.LeftNearEnd => lateLeaveWindow > TimeSpan.Zero
                                                && now - entry.Value.LeftAt <= lateLeaveWindow,
                    _ => true,
                })
                .Select(entry => entry.Key)
                .ToList();

            foreach (long accountId in players)
            {
                game.PenalizedPlayers.Remove(accountId);
                log.Info($"{LobbyServerUtils.GetHandle(accountId)}'s queue penalty for leaving {game.ProcessCode} is pardoned ({reason})");
                TimeSpan duration = TimeSpan.FromSeconds(15);
                PenaltyEvaluation? eval = SetQueuePenalty(accountId, GameType.PvP, duration, capPenalty: true);
                if (eval is null)
                {
                    continue;
                }
                if (eval.Value.BlockChanged)
                {
                    LocalizationArg argDuration = LocalizationArg_TimeSpan.Create(duration);
                    LocalizationPayload msg =
                        LocalizationPayload.Create("QueueDodgerPenaltyAppliedToSelf", "Matchmaking", argDuration);
                    notifier.SendSystemMessage(accountId, msg);
                }
                OnPardon(new PardonReport(accountId, game, reason, eval.Value.Count));
            }
        }
    }

    private bool ClearQueuePenaltiesCore(long accountId)
    {
        bool cleared = accounts.TryUpdate(
            accountId,
            AccountParts.Admin,
            acc =>
            {
                QueuePenalties penalties = acc.AdminComponent.ActiveQueuePenalties?.GetValueOrDefault(GameType.PvP);
                penalties?.ResetQueueDodge();
                return penalties is not null;
            },
            out PersistedAccountData account);
        if (cleared)
        {
            log.Info($"{GameType.PvP} queue penalty cleared for {account.Handle}");
        }
        return account is not null;
    }

    internal readonly struct PenaltyEvaluation(
        bool apply,
        int count,
        DateTime blockTimeout,
        DateTime paroleTimeout,
        TimeSpan appliedSpan,
        bool blockChanged)
    {
        public bool Apply { get; } = apply;
        public int Count { get; } = count;
        public DateTime BlockTimeout { get; } = blockTimeout;
        public DateTime ParoleTimeout { get; } = paroleTimeout;
        public TimeSpan AppliedSpan { get; } = appliedSpan;
        public bool BlockChanged { get; } = blockChanged;
    }

    internal static PenaltyEvaluation EvaluatePenalty(
        QueuePenalties current,
        TimeSpan requestedSpan,
        DateTime now,
        bool overridePenalty,
        bool capPenalty,
        bool escalate,
        double escalationRatio,
        TimeSpan escalationCap,
        TimeSpan paroleWindow)
    {
        int count = current.QueueDodgeCount;
        TimeSpan span = requestedSpan;

        // Repeat-offender escalation: scale the penalty by ratio^(count-1), clamped to the cap.
        // The count decays whenever the parole window has lapsed without a new offense.
        if (escalate)
        {
            if (current.QueueDodgeParoleTimeout != DateTime.MinValue
                && current.QueueDodgeParoleTimeout < now)
            {
                count = 0;
            }
            count += 1;
            double multiplier = Math.Pow(escalationRatio, count - 1);
            span = TimeSpan.FromTicks((long)Math.Min(requestedSpan.Ticks * multiplier, escalationCap.Ticks));
        }

        DateTime newTimeout = now.Add(span);
        DateTime oldTimeout = current.QueueDodgeBlockTimeout;

        // Normal mode moves the timeout only if it raises it; cap mode only if it lowers it;
        // overridePenalty bypasses the direction check.
        bool lowersTimeout = oldTimeout > newTimeout;
        bool moveTimeout = oldTimeout != newTimeout && (capPenalty == lowersTimeout || overridePenalty);

        // An escalating offense is recorded (count + parole) even when it cannot extend the block,
        // otherwise a repeat offense during a longer active block would not count towards the streak.
        // Likewise, a pardon forgives the offense even when the block has already run out.
        if (!moveTimeout && !escalate && !capPenalty)
        {
            return new PenaltyEvaluation(false, current.QueueDodgeCount, oldTimeout, current.QueueDodgeParoleTimeout, span, false);
        }

        int resultCount = current.QueueDodgeCount;
        DateTime resultParole = current.QueueDodgeParoleTimeout;
        if (escalate)
        {
            resultCount = count;
            resultParole = now.Add(paroleWindow);
        }
        else if (capPenalty)
        {
            // A pardon forgives this incident's contribution to the escalation streak,
            // not just the current block (e.g. the player reconnected, or the game collapsed).
            resultCount = Math.Max(0, current.QueueDodgeCount - 1);
        }

        return new PenaltyEvaluation(true, resultCount, moveTimeout ? newTimeout : oldTimeout, resultParole, span, moveTimeout);
    }

    internal static bool IsQueueBlocked(QueuePenalties penalties, DateTime now)
    {
        return penalties is not null
               && penalties.QueueDodgeBlockTimeout > now.Add(TimeSpan.FromSeconds(1));
    }

    // Returns the applied evaluation, or null if nothing was applied
    private PenaltyEvaluation? SetQueuePenalty(
        long accountId,
        GameType gameType,
        TimeSpan timeSpan,
        bool overridePenalty = false,
        bool capPenalty = false,
        bool escalate = false)
    {
        DateTime referenceDateTime = UtcNow;
        PenaltyEvaluation eval = default;
        DateTime oldTimeout = default;
        bool applied = accounts.TryUpdate(
            accountId,
            AccountParts.Admin,
            acc =>
            {
                acc.AdminComponent.ActiveQueuePenalties ??= new Dictionary<GameType, QueuePenalties>();
                QueuePenalties penalties = acc.AdminComponent.ActiveQueuePenalties.GetValueOrDefault(gameType);
                if (penalties is null)
                {
                    penalties = new QueuePenalties();
                    penalties.ResetQueueDodge();
                    acc.AdminComponent.ActiveQueuePenalties[gameType] = penalties;
                }

                eval = EvaluatePenalty(
                    penalties,
                    timeSpan,
                    referenceDateTime,
                    overridePenalty,
                    capPenalty,
                    escalate,
                    LobbyConfiguration.GetQueuePenaltyEscalationRatio(),
                    LobbyConfiguration.GetQueuePenaltyEscalationCap(),
                    LobbyConfiguration.GetQueuePenaltyParoleWindow());
                oldTimeout = penalties.QueueDodgeBlockTimeout;
                penalties.QueueDodgeCount = eval.Count;
                penalties.QueueDodgeParoleTimeout = eval.ParoleTimeout;
                penalties.QueueDodgeBlockTimeout = eval.BlockTimeout;
                return eval.Apply;
            },
            out PersistedAccountData account);
        if (!applied)
        {
            return null;
        }

        bool blockChanged = eval.BlockChanged;
        log.Info($"{gameType} queue penalty for {account.Handle}: "
                 + (blockChanged
                     ? $"{eval.AppliedSpan}"
                     : oldTimeout > referenceDateTime
                         ? $"block unchanged ({oldTimeout.Subtract(referenceDateTime)} remaining)"
                         : "not blocked")
                 + (escalate ? $" (offense #{eval.Count})" : "")
                 + (capPenalty ? $" (pardoned, {eval.Count} offenses left)" : "")
                 + (blockChanged && oldTimeout > referenceDateTime ? $" (was {oldTimeout.Subtract(referenceDateTime)})" : ""));

        if (!capPenalty)
        {
            QueueBlockApplied(accountId);
        }

        return eval;
    }

    public bool IsBlockedFromQueue(long accountId, GameType gameType)
    {
        if (!LobbyConfiguration.GetMatchAbandoningPenalty())
        {
            return false;
        }

        PersistedAccountData account = accounts.GetAccount(accountId);
        return IsQueueBlocked(account?.AdminComponent.ActiveQueuePenalties?.GetValueOrDefault(gameType), UtcNow);
    }

    public LocalizationPayload CheckQueuePenalties(long accountId, GameType selectedGameType, long requestedBy = 0)
    {
        if (!LobbyConfiguration.GetMatchAbandoningPenalty())
        {
            return null;
        }
        if (requestedBy == 0) requestedBy = accountId;

        PersistedAccountData account = accounts.GetAccount(accountId);
        QueuePenalties queuePenalties = account?.AdminComponent.ActiveQueuePenalties?.GetValueOrDefault(selectedGameType);
        DateTime now = UtcNow;
        if (IsQueueBlocked(queuePenalties, now))
        {
            TimeSpan duration = queuePenalties.QueueDodgeBlockTimeout.Subtract(now);
            LocalizationArg argDuration = LocalizationArg_TimeSpan.Create(duration);
            LocalizationPayload failure = accountId == requestedBy
                ? MakeSelfBlockedMessage(argDuration)
                : MakeGroupmateBlockedMessage(accountId, argDuration);
            log.Info($"{account.Handle} cannot join {selectedGameType} queue until {queuePenalties.QueueDodgeBlockTimeout}");
            
            GroupInfo group = groups.GetPlayerGroup(accountId);
            if (group != null)
            {
                foreach (long groupMember in group.Members)
                {
                    if (groupMember == requestedBy) continue;
                    LocalizationPayload localizationPayload = accountId != groupMember
                        ? MakeGroupmateBlockedMessage(account.AccountId, argDuration)
                        : MakeSelfBlockedMessage(argDuration);
                    notifier.SendSystemMessage(groupMember, localizationPayload);
                }
            }
            
            // QueueDodgerPenaltyAppliedToSelf@Matchmaking,Text,0: timespan,,"Because you left the previous game after a match was found, you will not be allowed to queue for {0}."
            // QueueDodgerPenaltyAppliedToGroupmate@Matchmaking,Text,"0: playername, 1: timespan",,{0} left their previous game after a match was found. They cannot re-queue for {1}.
            // QueueDodgePenaltyBlocksQueueEntry@Matchmaking,Text,0: playername,,{0} is currently blocked from queueing because they left a recent game after a match was found.
            // QueueDodgerPenaltyCleared@Matchmaking,Text,0: gametype,,You have been cleared of any penalty for dodging a {0} game.
            // LeftTooManyActiveGamesToQueue@Matchmaking,Text,0: playername,,{0} has left too many games recently to be allowed to queue.
            // AllGroupMembersHaveLeftTooManyActiveGamesToQueue@Matchmaking,Text,,,At least one group member must eliminate their Leaver penalty.
            // CannotQueueUntilTimeout@Ranked,Text,0: datetime,,You cannot queue for this mode until {0} due to queue dodging.
            // CannotQueueMembersPenalized@Ranked,Text,0: members banned,,"You cannot queue for this mode because {0} have been penalized"
            // UnableToQueue@RankMode,Text,,,Unable To Queue

            return failure;
        }

        return null;
    }

    private static LocalizationPayload MakeSelfBlockedMessage(LocalizationArg argDuration)
    {
        return LocalizationPayload.Create(
            "QueueDodgerPenaltyAppliedToSelf",
            "Matchmaking",
            argDuration);
    }

    public LocalizationPayload MakeGroupmateBlockedMessage(long accountId, LocalizationArg argDuration)
    {
        return LocalizationPayload.Create(
            "QueueDodgerPenaltyAppliedToGroupmate",
            "Matchmaking",
            LocalizationArg_Handle.Create(LobbyServerUtils.GetHandle(accountId)),
            argDuration);
    }
}