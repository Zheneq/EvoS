using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="MatchmakingModule"/> state behaviour and handlers.
/// Joined to [Collection("ClientNotifierSeam")] because GroupManager state is
/// process-global and other collection members also mutate it;
/// serializing them avoids cross-talk.
/// </summary>
[Collection("ClientNotifierSeam")]
public class MatchmakingModuleTest : EvosTest
{
    private readonly TestLobby _lobby = new();

    public MatchmakingModuleTest(ITestOutputHelper output) : base(output)
    {
    }

    private (MatchmakingModule module, RecordingClientConnection conn, CapturingRegistry registry)
        MakeModuleWithRegistry(long accountId)
    {
        var conn = _lobby.Connect(accountId);
        var module = _lobby.MatchmakingModule(conn);
        var registry = new CapturingRegistry();
        module.Register(registry);
        return (module, conn, registry);
    }

    private (MatchmakingModule module, RecordingClientConnection conn)
        MakeModule(long accountId)
    {
        var conn = _lobby.Connect(accountId);
        var module = _lobby.MatchmakingModule(conn);
        return (module, conn);
    }

    // Case 1: the requested sub type mask is 1 when none (or 0) was selected for the game type;
    // the selection for that game type otherwise.
    [Fact]
    public void RequestedSubTypeMask_WhenNotSet_IsOne()
    {
        long accountId = TestIds.Next();

        Assert.Equal(1, _lobby.Groups.GetRequestedSubTypeMask(accountId, GameType.PvP));
    }

    [Fact]
    public void RequestedSubTypeMask_WhenZero_IsOne()
    {
        long accountId = TestIds.Next();

        _lobby.Groups.SetRequestedSubTypeMask(accountId, GameType.PvP, 0);

        Assert.Equal(1, _lobby.Groups.GetRequestedSubTypeMask(accountId, GameType.PvP));
    }

    [Fact]
    public void RequestedSubTypeMask_WhenSet_IsMask()
    {
        long accountId = TestIds.Next();

        _lobby.Groups.SetRequestedSubTypeMask(accountId, GameType.PvP, 3);

        Assert.Equal(3, _lobby.Groups.GetRequestedSubTypeMask(accountId, GameType.PvP));
    }

    [Fact]
    public void RequestedSubTypeMask_KeptPerGameType()
    {
        long accountId = TestIds.Next();

        _lobby.Groups.SetRequestedSubTypeMask(accountId, GameType.PvP, 5);
        _lobby.Groups.SetRequestedSubTypeMask(accountId, GameType.Coop, 3);

        Assert.Equal(5, _lobby.Groups.GetRequestedSubTypeMask(accountId, GameType.PvP));
        Assert.Equal(3, _lobby.Groups.GetRequestedSubTypeMask(accountId, GameType.Coop));
        Assert.Equal(1, _lobby.Groups.GetRequestedSubTypeMask(accountId, GameType.Practice));
    }

    // Case 2: SetContextualReadyState(Ready) for a solo player with no penalties: they are ready
    // (nothing is queued, since the player is not connected).
    [Fact]
    public void SetContextualReadyState_Ready_IsReady()
    {
        long accountId = TestIds.Next();
        _lobby.Groups.CreateGroup(accountId);
        var (module, _) = MakeModule(accountId);

        module.SetContextualReadyState(new ContextualReadyState
        {
            ReadyState = ReadyState.Ready,
            GameProcessCode = string.Empty
        });

        Assert.True(_lobby.Groups.IsReady(accountId));
    }

    // Case 2b: the ready state is kept by the group, so a player without one cannot be ready (must not throw).
    [Fact]
    public void SetContextualReadyState_Ready_NoGroup_NotReady()
    {
        long accountId = TestIds.Next();
        var (module, _) = MakeModule(accountId);
        // Account is not registered in SessionManager/GroupManager → GetPlayerGroup returns null.

        module.SetContextualReadyState(new ContextualReadyState
        {
            ReadyState = ReadyState.Ready,
            GameProcessCode = string.Empty
        });

        Assert.False(_lobby.Groups.IsReady(accountId));
    }

    // Case 3: ResetReadyState() after being ready: not ready again.
    [Fact]
    public void ResetReadyState_AfterReady_NotReady()
    {
        long accountId = TestIds.Next();
        _lobby.Groups.CreateGroup(accountId);
        var (module, _) = MakeModule(accountId);

        module.SetContextualReadyState(new ContextualReadyState
        {
            ReadyState = ReadyState.Ready,
            GameProcessCode = string.Empty
        });
        Assert.True(_lobby.Groups.IsReady(accountId)); // precondition

        module.ResetReadyState();

        Assert.False(_lobby.Groups.IsReady(accountId));
    }

    // Case 4: ResetReadyState() without a group must not throw.
    [Fact]
    public void ResetReadyState_NoGroup_DoesNotThrow()
    {
        long accountId = TestIds.Next();
        var (module, _) = MakeModule(accountId);

        var ex = Record.Exception(() => module.ResetReadyState());

        Assert.Null(ex);
        Assert.False(_lobby.Groups.IsReady(accountId));
    }

    // Case 5: JoinMatchmakingQueueRequest for an account with no group → caught by try/catch,
    // exactly one JoinMatchmakingQueueResponse with Success = false and ServerError@Global.
    [Fact]
    public void JoinMatchmakingQueue_NoGroup_ReturnsCatchPathFailure()
    {
        long accountId = TestIds.Next();
        var (_, conn, registry) = MakeModuleWithRegistry(accountId);
        // Account not in GroupManager → GetPlayerGroup returns null → NullReferenceException in handler → caught

        registry.Dispatch(new JoinMatchmakingQueueRequest
        {
            GameType = GameType.PvP,
            RequestId = 5
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<JoinMatchmakingQueueResponse>(conn.Sent[0]);
        Assert.False(response.Success);
        Assert.NotNull(response.LocalizedFailure);
        Assert.Equal("ServerError", response.LocalizedFailure.Term);
        Assert.Equal("Global", response.LocalizedFailure.Context);
    }

    // Case 6: LeaveMatchmakingQueueRequest for an account with no group → Success = false
    // (same catch path).
    [Fact]
    public void LeaveMatchmakingQueue_NoGroup_ReturnsCatchPathFailure()
    {
        long accountId = TestIds.Next();
        var (_, conn, registry) = MakeModuleWithRegistry(accountId);

        registry.Dispatch(new LeaveMatchmakingQueueRequest { RequestId = 6 });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<LeaveMatchmakingQueueResponse>(conn.Sent[0]);
        Assert.False(response.Success);
    }

    // Case 7: SetGameSubTypeRequest → requested mask updated for the request's game type, which need not be the
    // group's yet; one SetGameSubTypeResponse sent.
    // Account is in a solo group so UpdateSelectedSubTypesForAccount takes its logged no-op path (offline leader).
    [Fact]
    public void SetGameSubType_UpdatesMaskAndSendsResponse()
    {
        long accountId = TestIds.Next();
        _lobby.Groups.CreateGroup(accountId);
        var (_, conn, registry) = MakeModuleWithRegistry(accountId);

        registry.Dispatch(new SetGameSubTypeRequest
        {
            gameType = GameType.Coop,
            SubTypeMask = 5,
            RequestId = 7
        });

        Assert.Equal(5, _lobby.Groups.GetRequestedSubTypeMask(accountId, GameType.Coop));
        Assert.Equal(1, _lobby.Groups.GetRequestedSubTypeMask(accountId, GameType.PvP));
        Assert.Single(conn.Sent);
        var response = Assert.IsType<SetGameSubTypeResponse>(conn.Sent[0]);
        Assert.Equal(7, response.ResponseId);
    }

    // Case 7b: a client that has not received its group yet sends None; the selection is for the group's game type.
    [Fact]
    public void SetGameSubType_NoGameType_UsesGroupsGameType()
    {
        long accountId = TestIds.Next();
        _lobby.Groups.CreateGroup(accountId);
        var (_, _, registry) = MakeModuleWithRegistry(accountId);

        registry.Dispatch(new SetGameSubTypeRequest
        {
            gameType = GameType.None,
            SubTypeMask = 5,
            RequestId = 7
        });

        Assert.Equal(5, _lobby.Groups.GetRequestedSubTypeMask(accountId, GroupInfo.DefaultGameType));
    }

    // Case 8: game types that aren't queued have no queue. MatchmakingManager.UpdateSelectedSubTypes relies on
    // GetQueue returning null for them (selecting Practice used to throw KeyNotFoundException).
    [Fact]
    public void GetQueue_NotQueuedGameType_ReturnsNull()
    {
        Assert.Null(MatchmakingManager.GetQueue(GameType.Practice));
        Assert.NotNull(MatchmakingManager.GetQueue(GameType.PvP));
    }

    // The manager can still refuse the group once the handler's checks pass (a member blocked meanwhile, or the group
    // queued already): the client is told it failed, not that it is waiting for a game
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void JoinMatchmakingQueue_RespondsWhetherTheGroupWasQueued(bool queued)
    {
        long accountId = TestIds.Next();
        _lobby.Groups.CreateGroup(accountId);
        Mock<IMatchmakingManager> matchmaking = new();
        matchmaking.Setup(m => m.GetQueue(GameType.PvP)).Returns(_lobby.Matchmaking.GetQueue(GameType.PvP));
        matchmaking.Setup(m => m.AddGroupToQueue(It.IsAny<GroupInfo>())).Returns(queued);
        RecordingClientConnection conn = _lobby.Connect(accountId);
        MatchmakingModule module = new(conn, _lobby.Sessions, _lobby.Groups, matchmaking.Object, _lobby.Penalties,
            _lobby.Availability);
        CapturingRegistry registry = new();
        module.Register(registry);

        registry.Dispatch(new JoinMatchmakingQueueRequest { GameType = GameType.PvP, RequestId = 9 });

        matchmaking.Verify(m => m.AddGroupToQueue(It.Is<GroupInfo>(g => g.Leader == accountId)), Times.Once);
        var response = Assert.IsType<JoinMatchmakingQueueResponse>(Assert.Single(conn.Sent));
        Assert.Equal(queued, response.Success);
        Assert.Equal(9, response.ResponseId);
    }

    // ---- Blocked from games (GameTypeAvailabilityManager) ----

    private void BlockGames(long accountId)
    {
        _lobby.Availability.Block(accountId, "event", "a tournament match", DisableFlags.Games);
    }

    [Fact]
    public void JoinMatchmakingQueue_Blocked_FailsAndNotQueued()
    {
        long accountId = TestIds.Next();
        _lobby.Groups.CreateGroup(accountId);
        BlockGames(accountId);
        var (_, conn, registry) = MakeModuleWithRegistry(accountId);

        registry.Dispatch(new JoinMatchmakingQueueRequest { GameType = GameType.PvP, RequestId = 9 });

        var response = Assert.IsType<JoinMatchmakingQueueResponse>(Assert.Single(conn.Sent));
        Assert.False(response.Success);
        Assert.Equal("GameModeUnavailable", response.LocalizedFailure.Term);
        Assert.Equal("Global", response.LocalizedFailure.Context);
        Assert.Equal(["You cannot join queue due to a tournament match."], conn.TextSystemMessages);
        Assert.False(_lobby.Groups.IsReady(accountId));
        Assert.False(_lobby.Matchmaking.IsQueued(_lobby.Groups.GetPlayerGroup(accountId)));
    }

    // Every member's blocks are checked, not only the leader's
    [Fact]
    public void JoinMatchmakingQueue_MemberBlocked_FailsAndNotQueued()
    {
        long leader = TestIds.Next();
        long member = TestIds.Next();
        DB.Get().AccountDao.CreateAccount(TestAccountHelper.MakeAccount(member, "bob", 1500, 0, "elo"));
        _lobby.Groups.CreateGroup(leader);
        _lobby.Groups.JoinGroup(_lobby.Groups.GetGroupID(leader), member);
        BlockGames(member);
        var (_, conn, registry) = MakeModuleWithRegistry(leader);

        registry.Dispatch(new JoinMatchmakingQueueRequest { GameType = GameType.PvP, RequestId = 9 });

        var response = Assert.IsType<JoinMatchmakingQueueResponse>(Assert.Single(conn.Sent));
        Assert.False(response.Success);
        Assert.Equal("GameModeUnavailable", response.LocalizedFailure.Term);
        Assert.Equal([$"bob#{member} cannot join queue due to a tournament match."], conn.TextSystemMessages);
        Assert.False(_lobby.Groups.IsReady(leader));
        Assert.False(_lobby.Matchmaking.IsQueued(_lobby.Groups.GetPlayerGroup(leader)));
    }

    [Fact]
    public void SetContextualReadyState_Ready_Blocked_NotReady()
    {
        long accountId = TestIds.Next();
        _lobby.Groups.CreateGroup(accountId);
        BlockGames(accountId);
        var (module, conn) = MakeModule(accountId);

        module.SetContextualReadyState(new ContextualReadyState
        {
            ReadyState = ReadyState.Ready,
            GameProcessCode = string.Empty
        });

        Assert.False(_lobby.Groups.IsReady(accountId));
        Assert.Equal(["You cannot ready up due to a tournament match."], conn.TextSystemMessages);
    }

    // A block on something else does not keep the player from readying up
    [Fact]
    public void SetContextualReadyState_Ready_OtherBlocks_IsReady()
    {
        long accountId = TestIds.Next();
        _lobby.Groups.CreateGroup(accountId);
        _lobby.Availability.Block(accountId, "event", "a tournament match", DisableFlags.GroupManagement);
        var (module, conn) = MakeModule(accountId);

        module.SetContextualReadyState(new ContextualReadyState
        {
            ReadyState = ReadyState.Ready,
            GameProcessCode = string.Empty
        });

        Assert.True(_lobby.Groups.IsReady(accountId));
        Assert.Empty(conn.TextSystemMessages);
    }
}
