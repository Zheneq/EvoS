using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for how matchmaking reacts to <see cref="IQueuePenaltyManager.QueueBlockApplied"/>: a group with a member who
/// gets a queue block leaves the queue. When the event is raised is tested in <see cref="QueuePenaltyClockTest"/>.
/// Joined to [Collection("ClientNotifierSeam")] because group and queue state is process-global.
/// </summary>
[Collection("ClientNotifierSeam")]
public class QueueBlockAppliedTest(ITestOutputHelper output) : EvosTest(output)
{
    private readonly TestLobby _lobby = new();

    // A match in character select, leaving which gets a short block
    private sealed class CharacterSelect : PvpGame
    {
        public CharacterSelect() : base(null)
        {
            GameInfo = new LobbyGameInfo
            {
                GameConfig = new LobbyGameConfig { GameType = GameType.PvP },
                GameServerProcessCode = $"test-{Guid.NewGuid()}",
                GameStatus = GameStatus.FreelancerSelecting,
            };
        }
    }

    private static long MakeAccount()
    {
        long accountId = (Guid.NewGuid().GetHashCode() & 0x7FFFFFFF) + 14_000_000L;
        DB.Get().AccountDao.CreateAccount(TestAccountHelper.MakeAccount(accountId, $"blocked{accountId}", 1500, 0, "elo"));
        return accountId;
    }

    [Fact]
    public void QueuedGroup_MemberBlocked_LeavesQueue()
    {
        long leader = MakeAccount();
        long member = MakeAccount();
        _lobby.Groups.CreateGroup(leader);
        long groupId = _lobby.Groups.GetGroupID(leader);
        _lobby.Groups.JoinGroup(groupId, member);
        GroupInfo group = _lobby.Groups.GetGroup(groupId);
        Assert.True(_lobby.Matchmaking.AddGroupToQueue(GameType.PvP, group));

        _lobby.Penalties.IssueQueuePenalties(member, new CharacterSelect());

        Assert.NotNull(_lobby.Penalties.CheckQueuePenalties(member, GameType.PvP)); // blocked
        Assert.False(_lobby.Matchmaking.IsQueued(group));
    }
}
