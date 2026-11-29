using System;
using System.Linq;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.Matchmaking;

public class MatchmakingModule : ILobbyModule
{
    private static readonly ILog log = LogManager.GetLogger(typeof(MatchmakingModule));
    private readonly IClientConnection _conn;
    private readonly ISessionRegistry _sessionRegistry;
    private readonly IGroupRegistry _groupRegistry;
    private readonly IMatchmakingManager _matchmakingManager;
    private readonly IQueuePenaltyManager _queuePenalties;
    private readonly GameTypeAvailabilityManager _availability;

    public BotDifficulty AllyDifficulty { get; set; }
    public BotDifficulty EnemyDifficulty { get; set; }

    public MatchmakingModule(
        IClientConnection conn,
        ISessionRegistry sessionRegistry,
        IGroupRegistry groupRegistry,
        IMatchmakingManager matchmakingManager,
        IQueuePenaltyManager queuePenalties,
        GameTypeAvailabilityManager availability)
    {
        _conn = conn;
        _sessionRegistry = sessionRegistry;
        _groupRegistry = groupRegistry;
        _matchmakingManager = matchmakingManager;
        _queuePenalties = queuePenalties;
        _availability = availability;
    }

    public void Register(IHandlerRegistry registry)
    {
        registry.Register<JoinMatchmakingQueueRequest>(HandleJoinMatchmakingQueueRequest);
        registry.Register<LeaveMatchmakingQueueRequest>(HandleLeaveMatchmakingQueueRequest);
        registry.Register<SetGameSubTypeRequest>(HandleSetGameSubTypeRequest);
    }

    private void HandleJoinMatchmakingQueueRequest(JoinMatchmakingQueueRequest request)
    {
        try
        {
            GroupInfo group = _groupRegistry.GetPlayerGroup(_conn.AccountId);
            if (!group.IsLeader(_conn.AccountId))
            {
                log.Warn($"{_conn.UserName} attempted to join {request.GameType} queue " +
                         $"while not being the leader of their group");
                _conn.Send(new JoinMatchmakingQueueResponse { Success = false, ResponseId = request.RequestId });
                return;
            }

            // Queueable game types include some the server has no queue for, e.g. Ranked
            if (_matchmakingManager.GetQueue(request.GameType) is null)
            {
                log.Warn($"{_conn.UserName} attempted to join {request.GameType} queue, which does not exist");
                _conn.Send(new JoinMatchmakingQueueResponse { Success = false, ResponseId = request.RequestId });
                return;
            }

            foreach (long groupMember in group.Members)
            {
                LocalizationPayload failure = _queuePenalties.CheckQueuePenalties(groupMember, request.GameType, _conn.AccountId);
                if (failure is not null)
                {
                    _conn.Send(new JoinMatchmakingQueueResponse { Success = false, ResponseId = request.RequestId, LocalizedFailure = failure });
                    return;
                }
            }

            foreach (long groupMember in group.Members)
            {
                string queueDisableReason = _availability.GetBlockReason(groupMember, DisableFlags.Games);
                if (queueDisableReason is not null)
                {
                    _conn.Send(new JoinMatchmakingQueueResponse
                    {
                        ResponseId = request.RequestId,
                        LocalizedFailure = GameTypeAvailabilityManager.LocalizedFailure,
                        Success = false
                    });
                    string blocked = groupMember == _conn.AccountId ? "You" : LobbyServerUtils.GetHandle(groupMember);
                    _conn.SendSystemMessage($"{blocked} cannot join queue due to {queueDisableReason}.");
                    return;
                }
            }

            // The stock client sends the game type it shows, which is the group's, but nothing makes another client do
            // so. The group takes it, so that it waits in the queue of its own game type with sub types filtered for that.
            if (!_groupRegistry.SetGameType(_conn.AccountId, request.GameType))
            {
                log.Warn($"{_conn.UserName} attempted to join {request.GameType} queue " +
                         $"while no longer being the leader of their group");
                _conn.Send(new JoinMatchmakingQueueResponse { Success = false, ResponseId = request.RequestId });
                return;
            }

            _groupRegistry.SetReady(_conn.AccountId, true);
            // The add can still be refused: a member blocked or penalized since the checks above (the leader is told
            // why in chat), or a group queued already. A client told it succeeded would believe it is queued.
            bool queued = _matchmakingManager.AddGroupToQueue(group);
            _conn.Send(new JoinMatchmakingQueueResponse { Success = queued, ResponseId = request.RequestId });
        }
        catch (Exception e)
        {
            _conn.Send(new JoinMatchmakingQueueResponse
            {
                Success = false,
                ResponseId = request.RequestId,
                LocalizedFailure = LocalizationPayload.Create("ServerError@Global")
            });
            log.Error("Failed to process join queue request", e);
        }
    }

    private void HandleLeaveMatchmakingQueueRequest(LeaveMatchmakingQueueRequest request)
    {
        try
        {
            GroupInfo group = _groupRegistry.GetPlayerGroup(_conn.AccountId);
            if (!group.IsLeader(_conn.AccountId))
            {
                log.Warn($"{_conn.UserName} attempted to leave queue " +
                         $"while not being the leader of their group");
                _conn.Send(new LeaveMatchmakingQueueResponse { Success = false, ResponseId = request.RequestId });
                return;
            }

            _conn.Send(new LeaveMatchmakingQueueResponse { Success = true, ResponseId = request.RequestId });
            _groupRegistry.SetReady(_conn.AccountId, false);
            _matchmakingManager.RemoveGroupFromQueue(group);
        }
        catch (Exception e)
        {
            _conn.Send(new LeaveMatchmakingQueueResponse { Success = false, ResponseId = request.RequestId });
            log.Error("Failed to process leave queue request", e);
        }
    }

    private void HandleSetGameSubTypeRequest(SetGameSubTypeRequest request)
    {
        // The selection is for the game type the client displays. When the player switches game types, it comes
        // before the game type update (PlayerInfoUpdateRequest), which then applies it (OnGameTypeChanged).
        // A client that has not received its group yet displays None.
        GameType gameType = request.gameType != GameType.None
            ? request.gameType
            : _groupRegistry.GetPlayerGroup(_conn.AccountId)?.SelectedGameType ?? GameType.None;
        _groupRegistry.SetRequestedSubTypeMask(_conn.AccountId, gameType, request.SubTypeMask);
        _conn.Send(new SetGameSubTypeResponse { ResponseId = request.RequestId }); // we need to confirm success before sending a group update
        _matchmakingManager.UpdateSelectedSubTypesForAccount(_conn.AccountId);
    }

    public void SetGameType(GameType gameType)
    {
        _groupRegistry.SetGameType(_conn.AccountId, gameType);
    }

    public void SetAllyDifficulty(BotDifficulty difficulty)
    {
        AllyDifficulty = difficulty;
    }

    public void SetEnemyDifficulty(BotDifficulty difficulty)
    {
        EnemyDifficulty = difficulty;
    }

    public void SetContextualReadyState(ContextualReadyState contextualReadyState)
    {
        log.Info($"SetContextualReadyState {contextualReadyState.ReadyState} {contextualReadyState.GameProcessCode}");

        GroupInfo group = _groupRegistry.GetPlayerGroup(_conn.AccountId);
        LocalizationPayload failure = _queuePenalties.CheckQueuePenalties(
            _conn.AccountId, group?.SelectedGameType ?? GameType.None);
        if (failure is not null)
        {
            ResetReadyState();
            _conn.SendSystemMessage(failure);
            return;
        }

        // Readying up outside a game queues the group once every member is ready (UpdateGroupReadyState)
        if (contextualReadyState.ReadyState == ReadyState.Ready && _conn.CurrentGame == null)
        {
            string disableReason = _availability.GetBlockReason(_conn.AccountId, DisableFlags.Games);
            if (disableReason is not null)
            {
                ResetReadyState();
                _conn.SendSystemMessage($"You cannot ready up due to {disableReason}.");
                return;
            }
        }

        _groupRegistry.SetReady(_conn.AccountId, contextualReadyState.ReadyState == ReadyState.Ready);  // TODO can be Accepted and others
        if (group == null)
        {
            log.Error($"{LobbyServerUtils.GetHandle(_conn.AccountId)} is not in a group when setting contextual ready state");
            return;
        }
        if (_conn.CurrentGame != null)
        {
            if (_conn.CurrentGame.ProcessCode != contextualReadyState.GameProcessCode)
            {
                log.Error($"Received ready state {contextualReadyState.ReadyState} " +
                          $"from {LobbyServerUtils.GetHandle(_conn.AccountId)} " +
                          $"for game {contextualReadyState.GameProcessCode} " +
                          $"while they are in game {_conn.CurrentGame.ProcessCode}");
                return;
            }

            if (contextualReadyState.ReadyState == ReadyState.Ready) // TODO can be Accepted and others
            {
                _conn.CurrentGame.SetPlayerReady(_conn.AccountId);
            }
            else
            {
                _conn.CurrentGame.SetPlayerUnReady(_conn.AccountId);
            }
        }
        else
        {
            UpdateGroupReadyState();
            _conn.BroadcastRefreshGroup();
        }
    }

    public void ResetReadyState()
    {
        _groupRegistry.SetReady(_conn.AccountId, false);
        UpdateGroupReadyState();
    }

    public void UpdateGroupReadyState()
    {
        GroupInfo group = _groupRegistry.GetPlayerGroup(_conn.AccountId);
        if (group == null)
        {
            log.Error($"Attempted to update group ready state of {_conn.AccountId} who is not in a group");
            return;
        }
        bool allAreReady = group.Members.All(group.IsReady);
        bool isGroupQueued = _matchmakingManager.IsQueued(group);

        if (allAreReady && !isGroupQueued)
        {
            if (_sessionRegistry.GetClientConnection(group.Leader) == null)
            {
                log.Error($"Attempted to update group {group.GroupId} ready state with not connected leader {group.Leader}");
                return;
            }
            GameType gameType = group.SelectedGameType;
            if (!gameType.IsQueueable())
            {
                // e.g. Practice: the client sends a CreateGameRequest once its ready state is acknowledged
                return;
            }
            _matchmakingManager.AddGroupToQueue(group);
        }
        else if (!allAreReady && isGroupQueued)
        {
            _matchmakingManager.RemoveGroupFromQueue(group, true);
        }
    }
}
