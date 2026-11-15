using System;
using System.Collections.Generic;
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
            new GroupManager(SessionManager.Instance, ClientNotifier.Ambient, DB.Get().AccountDao);

        private readonly ISessionRegistry _sessions;
        private readonly IClientNotifier _notifier;
        private readonly AccountDao _accounts;

        private readonly Dictionary<long, GroupInfo> ActiveGroups = new();
        private readonly Dictionary<long, long> PlayerToGroup = new();
        private readonly Dictionary<long, GroupRequestInfo> GroupRequests = new();
        // Per player, per game type, see IGroupRegistry.GetRequestedSubTypeMask. Kept until the player's next
        // session starts.
        private readonly Dictionary<long, Dictionary<GameType, ushort>> RequestedSubTypeMasks = new();
        // The game type of the group a player left, until they are in a group again: a player who is kicked
        // is without a group until something asks for it, and a player who leaves is for a moment.
        private readonly Dictionary<long, GameType> LeftGroupGameTypes = new();

        private long _lastGroupId = -1;
        private long _lastGroupRequestId = -1;
        private readonly object _lock = new object();

        public event Action<GroupInfo> OnMembersChanged;
        public event Action<GroupInfo> OnGameTypeChanged;

        public GroupManager(ISessionRegistry sessions, IClientNotifier notifier, AccountDao accounts)
        {
            _sessions = sessions;
            _notifier = notifier;
            _accounts = accounts;
            sessions.OnSessionStarting += CreateSessionGroup;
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

        public static bool LeaveGroup(long accountId, bool warnIfNotInAGroup = true, bool wasKicked = false)
            => Instance.LeaveGroupCore(accountId, warnIfNotInAGroup, wasKicked);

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
        bool IGroupRegistry.LeaveGroup(long accountId, bool warnIfNotInAGroup, bool wasKicked)
            => LeaveGroupCore(accountId, warnIfNotInAGroup, wasKicked);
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

        public void SetGameType(long accountId, GameType gameType)
        {
            GroupInfo group;
            lock (_lock)
            {
                if (!PlayerToGroup.TryGetValue(accountId, out long groupId))
                {
                    log.Warn($"Player {accountId} attempted to select {gameType} while not being in a group");
                    return;
                }

                group = ActiveGroups[groupId];
                if (group.SelectedGameType == gameType)
                {
                    return;
                }
                group.SelectedGameType = gameType;
            }

            OnGameTypeChanged?.Invoke(group);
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

        private GroupInfo GetGroupCore(long groupId)
        {
            return ActiveGroups.GetValueOrDefault(groupId);
        }

        private List<long> GetGroupMembersCore(long groupId)
        {
            GroupInfo groupInfo = GetGroupCore(groupId);
            return groupInfo is null ? new List<long>() : groupInfo.Members;
        }

        private List<GroupInfo> GetGroupsCore()
        {
            return ActiveGroups.Values.ToList();
        }

        private GroupInfo GetPlayerGroupCore(long accountId)
        {
            lock (_lock)
            {
                if (PlayerToGroup.TryGetValue(accountId, out long groupId))
                {
                    return ActiveGroups[groupId];
                }
                else if (_notifier.IsOnline(accountId))
                {
                    log.Error($"Player {LobbyServerUtils.GetHandle(accountId)} wasn't in any group");
                    CreateGroupCore(accountId);
                    return PlayerToGroup.TryGetValue(accountId, out groupId)
                        ? ActiveGroups[groupId]
                        : null;
                }
            }

            return null;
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
                        DateTime.UtcNow.Add(expirationTime)));
                return requestId;
            }
        }

        private GroupRequestInfo PopGroupRequestCore(long requestId)
        {
            lock (_lock)
            {
                GroupRequests.Remove(requestId, out GroupRequestInfo requestInfo);
                if (requestInfo is not null && requestInfo.HasExpiredPadded)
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
            lock (_lock)
            {
                List<long> requestsToRemove = new List<long>();
                foreach (var (id, request) in GroupRequests)
                {
                    if (!request.HasExpiredPadded)
                    {
                        continue;
                    }

                    bool requesteeOnline = _notifier.IsOnline(request.RequesteeAccountId);
                    if (requesteeOnline)
                    {
                        log.Warn($"Request {id} to {LobbyServerUtils.GetHandleForLog(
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

                    requestsToRemove.Add(id);
                }

                requestsToRemove.ForEach(id => GroupRequests.Remove(id));
            }
        }

        // A session always starts in a solo group. The player is not online yet: there is no queue to leave,
        // no selection to filter sub types by, and nobody to notify about the new group.
        private void CreateSessionGroup(long accountId)
        {
            lock (_lock)
            {
                // A reconnecting player leaves the group they had, which notifies its other members.
                // Under the lock, as in JoinGroupCore, so that nothing can add the player to a group in between.
                LeaveGroupCore(accountId, false);
                // Each session starts with the default game type and sub types
                RequestedSubTypeMasks.Remove(accountId);
                LeftGroupGameTypes.Remove(accountId);
                long groupId = Interlocked.Increment(ref _lastGroupId);
                GroupInfo group = new GroupInfo(groupId);
                group.AddPlayer(accountId);
                ActiveGroups.Add(groupId, group);
                PlayerToGroup.Add(accountId, groupId);
                log.Info($"Added {accountId} to new group {groupId}");
            }
        }

        private void CreateGroupCore(long leader)
        {
            LeaveGroupCore(leader, false);
            long groupId;
            lock (_lock)
            {
                groupId = Interlocked.Increment(ref _lastGroupId);
                // A player who leaves a group continues with that group's game type
                GameType gameType = LeftGroupGameTypes.GetValueOrDefault(leader, GroupInfo.DefaultGameType);
                ActiveGroups.Add(groupId, new GroupInfo(groupId, gameType));
            }
            JoinGroupCore(groupId, leader);
        }

        private bool LeaveGroupCore(long accountId, bool warnIfNotInAGroup = true, bool wasKicked = false)
        {
            GroupInfo leftGroup = null;
            bool wasLeader = false;
            lock (_lock)
            {
                if (PlayerToGroup.TryGetValue(accountId, out long groupId))
                {
                    GroupInfo groupInfo = ActiveGroups[groupId];
                    wasLeader = groupInfo.IsLeader(accountId);
                    groupInfo.RemovePlayer(accountId);
                    PlayerToGroup.Remove(accountId);
                    LeftGroupGameTypes[accountId] = groupInfo.SelectedGameType;
                    log.Info($"Removed {accountId} from group {groupId}");
                    if (groupInfo.IsEmpty())
                    {
                        ActiveGroups.Remove(groupId);
                        log.Info($"Group {groupId} disbanded");
                    }
                    leftGroup = groupInfo;
                }
                else if (warnIfNotInAGroup)
                {
                    log.Warn($"Player {accountId} attempted to leave a group while not being in one");
                }
            }

            if (leftGroup != null)
            {
                OnLeaveGroup(accountId);
                OnGroupMembersUpdated(leftGroup);
                BroadcastSystemMessageCore(
                    leftGroup,
                    wasKicked
                        ? GroupMessages.MemberKickedFromGroup(accountId)
                        : GroupMessages.MemberLeftGroup(accountId));
                if (leftGroup.IsSolo())
                {
                    BroadcastSystemMessageCore(leftGroup, GroupMessages.GroupDisbanded);
                    OnGroupDisbanded(leftGroup.Leader);
                }
                else if (wasLeader)
                {
                    BroadcastSystemMessageCore(leftGroup, GroupMessages.NewLeader(leftGroup.Leader));
                }
            }

            return leftGroup != null;
        }

        private void JoinGroupCore(long groupId, long accountId)
        {
            GroupInfo joinedGroup = null;
            GroupInfo groupInfo = null;
            bool isGroupFull = false;
            lock (_lock)
            {
                LeaveGroupCore(accountId, false);
                if (ActiveGroups.TryGetValue(groupId, out groupInfo))
                {
                    if (groupInfo.Members.Count < LobbyConfiguration.GetMaxGroupSize())
                    {
                        groupInfo.AddPlayer(accountId);
                        PlayerToGroup.Add(accountId, groupId);
                        LeftGroupGameTypes.Remove(accountId);
                        log.Info($"Added {accountId} to group {groupId}");
                        joinedGroup = groupInfo;
                    }
                    else
                    {
                        log.Error($"Player {accountId} attempted to join a full group {groupId}");
                        isGroupFull = true;
                    }
                }
                else
                {
                    log.Error($"Player {accountId} attempted to join a non-existing group {groupId}");
                }
            }

            if (joinedGroup != null)
            {
                OnJoinGroup(accountId);
                OnGroupMembersUpdated(joinedGroup);

                BroadcastSystemMessageCore(joinedGroup, GroupMessages.MemberJoinedGroup(accountId), accountId);
            }
            else
            {
                // The group may have been disbanded since the player was invited
                if (groupInfo != null)
                {
                    BroadcastSystemMessageCore(
                        groupInfo,
                        isGroupFull
                            ? GroupMessages.MemberFailedToJoinGroupIsFull(accountId)
                            : GroupMessages.MemberFailedToJoinUnknownError(accountId));
                }
                _notifier.SendSystemMessage(
                    accountId,
                    isGroupFull
                        ? GroupMessages.FailedToJoinGroupIsFull
                        : GroupMessages.FailedToJoinUnknownError);


                CreateGroupCore(accountId);
            }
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
            GameType selectedGameType;
            lock (_lock)
            {
                if (PlayerToGroup.TryGetValue(accountId, out long groupId))
                {
                    groupInfo = ActiveGroups[groupId];
                    selectedGameType = groupInfo.SelectedGameType;
                }
                else
                {
                    selectedGameType = LeftGroupGameTypes.GetValueOrDefault(accountId, GameType.None);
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
            // The player has no group here. Nothing called from this method may look their group up through
            // GetPlayerGroup: it would create a solo group for them while the operation in progress is about to
            // add them to one.
            _notifier.RefreshGroup(accountId);
            _notifier.MarkFriendListForUpdate(accountId);
        }

        private void OnGroupDisbanded(long accountId)
        {
            _notifier.MarkFriendListForUpdate(accountId);
        }

        private void OnGroupMembersUpdated(GroupInfo groupInfo)
        {
            OnMembersChanged?.Invoke(groupInfo);
            _notifier.BroadcastRefreshGroup(groupInfo.Leader, true);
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
            foreach (long groupMember in group.Members)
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
