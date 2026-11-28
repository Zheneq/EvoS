using System;
using CentralServer.BridgeServer;

namespace CentralServer.LobbyServer.Matchmaking;

public interface IQueuePenaltyManager
{
    event Action<QueuePenaltyManager.PenaltyReport> OnPenalty;
    event Action<QueuePenaltyManager.PardonReport> OnPardon;

    /// <summary>
    /// The account got a queue block (a new one, or an existing one extended or re-applied), so it must not stay
    /// in the queue. Not raised for a pardon. May be raised under the game's lock.
    /// </summary>
    event Action<long> QueueBlockApplied;

    void IssueQueuePenalties(long accountId, Game game);
    void OnGameEnded(Game game);
    void PardonQueuePenalties(Game game, QueuePenaltyManager.PardonReason reason);
    bool ClearQueuePenalties(long accountId);

    /// <summary>
    /// Whether the account has a queue block for the game type now. Unlike <see cref="CheckQueuePenalties"/>, tells
    /// no one.
    /// </summary>
    bool IsBlockedFromQueue(long accountId, GameType gameType);

    LocalizationPayload CheckQueuePenalties(long accountId, GameType selectedGameType, long requestedBy = 0);
    LocalizationPayload MakeGroupmateBlockedMessage(long accountId, LocalizationArg argDuration);
}
