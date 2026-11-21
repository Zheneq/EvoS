using System;
using System.Collections.Generic;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;

namespace CentralServer.LobbyServer.Group;

public interface IGroupRegistry
{
    /// <summary>
    /// A group's members or leader changed: a player joined or left (the group may now be empty and
    /// disbanded), or the leader promoted another member. Whatever the group was queued for no longer
    /// applies. Raised once the change is complete, not under <see cref="Lock"/>.
    /// </summary>
    event Action<GroupInfo> OnMembersChanged;

    /// <summary>
    /// A group's <see cref="GroupInfo.SelectedGameType"/> changed, so its sub types are the leader's for the new
    /// game type, and whatever it was queued for no longer applies. Not raised under <see cref="Lock"/>. Once the
    /// handlers return, the registry refreshes the group for its members, resetting their ready state.
    /// </summary>
    event Action<GroupInfo> OnGameTypeChanged;

    /// <summary>
    /// The registry's lock, which exists only for <c>MatchmakingQueue</c>: it holds the lock while it reads the
    /// queued groups and while it checks that a match's groups are unchanged. To be replaced by a proper operation
    /// when the queue is reworked.
    /// </summary>
    object Lock { get; }

    GroupInfo GetGroup(long groupId);

    /// <summary>A copy of the group's members, empty if there is no such group</summary>
    List<long> GetGroupMembers(long groupId);

    /// <summary>
    /// A snapshot of the groups. Not under <see cref="Lock"/>, so a player who is moving between two groups may be
    /// seen in both of them or in neither.
    /// </summary>
    List<GroupInfo> GetGroups();
    GroupInfo GetPlayerGroup(long accountId);
    long CreateGroupRequest(long requesterAccountId, long requesteeAccountId, long groupId,
        GroupConfirmationRequest.JoinType joinType, TimeSpan expirationTime);
    GroupRequestInfo PopGroupRequest(long requestId);
    void PingGroupRequests();
    /// <summary>
    /// Moves the player from their group (if any) into a new group they lead, with the old group's game type: what
    /// leaving a group is. A player leaves their group without joining another only when their session ends
    /// (<see cref="Session.ISessionRegistry.OnSessionEnded"/>).
    /// </summary>
    void CreateGroup(long leader);

    /// <summary>
    /// Moves the player from the group into a new solo group with the group's game type, and tells the group's
    /// members that they were kicked. False, and nothing changes, if the player is no longer in that group.
    /// </summary>
    bool KickMember(long groupId, long accountId);

    void JoinGroup(long groupId, long accountId);
    bool PromoteMember(GroupInfo groupInfo, long accountId);
    LobbyPlayerGroupInfo GetGroupInfo(long accountId);
    long GetGroupID(long accountId);
    void Broadcast(GroupInfo group, WebSocketMessage message, long skipAccountId = 0);
    void BroadcastSystemMessage(GroupInfo group, LocalizationPayload message, long skipAccountId = 0);
    ushort GetGroupSubTypeMask(long groupId);
    ushort GetGroupSubTypeMask(GroupInfo groupInfo);

    /// <summary>
    /// Sets <see cref="GroupInfo.SelectedGameType"/> of the group the account leads, raising
    /// <see cref="OnGameTypeChanged"/> and then refreshing the group for its members if it is a different one.
    /// False, and nothing changes, if they lead no group:
    /// leadership is checked under <see cref="Lock"/>, since a player may join another group (a leader accepting
    /// their join request moves them) right after a caller has checked it.
    /// </summary>
    bool SetGameType(long accountId, GameType gameType);

    /// <summary>
    /// Sets the account's ready flag in their group. Leaving the group clears it, and so does disconnecting,
    /// since a disconnected player leaves their group.
    /// </summary>
    void SetReady(long accountId, bool ready);

    bool IsReady(long accountId);

    /// <summary>
    /// The sub types the player selected for the game type (at least 1, and 1 if they selected none this
    /// session), kept for the whole session. Only the leader's selection applies to a group (filtered into
    /// <see cref="GroupInfo.SubTypeMask"/>), but a member's own is kept for when they are solo again.
    /// Like the client, the server keeps one selection per game type: the client sends one when the player
    /// changes it or switches game types, but not when their game type changes because they left a group.
    /// </summary>
    ushort GetRequestedSubTypeMask(long accountId, GameType gameType);

    void SetRequestedSubTypeMask(long accountId, GameType gameType, ushort mask);
}
