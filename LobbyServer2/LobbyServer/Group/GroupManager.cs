using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;
using log4net;

namespace CentralServer.LobbyServer.Group
{
    public class GroupManager : IGroupRegistry
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(GroupManager));

        // Shared by tests, so it notifies through ClientNotifier.Ambient, which a ClientNotifierScope reaches
        public static GroupManager Instance { get; internal set; } =
            new GroupManager(SessionManager.Instance, ClientNotifier.Ambient, DB.Get().AccountDao, TimeProvider.System);

        private readonly ISessionRegistry _sessions;
        private readonly IClientNotifier _notifier;
        private readonly AccountDao _accounts;
        private readonly TimeProvider _time;

        // Written only under the lock, but GetGroup and GetGroups read it without the lock, from any thread
        private readonly ConcurrentDictionary<long, GroupInfo> ActiveGroups = new();
        private readonly Dictionary<long, long> PlayerToGroup = new();
        private readonly Dictionary<long, GroupRequestInfo> GroupRequests = new();
        // Per player, per game type, see IGroupRegistry.GetRequestedSubTypeMask. Kept until the session ends.
        private readonly Dictionary<long, Dictionary<GameType, ushort>> RequestedSubTypeMasks = new();

        private long _lastGroupId = -1;
        private long _lastGroupRequestId = -1;
        private readonly object _lock = new object();

        public event Action<GroupInfo> OnMembersChanged;
        public event Action<GroupInfo> OnGameTypeChanged;

        public GroupManager(ISessionRegistry sessions, IClientNotifier notifier, AccountDao accounts, TimeProvider time)
        {
            _sessions = sessions;
            _notifier = notifier;
            _accounts = accounts;
            _time = time;
            sessions.OnSessionStarting += CreateSessionGroup;
            sessions.OnSessionEnded += EndSession;
        }

        // ---- Static forwarders (preserve all existing call sites unchanged) ----

        public static GroupInfo GetGroup(long groupId) => Instance.GetGroupCore(groupId);

        public static List<long> GetGroupMembers(long groupId) => Instance.GetGroupMembersCore(groupId);

        public static List<GroupInfo> GetGroups() => Instance.GetGroupsCore();

        public static GroupInfo GetPlayerGroup(long accountId) => Instance.GetPlayerGroupCore(accountId);

        public static long CreateGroupRequest(
            long requesterAccountId,
            long requesteeAccountId,
            long groupId,
            GroupConfirmationRequest.JoinType joinType,
            TimeSpan expirationTime)
            => Instance.CreateGroupRequestCore(requesterAccountId, requesteeAccountId, groupId, joinType, expirationTime);

        public static GroupRequestInfo PopGroupRequest(long requestId) => Instance.PopGroupRequestCore(requestId);

        public static void PingGroupRequests() => Instance.PingGroupRequestsCore();

        public static void CreateGroup(long leader) => Instance.CreateGroupCore(leader);

        public static void JoinGroup(long groupId, long accountId) => Instance.JoinGroupCore(groupId, accountId);

        public static bool PromoteMember(GroupInfo groupInfo, long accountId)
            => Instance.PromoteMemberCore(groupInfo, accountId);

        public static LobbyPlayerGroupInfo GetGroupInfo(long accountId) => Instance.GetGroupInfoCore(accountId);

        public static long GetGroupID(long accountId) => Instance.GetGroupIDCore(accountId);

        public static void Broadcast(GroupInfo group, WebSocketMessage message, long skipAccountId = 0)
            => Instance.BroadcastCore(group, message, skipAccountId);

        public static void BroadcastSystemMessage(GroupInfo group, LocalizationPayload message, long skipAccountId = 0)
            => Instance.BroadcastSystemMessageCore(group, message, skipAccountId);

        public static ushort GetGroupSubTypeMask(long groupId) => Instance.GetGroupSubTypeMaskCore(groupId);

        public static ushort GetGroupSubTypeMask(GroupInfo groupInfo) => Instance.GetGroupSubTypeMaskCore(groupInfo);

        // ---- Explicit IGroupRegistry implementation ----

        object IGroupRegistry.Lock => _lock;
        GroupInfo IGroupRegistry.GetGroup(long groupId) => GetGroupCore(groupId);
        List<long> IGroupRegistry.GetGroupMembers(long groupId) => GetGroupMembersCore(groupId);
        List<GroupInfo> IGroupRegistry.GetGroups() => GetGroupsCore();
        GroupInfo IGroupRegistry.GetPlayerGroup(long accountId) => GetPlayerGroupCore(accountId);
        long IGroupRegistry.CreateGroupRequest(long requesterAccountId, long requesteeAccountId, long groupId,
            GroupConfirmationRequest.JoinType joinType, TimeSpan expirationTime)
            => CreateGroupRequestCore(requesterAccountId, requesteeAccountId, groupId, joinType, expirationTime);
        GroupRequestInfo IGroupRegistry.PopGroupRequest(long requestId) => PopGroupRequestCore(requestId);
        void IGroupRegistry.PingGroupRequests() => PingGroupRequestsCore();
        void IGroupRegistry.CreateGroup(long leader) => CreateGroupCore(leader);
        bool IGroupRegistry.KickMember(long groupId, long accountId) => KickMemberCore(groupId, accountId);
        void IGroupRegistry.JoinGroup(long groupId, long accountId) => JoinGroupCore(groupId, accountId);
        bool IGroupRegistry.PromoteMember(GroupInfo groupInfo, long accountId) => PromoteMemberCore(groupInfo, accountId);
        LobbyPlayerGroupInfo IGroupRegistry.GetGroupInfo(long accountId) => GetGroupInfoCore(accountId);
        long IGroupRegistry.GetGroupID(long accountId) => GetGroupIDCore(accountId);
        void IGroupRegistry.Broadcast(GroupInfo group, WebSocketMessage message, long skipAccountId)
            => BroadcastCore(group, message, skipAccountId);
        void IGroupRegistry.BroadcastSystemMessage(GroupInfo group, LocalizationPayload message, long skipAccountId)
            => BroadcastSystemMessageCore(group, message, skipAccountId);
        ushort IGroupRegistry.GetGroupSubTypeMask(long groupId) => GetGroupSubTypeMaskCore(groupId);
        ushort IGroupRegistry.GetGroupSubTypeMask(GroupInfo groupInfo) => GetGroupSubTypeMaskCore(groupInfo);

        // ---- Queue selection and ready state (instance only, nothing calls them statically) ----

        public bool SetGameType(long accountId, GameType gameType)
        {
            GroupInfo group;
            lock (_lock)
            {
                if (!PlayerToGroup.TryGetValue(accountId, out long groupId))
                {
                    log.Warn($"Player {accountId} attempted to select {gameType} while not being in a group");
                    return false;
                }

                group = ActiveGroups[groupId];
                if (!group.IsLeader(accountId))
                {
                    log.Info($"Player {accountId} attempted to select {gameType} for group {groupId} they do not lead");
                    return false;
                }
                if (group.SelectedGameType == gameType)
                {
                    return true;
                }
                group.SelectedGameType = gameType;
            }

            // As for a change of members: the handlers update the group (its sub types) before the members are told.
            // Clients learn the game type only from the group update, the leader's too.
            OnGameTypeChanged?.Invoke(group);
            _notifier.BroadcastRefreshGroup(group.Leader, true);
            return true;
        }

        public void SetReady(long accountId, bool ready)
        {
            lock (_lock)
            {
                if (PlayerToGroup.TryGetValue(accountId, out long groupId))
                {
                    ActiveGroups[groupId].SetReady(accountId, ready);
                }
            }
        }

        public bool IsReady(long accountId)
        {
            lock (_lock)
            {
                return PlayerToGroup.TryGetValue(accountId, out long groupId)
                       && ActiveGroups[groupId].IsReady(accountId);
            }
        }

        public ushort GetRequestedSubTypeMask(long accountId, GameType gameType)
        {
            lock (_lock)
            {
                ushort mask = RequestedSubTypeMasks.GetValueOrDefault(accountId)?.GetValueOrDefault(gameType) ?? 0;
                return Math.Max((ushort)1, mask);
            }
        }

        public void SetRequestedSubTypeMask(long accountId, GameType gameType, ushort mask)
        {
            lock (_lock)
            {
                if (!RequestedSubTypeMasks.TryGetValue(accountId, out Dictionary<GameType, ushort> masks))
                {
                    masks = new Dictionary<GameType, ushort>();
                    RequestedSubTypeMasks.Add(accountId, masks);
                }
                masks[gameType] = mask;
            }
        }

        // ---- Core (instance) implementations ----

        private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

        private GroupInfo GetGroupCore(long groupId)
        {
            return ActiveGroups.GetValueOrDefault(groupId);
        }

        private List<long> GetGroupMembersCore(long groupId)
        {
            GroupInfo groupInfo = GetGroupCore(groupId);
            return groupInfo is null ? new List<long>() : groupInfo.Members.ToList();
        }

        private List<GroupInfo> GetGroupsCore()
        {
            return ActiveGroups.Values.ToList();
        }

        private GroupInfo GetPlayerGroupCore(long accountId)
        {
            GroupInfo group;
            lock (_lock)
            {
                if (PlayerToGroup.TryGetValue(accountId, out long groupId))
                {
                    return ActiveGroups[groupId];
                }
                if (_sessions.GetClientConnection(accountId) is null)
                {
                    return null;
                }

                // A fallback for a state that should not happen: an online player is always in a group, and a move
                // from one group to another is never seen half-done
                group = NewGroup(GroupInfo.DefaultGameType);
                AddToGroup(accountId, group);
            }

            log.Error($"Player {LobbyServerUtils.GetHandle(accountId)} wasn't in any group");
            NotifyJoined(group, accountId);
            return group;
        }

        private long CreateGroupRequestCore(
            long requesterAccountId,
            long requesteeAccountId,
            long groupId,
            GroupConfirmationRequest.JoinType joinType,
            TimeSpan expirationTime)
        {
            lock (_lock)
            {
                if (!ActiveGroups.ContainsKey(groupId))
                {
                    throw new ArgumentException("Invalid group id");
                }

                long requestId = Interlocked.Increment(ref _lastGroupRequestId);
                GroupRequests.Add(
                    requestId,
                    new GroupRequestInfo(
                        requestId,
                        requesterAccountId,
                        requesteeAccountId,
                        groupId,
                        joinType,
                        UtcNow.Add(expirationTime)));
                return requestId;
            }
        }

        private GroupRequestInfo PopGroupRequestCore(long requestId)
        {
            lock (_lock)
            {
                GroupRequests.Remove(requestId, out GroupRequestInfo requestInfo);
                if (requestInfo is not null && requestInfo.HasExpiredPadded(UtcNow))
                {
                    log.Error(
                        $"Attempted to access an expired group {
                            (requestInfo.JoinType == GroupConfirmationRequest.JoinType.InviteToFormGroup
                                ? "invitation"
                                : "request")
                        } {requestId} to {requestInfo.RequesteeAccountId} to join group {
                            requestInfo.GroupId} by {requestInfo.RequesterAccountId}");
                    return null;
                }
                return requestInfo;
            }
        }

        private void PingGroupRequestsCore()
        {
            List<GroupRequestInfo> expired;
            lock (_lock)
            {
                DateTime now = UtcNow;
                expired = GroupRequests.Values.Where(request => request.HasExpiredPadded(now)).ToList();
                expired.ForEach(request => GroupRequests.Remove(request.RequestId));
            }

            foreach (GroupRequestInfo request in expired)
            {
                bool requesteeOnline = _sessions.GetClientConnection(request.RequesteeAccountId) is not null;
                if (requesteeOnline)
                {
                    log.Warn($"Request {request.RequestId} to {LobbyServerUtils.GetHandleForLog(
                        request.RequesteeAccountId)} has expired while they were online");
                }

                if (!requesteeOnline && !request.IsInvitation)
                {
                    _notifier.SendSystemMessage(request.RequesterAccountId, GroupMessages.LeaderLoggedOff);
                }
                else
                {
                    _notifier.SendSystemMessage(
                        request.RequesterAccountId,
                        request.IsInvitation
                            ? GroupMessages.JoinGroupOfferExpired(request.RequesteeAccountId)
                            : GroupMessages.FailedToJoinGroupInviteExpired(request.RequesteeAccountId));
                }
            }
        }

        // ---- Moves ----
        // A move changes the state under the lock in one go, so that nobody sees a player halfway between two groups
        // (or in none, which makes GetPlayerGroup create a group for them). Its notifications are sent after the lock
        // is released: first those for the group the player left, then those for the group they joined.

        /// <summary>
        /// What a player's leaving a group changed, for <see cref="NotifyLeft"/>. The members and the leader are the
        /// group's right after the player left: the group may change again before the notifications are sent, and
        /// that change sends its own.
        /// </summary>
        private sealed record Departure(
            long AccountId,
            GroupInfo Group,
            bool WasLeader,
            ImmutableList<long> RemainingMembers,
            long NewLeader);

        // Under the lock. A player moved from a group into a solo one continues with that group's game type.
        private static GameType SoloGroupGameType(Departure departure)
        {
            return departure?.Group.SelectedGameType ?? GroupInfo.DefaultGameType;
        }

        // Under the lock. Null if the player was in no group.
        private Departure RemoveFromGroup(long accountId)
        {
            if (!PlayerToGroup.Remove(accountId, out long groupId))
            {
                return null;
            }

            GroupInfo groupInfo = ActiveGroups[groupId];
            bool wasLeader = groupInfo.IsLeader(accountId);
            groupInfo.RemovePlayer(accountId);
            log.Info($"Removed {accountId} from group {groupId}");
            if (groupInfo.IsEmpty())
            {
                ActiveGroups.TryRemove(groupId, out _);
                log.Info($"Group {groupId} disbanded");
            }
            return new Departure(accountId, groupInfo, wasLeader, groupInfo.Members, groupInfo.Leader);
        }

        // Under the lock
        private GroupInfo NewGroup(GameType gameType)
        {
            long groupId = Interlocked.Increment(ref _lastGroupId);
            GroupInfo group = new GroupInfo(groupId, gameType);
            ActiveGroups[groupId] = group;
            return group;
        }

        // Under the lock, for a player in no group
        private void AddToGroup(long accountId, GroupInfo group)
        {
            group.AddPlayer(accountId);
            PlayerToGroup.Add(accountId, group.GroupId);
            log.Info($"Added {accountId} to group {group.GroupId}");
        }

        // Not under the lock
        private void NotifyLeft(Departure departure, bool wasKicked = false)
        {
            if (departure is null)
            {
                return;
            }

            // Only what the departure recorded under the lock: the group itself may have changed since
            ImmutableList<long> remaining = departure.RemainingMembers;
            OnLeaveGroup(departure.AccountId);
            OnGroupMembersUpdated(departure.Group, departure.NewLeader);
            BroadcastSystemMessage(
                remaining,
                wasKicked
                    ? GroupMessages.MemberKickedFromGroup(departure.AccountId)
                    : GroupMessages.MemberLeftGroup(departure.AccountId));
            if (remaining.Count == 1)
            {
                BroadcastSystemMessage(remaining, GroupMessages.GroupDisbanded);
                OnGroupDisbanded(departure.NewLeader);
            }
            else if (departure.WasLeader)
            {
                BroadcastSystemMessage(remaining, GroupMessages.NewLeader(departure.NewLeader));
            }
        }

        // Not under the lock
        private void NotifyJoined(GroupInfo group, long accountId)
        {
            OnJoinGroup(accountId);
            OnGroupMembersUpdated(group);
            BroadcastSystemMessageCore(group, GroupMessages.MemberJoinedGroup(accountId), accountId);
        }

        // A session always starts in a solo group. The player is not online yet: there is no queue to leave,
        // no selection to filter sub types by, and nobody to notify about the new group.
        private void CreateSessionGroup(long accountId)
        {
            Departure departure;
            lock (_lock)
            {
                // The end of the previous session has taken the player out of their group, unless a registry
                // starts a session without ending the previous one
                departure = RemoveFromGroup(accountId);
                // Each session starts with the default game type and sub types
                RequestedSubTypeMasks.Remove(accountId);
                AddToGroup(accountId, NewGroup(GroupInfo.DefaultGameType));
            }

            // Tells the other members of the group the player had
            NotifyLeft(departure);
        }

        private void CreateGroupCore(long leader)
        {
            Departure departure;
            GroupInfo group;
            lock (_lock)
            {
                departure = RemoveFromGroup(leader);
                group = NewGroup(SoloGroupGameType(departure));
                AddToGroup(leader, group);
            }

            NotifyLeft(departure);
            NotifyJoined(group, leader);
        }

        // The player is offline: they leave their group, whose other members are told, and nothing of the session is
        // kept. Called under the session lock.
        private void EndSession(long accountId)
        {
            Departure departure;
            lock (_lock)
            {
                departure = RemoveFromGroup(accountId);
                RequestedSubTypeMasks.Remove(accountId);
            }

            NotifyLeft(departure);
        }

        // Only if the player is still in that group: they may have left it since the leader asked
        private bool KickMemberCore(long groupId, long accountId)
        {
            Departure departure;
            GroupInfo soloGroup;
            lock (_lock)
            {
                if (!PlayerToGroup.TryGetValue(accountId, out long currentGroupId) || currentGroupId != groupId)
                {
                    return false;
                }

                departure = RemoveFromGroup(accountId);
                soloGroup = NewGroup(SoloGroupGameType(departure));
                AddToGroup(accountId, soloGroup);
            }

            NotifyLeft(departure, wasKicked: true);
            NotifyJoined(soloGroup, accountId);
            return true;
        }

        // A player who cannot join the group (full, or disbanded since they were invited) ends up in a solo group
        private void JoinGroupCore(long groupId, long accountId)
        {
            Departure departure;
            GroupInfo targetGroup;
            GroupInfo joinedGroup;
            bool isGroupFull = false;
            lock (_lock)
            {
                departure = RemoveFromGroup(accountId);
                if (!ActiveGroups.TryGetValue(groupId, out targetGroup))
                {
                    log.Error($"Player {accountId} attempted to join a non-existing group {groupId}");
                }
                else if (targetGroup.Members.Count >= LobbyConfiguration.GetMaxGroupSize())
                {
                    log.Error($"Player {accountId} attempted to join a full group {groupId}");
                    isGroupFull = true;
                }

                joinedGroup = targetGroup is not null && !isGroupFull
                    ? targetGroup
                    : NewGroup(SoloGroupGameType(departure));
                AddToGroup(accountId, joinedGroup);
            }

            NotifyLeft(departure);
            if (joinedGroup != targetGroup)
            {
                if (targetGroup != null)
                {
                    BroadcastSystemMessageCore(
                        targetGroup,
                        isGroupFull
                            ? GroupMessages.MemberFailedToJoinGroupIsFull(accountId)
                            : GroupMessages.MemberFailedToJoinUnknownError(accountId));
                }
                _notifier.SendSystemMessage(
                    accountId,
                    isGroupFull
                        ? GroupMessages.FailedToJoinGroupIsFull
                        : GroupMessages.FailedToJoinUnknownError);
            }
            NotifyJoined(joinedGroup, accountId);
        }

        private bool PromoteMemberCore(GroupInfo groupInfo, long accountId)
        {
            bool success;
            lock (_lock)
            {
                success = groupInfo.SetLeader(accountId);
            }

            if (success)
            {
                OnGroupMembersUpdated(groupInfo);
                BroadcastSystemMessageCore(groupInfo, GroupMessages.NewLeader(accountId));
            }

            return success;
        }

        private UpdateGroupMemberData GetMemberData(GroupInfo groupInfo, long accountId)
        {
            PersistedAccountData account = _accounts.GetAccount(accountId);
            IClientConnection session = _sessions.GetClientConnection(accountId);
            CharacterComponent characterComponent = account.CharacterData[account.AccountComponent.LastCharacter].CharacterComponent;

            return new UpdateGroupMemberData
            {
                MemberDisplayName = account.Handle,
                MemberHandle = account.Handle,
                HasFullAccess = true,
                IsLeader = groupInfo.IsLeader(account.AccountId),
                IsReady = groupInfo.IsReady(account.AccountId),
                IsInGame = session?.IsInGame() == true,
                CreateGameTimestamp = session?.CurrentGame?.GameInfo?.CreateTimestamp ?? 0L,
                AccountID = account.AccountId,
                MemberDisplayCharacter = account.AccountComponent.LastCharacter,
                VisualData = new GroupMemberVisualData
                {
                    VisualInfo = characterComponent.LastSkin,
                    ForegroundBannerID = account.AccountComponent.SelectedForegroundBannerID,
                    BackgroundBannerID = account.AccountComponent.SelectedBackgroundBannerID,
                    TitleID = account.AccountComponent.SelectedTitleID,
                    RibbonID = account.AccountComponent.SelectedRibbonID,
                },
                PenaltyTimeout = DateTime.MinValue,
                GameLeavingPoints = 0
            };
        }

        private LobbyPlayerGroupInfo GetGroupInfoCore(long accountId)
        {
            GroupInfo groupInfo = null;
            // A player in no group is offline (or about to get a group from the fallback in GetPlayerGroup)
            GameType selectedGameType = GameType.None;
            lock (_lock)
            {
                if (PlayerToGroup.TryGetValue(accountId, out long groupId))
                {
                    groupInfo = ActiveGroups[groupId];
                    selectedGameType = groupInfo.SelectedGameType;
                }
            }

            PersistedAccountData account = _accounts.GetAccount(accountId);
            LobbyPlayerGroupInfo response;
            if (groupInfo == null || groupInfo.IsSolo())
            {
                response = new LobbyPlayerGroupInfo
                {
                    SelectedQueueType = selectedGameType,
                    SubTypeMask = groupInfo?.SubTypeMask ?? 0,
                    MemberDisplayName = account.Handle,
                    InAGroup = false,
                    // IsLeader = true,
                    Members = new List<UpdateGroupMemberData>(),
                };
            }
            else
            {
                response = new LobbyPlayerGroupInfo
                {
                    SelectedQueueType = selectedGameType,
                    SubTypeMask = groupInfo.SubTypeMask,
                    MemberDisplayName = account.Handle,
                    InAGroup = true,
                    IsLeader = groupInfo.IsLeader(account.AccountId),
                    Members = groupInfo.Members.Select(id => GetMemberData(groupInfo, id)).ToList()
                };
            }
            response.SetCharacterInfo(LobbyCharacterInfo.Of(account.CharacterData[account.AccountComponent.LastCharacter]));
            return response;
        }

        private long GetGroupIDCore(long accountId)
        {
            lock (_lock)
            {
                if (PlayerToGroup.TryGetValue(accountId, out long groupId))
                {
                    return groupId;
                }
            }

            return -1;
        }

        private void OnJoinGroup(long accountId)
        {
            _notifier.MarkFriendListForUpdate(accountId);
        }

        private void OnLeaveGroup(long accountId)
        {
            // The move is complete: the player is in their new group, which gets its own refresh, or in none (their
            // session ended, so this finds no connection). Only them, without a lookup: GetPlayerGroup would create a
            // group for an online player in none.
            _notifier.RefreshGroup(accountId);
            _notifier.MarkFriendListForUpdate(accountId);
        }

        private void OnGroupDisbanded(long accountId)
        {
            _notifier.MarkFriendListForUpdate(accountId);
        }

        private void OnGroupMembersUpdated(GroupInfo groupInfo)
        {
            OnGroupMembersUpdated(groupInfo, groupInfo.Leader);
        }

        private void OnGroupMembersUpdated(GroupInfo groupInfo, long leader)
        {
            OnMembersChanged?.Invoke(groupInfo);
            _notifier.BroadcastRefreshGroup(leader, true);
        }

        private void BroadcastCore(GroupInfo group, WebSocketMessage message, long skipAccountId = 0)
        {
            foreach (long groupMember in group.Members)
            {
                if (groupMember == skipAccountId)
                {
                    continue;
                }
                _notifier.Send(groupMember, message);
            }
        }

        private void BroadcastSystemMessageCore(GroupInfo group, LocalizationPayload message, long skipAccountId = 0)
        {
            BroadcastSystemMessage(group.Members, message, skipAccountId);
        }

        private void BroadcastSystemMessage(
            ImmutableList<long> members, LocalizationPayload message, long skipAccountId = 0)
        {
            foreach (long groupMember in members)
            {
                if (groupMember == skipAccountId)
                {
                    continue;
                }
                _notifier.SendSystemMessage(groupMember, message);
            }
        }

        private ushort GetGroupSubTypeMaskCore(long groupId)
        {
            return GetGroupSubTypeMaskCore(GetGroupCore(groupId));
        }

        private ushort GetGroupSubTypeMaskCore(GroupInfo groupInfo)
        {
            if (groupInfo is null)
            {
                return 0;
            }

            return groupInfo.SubTypeMask;
        }
    }
}
