using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Stats;
using CentralServer.LobbyServer.TrustWar;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.Matchmaking
{
    /// <summary>
    /// Manages the matchmaking process. it contains queues where all the player are assigned and when there are enough
    /// players launches a new game
    /// </summary>
    public class MatchmakingManager : IMatchmakingManager, IQueueHost
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(MatchmakingManager));
        private readonly object _queueUpdateRunning = new object();
        private bool _enabled = true;
        private Dictionary<GameType, MatchmakingQueue> _queues;
        private readonly ISessionRegistry _sessions;
        private readonly IGroupRegistry _groups;
        private readonly IQueuePenaltyManager _penalties;
        private readonly GameTypeAvailabilityManager _availability;
        private readonly IGameFactory _gameFactory;
        private readonly IClientNotifier _notifier;
        private readonly AccountDao _accounts;

        public MatchmakingManager(
            ISessionRegistry sessions,
            IGroupRegistry groups,
            IQueuePenaltyManager penalties,
            GameTypeAvailabilityManager availability,
            SubTypeCatalog subTypes,
            IQueuePriorityManager priority,
            IGameFactory gameFactory,
            IServerPool servers,
            IClientNotifier notifier,
            AccountDao accounts,
            MatchHistoryDao matchHistory,
            TimeProvider time)
        {
            _sessions = sessions;
            _groups = groups;
            _penalties = penalties;
            _availability = availability;
            _gameFactory = gameFactory;
            _notifier = notifier;
            _accounts = accounts;
            _queues = new Dictionary<GameType, MatchmakingQueue>
            {
                { GameType.Coop, CreateQueue(GameType.Coop, false) },
                { GameType.PvP, CreateQueue(GameType.PvP, true) },
                // { GameType.Ranked, CreateQueue(GameType.Ranked) },
                // { GameType.Custom, CreateQueue(GameType.Custom) }
            };
            groups.OnMembersChanged += UnqueueChangedGroup;
            groups.OnGameTypeChanged += UnqueueGroupWithNewGameType;
            penalties.QueueBlockApplied += UnqueueBlockedPlayer;
            availability.GamesBlocked += UnqueueBlockedPlayer;
            subTypes.Changed += UnqueueGroupsOfChangedSubTypes;

            MatchmakingQueue CreateQueue(GameType gameType, bool isRanked) =>
                new(gameType, isRanked, subTypes, this, groups, servers, priority, notifier, accounts, matchHistory, time);
        }

        // Shared by tests, so it notifies through ClientNotifier.Ambient, which a ClientNotifierScope reaches.
        // The block manager is its own, with no blocks; the server binds Instance to the container's manager, which
        // shares the container's (LobbyServices.BindStaticInstances).
        public static MatchmakingManager Instance { get; internal set; } =
            CreateInstance(DB.Get().AccountDao, DB.Get().MatchHistoryDao, DB.Get().MiscDao);

        // One sub type catalog for the queues and the block manager
        private static MatchmakingManager CreateInstance(
            AccountDao accounts,
            MatchHistoryDao matchHistory,
            MiscDao misc)
        {
            SubTypeCatalog subTypes = new(new ConfigFiles(), watch: false);
            GameReports reports = new(
                new TrustWarManager(accounts, misc, SessionManager.Instance, ClientNotifier.Ambient),
                new StatsApi(accounts, TimeProvider.System));
            return new MatchmakingManager(
                SessionManager.Instance,
                GroupManager.Instance,
                QueuePenaltyManager.Instance,
                new GameTypeAvailabilityManager(ClientNotifier.Ambient, subTypes),
                subTypes,
                QueuePriorityManager.Instance,
                new GameFactory(
                    ServerManager.Instance,
                    SessionManager.Instance,
                    ClientNotifier.Ambient,
                    GameManager.Instance,
                    QueuePenaltyManager.Instance,
                    QueuePriorityManager.Instance,
                    accounts,
                    matchHistory,
                    reports,
                    TimeProvider.System),
                ServerManager.Instance,
                ClientNotifier.Ambient,
                accounts,
                matchHistory,
                TimeProvider.System);
        }

        MatchmakingQueue IMatchmakingManager.GetQueue(GameType gameType) => GetQueueCore(gameType);
        public bool Enabled
        {
            get => _enabled;
            set
            {
                if (_enabled != value)
                {
                    log.Info($"Matchmaking queue is {(value ? "enabled" : "disabled")}");
                }
                _enabled = value;
            }
        }
        bool IQueueHost.IsBlockedFromMatch(long accountId, GameType gameType) => IsBlockedFromMatch(accountId, gameType);

        // Blocked from games, or a queue block for the game type; tells no one
        private bool IsBlockedFromMatch(long accountId, GameType gameType)
            => _availability.GetBlockReason(accountId, DisableFlags.Games) is not null
               || _penalties.IsBlockedFromQueue(accountId, gameType);


        // --- Instance methods ---

        public List<MatchmakingQueue> GetQueues() => _queues.Values.ToList();

        // null for game types that aren't queued, e.g. Practice
        private MatchmakingQueue GetQueueCore(GameType gameType) => _queues.GetValueOrDefault(gameType);

        /// <summary>
        /// Updates all the queues
        /// </summary>
        public void Update()
        {
            lock (_queueUpdateRunning)
            {
                foreach (var queue in _queues.Values)
                {
                    UpdateQueue(queue);
                }
            }
        }

        // One queue failing must not stop matchmaking in the others
        private static void UpdateQueue(MatchmakingQueue queue)
        {
            try
            {
                queue.Update();
            }
            catch (Exception e)
            {
                log.Error($"Failed to update {queue.GameType} queue", e);
            }
        }

        /// <inheritdoc cref="IMatchmakingManager.AddGroupToQueue"/>
        public bool AddGroupToQueue(GroupInfo group)
        {
            GameType gameType = group.SelectedGameType;
            // Queueable game types include some the server has no queue for, e.g. Ranked
            if (!_queues.TryGetValue(gameType, out MatchmakingQueue queue))
            {
                log.Warn($"Group {group.GroupId} attempted to queue for {gameType}, which has no queue");
                _notifier.BroadcastRefreshGroup(group.Leader, true);
                return false;
            }

            // Penalties and blocks are also checked in HandleJoinMatchmakingQueueRequest for a proper response payload,
            // but this is the only choke point for every path into the queue (e.g. group ready-up, where a member's
            // ready state can predate their block).
            if (RefuseBlockedGroup(group, gameType))
            {
                return false;
            }

            // Add player to the queue
            LobbyMatchmakingQueueInfo info = queue.AddGroup(group.GroupId, out bool added);

            // A block or a queue block stored after the checks above may have had its unqueue (GamesBlocked,
            // QueueBlockApplied) run before the add, finding nothing to take out. It is stored before its unqueue
            // runs, so it is found now. The group leaves the queue as it would have on the unqueue, and is refused
            // as by the checks above. Any queue priority it requeued with is used up by then
            // (MatchmakingQueue.AddGroup), which is accepted: a credit lasts minutes, and the blocked player cannot
            // queue anyway.
            if (added && group.Members.Any(member => IsBlockedFromMatch(member, gameType)))
            {
                log.Info($"A member of group {group.GroupId} was blocked while it joined the {gameType} queue");
                queue.RemoveGroup(group.GroupId);
                // The block can be gone again by now: no one is told why then, but no one waits ready either.
                // But if it is not, RefuseBlockedGroup notifies everyone itself.
                if (!RefuseBlockedGroup(group, gameType))
                {
                    _notifier.BroadcastRefreshGroup(group.Leader, true);
                }
                return false;
            }

            if (added)
            {
                // The players the group was queued with, who will be told when it leaves the queue (NotifyGroupLeftQueue).
                // None if it has left it again already.
                IReadOnlyList<long> queuedMembers = queue.GetQueuedMembers(group.GroupId);

                // Send 'Assigned to queue notification' to the players
                var assignment = new MatchmakingQueueAssignmentNotification { MatchmakingQueueInfo = info };
                foreach (long member in queuedMembers)
                {
                    _notifier.Send(member, assignment);
                }

                foreach (long member in queuedMembers)
                {
                    _notifier.MarkFriendListForUpdate(member);
                    _notifier.Send(member, new MatchmakingQueueToPlayersNotification
                    {
                        AccountId = member,
                        MessageToSend = MatchmakingQueueToPlayersNotification.MatchmakingQueueMessage.QueueConfirmed,
                        GameType = gameType,
                        SubTypeMask = _groups.GetGroupSubTypeMask(group)
                    });
                }
            }
            else
            {
                // Queued already. The ready reset takes the group out of the queue (UpdateGroupReadyState), which tells
                // its players it left, so they are not told here: told twice, the stock client fails on the second.
                _notifier.BroadcastRefreshGroup(group.Leader, true);
                foreach (long member in group.Members)
                {
                    _notifier.MarkFriendListForUpdate(member);
                }
            }

            return added;
        }

        // Whether a member has a queue penalty or is blocked from games. If so, tells the leader why and resets the
        // group's ready state, so that its members do not wait ready for a queue they are not in.
        private bool RefuseBlockedGroup(GroupInfo group, GameType gameType)
        {
            foreach (long member in group.Members)
            {
                LocalizationPayload penalty = _penalties.CheckQueuePenalties(member, gameType, group.Leader);
                if (penalty is not null)
                {
                    _notifier.SendSystemMessage(group.Leader, penalty);
                    _notifier.BroadcastRefreshGroup(group.Leader, true);
                    return true;
                }
            }
            foreach (long member in group.Members)
            {
                string blockReason = _availability.GetBlockReason(member, DisableFlags.Games);
                if (blockReason is not null)
                {
                    string blocked = member == group.Leader ? "You" : _accounts.GetAccount(member)?.Handle ?? "A group member";
                    _notifier.SendSystemMessage(group.Leader, $"{blocked} cannot join queue due to {blockReason}.");
                    _notifier.BroadcastRefreshGroup(group.Leader, true);
                    return true;
                }
            }
            return false;
        }

        public bool RemoveGroupFromQueue(GroupInfo group, bool suppressWarnings = false)
        {
            bool removed = false;
            foreach (MatchmakingQueue queue in _queues.Values)
            {
                if (queue.RemoveGroup(group.GroupId))
                {
                    removed = true;
                }
            }
            if (!removed && !suppressWarnings)
            {
                log.Warn($"Attempted to remove group {group.GroupId} by {group.Leader} from the queue but failed");
            }
            if (removed)
            {
                foreach (long member in group.Members)
                {
                    _notifier.MarkFriendListForUpdate(member);
                }
            }
            return removed;
        }

        public bool IsQueued(GroupInfo group)
        {
            if (group == null)
            {
                return false;
            }
            foreach (MatchmakingQueue queue in _queues.Values)
            {
                if (queue.IsQueued(group.GroupId))
                {
                    return true;
                }
            }
            return false;
        }

        public async Task StartGameAsync(
            List<MatchPlayerData> teamA,
            List<MatchPlayerData> teamB,
            GameType gameType,
            List<GameSubType> gameSubTypes,
            SubTypeSnapshot subTypeSnapshot,
            int subTypeIndex,
            Dictionary<long, DateTime> queueEntryTimes = null,
            MatchParameters parameters = null)
        {
            log.Info($"Starting {gameType} game...");
            PvpGame game = CreateGame();
            if (game == null)
            {
                log.Info($"Failed to create {gameType} game");
                return;
            }
            await game.StartGameAsync(
                teamA, teamB, gameType, gameSubTypes, subTypeSnapshot, subTypeIndex, queueEntryTimes, parameters);
        }

        /// <inheritdoc cref="IMatchmakingManager.StartGame"/>
        public PvpGame StartGame(
            List<MatchPlayerData> teamA,
            List<MatchPlayerData> teamB,
            GameType gameType,
            List<GameSubType> gameSubTypes,
            SubTypeSnapshot subTypeSnapshot,
            int subTypeIndex,
            MatchParameters parameters)
        {
            log.Info($"Starting {gameType} game...");
            PvpGame game = CreateGame();
            if (game == null)
            {
                log.Info($"Failed to create {gameType} game");
                return null;
            }
            // Returns at the flow's first wait; the task does not fault (Game.RunStartFlow)
            _ = game.StartGameAsync(teamA, teamB, gameType, gameSubTypes, subTypeSnapshot, subTypeIndex, null, parameters);
            return game;
        }

        Task IQueueHost.StartGameAsync(
            List<MatchPlayerData> teamA,
            List<MatchPlayerData> teamB,
            GameType gameType,
            List<GameSubType> gameSubTypes,
            SubTypeSnapshot subTypeSnapshot,
            int subTypeIndex,
            Dictionary<long, DateTime> queueEntryTimes)
        {
            return StartGameAsync(teamA, teamB, gameType, gameSubTypes, subTypeSnapshot, subTypeIndex, queueEntryTimes, null);
        }

        private PvpGame CreateGame()
        {
            PvpGame game = _gameFactory.CreatePvpGame();
            if (game is not null)
            {
                // Before anyone else gets the game, so that Elo is updated when their handlers run
                game.OnGameFinished += UpdateElo;
            }
            return game;
        }

        internal void UpdateElo(Game game)
        {
            if (game.SkipEloUpdate || game.GameSummary is null)
            {
                return;
            }
            if (_queues.TryGetValue(game.GameInfo.GameConfig.GameType, out MatchmakingQueue queue))
            {
                queue.OnGameEnded(
                    game.GameInfo, game.GameSummary, game.GameSubType, game.Players.ToList(), game.SubTypeSnapshot);
            }
        }

        // A change of a game type's sub types that moves or removes some changes what the bits of a mask mean (on the
        // catalog's thread). The groups queued with such a bit leave the queue, and their members are told why; their
        // masks are not translated, as the client keeps its own bits for a solo player or a group's leader. The other
        // groups stay queued. Every online player gets the new sub types (QueueStatusUpdates).
        private void UnqueueGroupsOfChangedSubTypes(SubTypeChange change)
        {
            ushort changedBits = change.ChangedBits;
            if (changedBits == 0 || !_queues.TryGetValue(change.GameType, out MatchmakingQueue queue))
            {
                return;
            }

            foreach (long groupId in queue.GetRawQueuedGroups().ToList())
            {
                GroupInfo group = _groups.GetGroup(groupId);
                if (group is null || (group.SubTypeMask & changedBits) == 0 || !RemoveGroupFromQueue(group, true))
                {
                    continue;
                }

                log.Info($"Group {groupId} left the {change.GameType} queue: the sub types it was queued for changed");
                foreach (long member in group.Members)
                {
                    _notifier.SendSystemMessage(member,
                        $"The {change.GameType} game modes have changed. Check your selection and join the queue again.");
                }
            }
        }

        // Whatever the group was queued for no longer applies: it leaves the queue,
        // and its sub types are filtered again for its new members or leader
        private void UnqueueChangedGroup(GroupInfo groupInfo)
        {
            RemoveGroupFromQueue(groupInfo, true);
            if (!groupInfo.IsEmpty())
            {
                UpdateSelectedSubTypes(groupInfo);
            }
        }

        // As above, for the new game type. The group registry tells the members once this returns, resetting their
        // ready state, so the new sub types go out with that update rather than in one of their own.
        private void UnqueueGroupWithNewGameType(GroupInfo groupInfo)
        {
            RemoveGroupFromQueue(groupInfo, true);
            UpdateSelectedSubTypes(groupInfo, resetReadyStateIfUpdated: false);
        }

        // A player with a queue penalty block, or blocked from games, cannot stay in the queue, and neither can their group
        private void UnqueueBlockedPlayer(long accountId)
        {
            GroupInfo groupInfo = _groups.GetPlayerGroup(accountId);
            if (groupInfo is not null)
            {
                RemoveGroupFromQueue(groupInfo, true);
            }
        }

        void IQueueHost.OnGroupLeftQueue(long groupId, IReadOnlyList<long> queuedMembers) =>
            NotifyGroupLeftQueue(groupId, queuedMembers);

        // The players the group was queued with are told it left, not its members now. A change of members takes the
        // group out of the queue after the change: a player who left (or was kicked, or joined another group) is told
        // too, as nothing else would clear their client's queue state, which locks their game mode selection until it
        // is cleared. A player who joined is not, as they were never told it was queued: the stock client fails on that.
        // Looks the group up again: it is gone if it left the queue because its last member left it.
        private void NotifyGroupLeftQueue(long groupId, IReadOnlyList<long> queuedMembers)
        {
            GroupInfo groupInfo = _groups.GetGroup(groupId);
            if (groupInfo is not null)
            {
                UpdateSelectedSubTypes(groupInfo, false);
            }

            var leftQueue = new MatchmakingQueueAssignmentNotification { MatchmakingQueueInfo = null };
            foreach (long member in queuedMembers)
            {
                _notifier.Send(member, leftQueue);
            }

            if (groupInfo is null)
            {
                log.Info($"Group {groupId} left the queue but does not exist");
                return;
            }
            _notifier.BroadcastRefreshGroup(groupInfo.Leader, false);
        }

        public void UpdateSelectedSubTypes(GroupInfo groupInfo, bool resetReadyStateIfUpdated = true)
        {
            if (_sessions.GetClientConnection(groupInfo.Leader) is null)
            {
                log.Error($"UpdateSelectedSubTypes for group {groupInfo.GroupId} with missing leader {groupInfo.Leader}");
                return;
            }

            // Game types that aren't queued (e.g. Practice) have nothing to filter the selected sub types against
            GameType gameType = groupInfo.SelectedGameType;
            MatchmakingQueue queue = GetQueueCore(gameType);
            ushort requestedMask = _groups.GetRequestedSubTypeMask(groupInfo.Leader, gameType);
            ushort newMask = queue?.FilterSubTypeMask(groupInfo, requestedMask) ?? requestedMask;

            ushort oldMask = groupInfo.SubTypeMask;
            if (oldMask != newMask)
            {
                groupInfo.SubTypeMask = newMask;
                if (resetReadyStateIfUpdated)
                {
                    log.Info($"UpdateSelectedSubTypes resetting group {groupInfo.GroupId} ready state "
                             + $"(was {queue?.DebugFormatSubTypeMask(oldMask) ?? oldMask.ToString()}, "
                             + $"now {queue?.DebugFormatSubTypeMask(newMask) ?? newMask.ToString()})");
                    _notifier.BroadcastRefreshGroup(groupInfo.Leader, true);
                }
            }
        }

        public void UpdateSelectedSubTypesForAccount(long accountId)
        {
            GroupInfo groupInfo = _groups.GetPlayerGroup(accountId);
            if (groupInfo is not null)
            {
                UpdateSelectedSubTypes(groupInfo);
            }
        }

        // Called before each scrape, see LobbyMetrics
        internal void CollectMetrics()
        {
            foreach (MatchmakingQueue queue in _queues.Values)
            {
                queue.CollectMetrics();
            }
        }
    }
}
