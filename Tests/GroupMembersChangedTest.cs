using CentralServer.LobbyServer.Group;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for how matchmaking reacts to <see cref="IGroupRegistry.OnMembersChanged"/>: a group whose members or leader
/// changed leaves the queue. When the event is raised is tested in <see cref="GroupManagerTest"/>.
/// Joined to [Collection("ClientNotifierSeam")] because group and queue state is process-global.
/// No player is online, so filtering sub types logs a "missing leader" error and leaves the mask as is.
/// </summary>
[Collection("ClientNotifierSeam")]
public class GroupMembersChangedTest(ITestOutputHelper output) : EvosTest(output)
{
    private readonly TestLobby _lobby = new();

    private GroupInfo MakeGroup(long leader, params long[] members)
    {
        _lobby.Groups.CreateGroup(leader);
        long groupId = _lobby.Groups.GetGroupID(leader);
        foreach (long member in members)
        {
            _lobby.Groups.JoinGroup(groupId, member);
        }
        return _lobby.Groups.GetGroup(groupId);
    }

    [Fact]
    public void QueuedGroup_PlayerJoins_LeavesQueue()
    {
        GroupInfo group = MakeGroup(9_200_008);
        MakeGroup(9_200_009);
        Assert.True(_lobby.Matchmaking.AddGroupToQueue(GameType.PvP, group));

        _lobby.Groups.JoinGroup(group.GroupId, 9_200_009);

        Assert.False(_lobby.Matchmaking.IsQueued(group));
    }

    [Fact]
    public void QueuedGroup_MemberLeaves_LeavesQueue()
    {
        GroupInfo group = MakeGroup(9_200_010, 9_200_011);
        Assert.True(_lobby.Matchmaking.AddGroupToQueue(GameType.PvP, group));

        _lobby.Groups.LeaveGroup(9_200_011);

        Assert.False(_lobby.Matchmaking.IsQueued(group));
    }

    [Fact]
    public void QueuedGroup_LeaderPromotesMember_LeavesQueueAndResetsReadyState()
    {
        using var scope = new ClientNotifierScope();
        GroupInfo group = MakeGroup(9_200_012, 9_200_013);
        Assert.True(_lobby.Matchmaking.AddGroupToQueue(GameType.PvP, group));
        scope.Notifier.GroupRefreshes.Clear();

        Assert.True(_lobby.Groups.PromoteMember(group, 9_200_013));

        Assert.False(_lobby.Matchmaking.IsQueued(group));
        Assert.Contains((9_200_013L, true), scope.Notifier.GroupRefreshes);
    }
}
