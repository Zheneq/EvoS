using System;
using System.Threading;
using CentralServer.LobbyServer.Friend;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.BridgeServer;

// Cancels a match, before or after it has begun: because of a player (the dodger), or of a failure of the lobby or the
// game server. Whatever fails on the way is logged, and the match still ends.
public class MatchCancellation(
    ICancellationHost game,
    FinalizationPolicy policy,
    ISessionRegistry sessions,
    IQueuePenaltyManager penalties,
    QueuePriorityCompensation priorityCompensation,
    IGameReports reports)
{
    private static readonly ILog log = LogManager.GetLogger(typeof(MatchCancellation));

    private readonly CancellationTokenSource _cancellation = new();
    private bool _cancelled; // Interlocked

    public bool IsCancelled => Volatile.Read(ref _cancelled);

    // Cancelled right after IsCancelled is set
    public CancellationToken Token => _cancellation.Token;

    // Cancels the match if the game server or a player is gone
    public bool CheckParticipantsConnected()
    {
        if (!game.IsServerConnected())
        {
            Cancel();
            return false;
        }

        foreach (LobbyServerPlayerInfo player in game.TeamInfo.TeamPlayerInfo)
        {
            if (player.IsAIControlled || player.TeamId != Team.TeamA && player.TeamId != Team.TeamB)
            {
                continue;
            }
            IClientConnection client = sessions.GetClientConnection(player.AccountId);
            if (client == null || !client.IsConnected || !game.IsPlaying(client))
            {
                log.Info($"Player {player.Handle}/{player.AccountId} who was to participate in game {game.GameInfo.Name} has disconnected");
                Cancel(player.Handle, player.AccountId);
                return false;
            }
        }

        return true;
    }

    public void Cancel(string dodgerHandle = null, long? dodgerAccountId = null)
    {
        // Once cancelled, every player has left the game, so any later connectivity check would cancel it again,
        // blaming whoever it happens to check first
        if (Interlocked.Exchange(ref _cancelled, true))
        {
            return;
        }

        // Whatever waits on the match, e.g. a draft sub-phase, stops waiting.
        // Asynchronously, so that it does not carry on on this thread before the match is cleaned up.
        _ = _cancellation.CancelAsync();

        Step("dismiss the players", () =>
        {
            foreach (IClientConnection client in game.GetClients())
            {
                Step("tell a player why", () => client.SendSystemMessage(GetReason(dodgerHandle)));
                Step("take a player out", () => TakeOut(client));
            }
        });

        if (dodgerHandle != null)
        {
            // Fallback for callers that only know the handle; the dodger has usually already dropped
            // their session by now, so an online lookup alone would come back null.
            dodgerAccountId ??= sessions.GetOnlinePlayerByHandleOrUsername(dodgerHandle);
            if (policy.ReportDodges && !game.SkipQueuePenalties)
            {
                Step("report the dodge", () => ReportDodge(dodgerHandle));
            }
        }
        if (dodgerAccountId.HasValue)
        {
            Step("penalize the dodger", () => penalties.IssueQueuePenalties(dodgerAccountId.Value, game));
        }
        Step("give the players their queue priority back", () => priorityCompensation.Grant(dodgerAccountId));
        Step("update the players' friends", game.UpdateFriendStatuses);

        game.EndCancelled();
    }

    private static LocalizationPayload GetReason(string dodgerHandle) => dodgerHandle != null
        ? LocalizationPayload.Create("PlayerDisconnected", "Disconnect", LocalizationArg_Handle.Create(dodgerHandle))
        : LocalizationPayload.Create("FailedStartGameServer", "Frontend");

    private void TakeOut(IClientConnection client)
    {
        // Players who have already left (and maybe joined another game) must not be unassigned again
        if (game.TakeOut(client))
        {
            client.Send(new GameAssignmentNotification
            {
                GameInfo = null,
                GameResult = GameResult.NoResult,
                Reconnection = false
            });
        }
    }

    private void ReportDodge(string dodgerHandle)
    {
        long? accountId = sessions.GetOnlinePlayerByHandleOrUsername(dodgerHandle);
        string status = accountId.HasValue
            ? FriendManager.GetStatusString(sessions.GetClientConnection(accountId.Value))
            : "unknown";
        reports.ReportDodge($"Game {game.ProcessCode} was cancelled because of {dodgerHandle} (status: {status})");
    }

    private void Step(string what, Action step)
    {
        try
        {
            step();
        }
        catch (Exception e)
        {
            log.Error($"Cancelled game {game.ProcessCode}: failed to {what}", e);
        }
    }
}
