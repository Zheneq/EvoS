using System.Net;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Queue selection and ready state, which the group registry keeps: the game type and each member's ready
/// flag on the group, each player's requested sub type mask per game type for the session.
/// Joined to [Collection("ClientNotifierSeam")] because group, session and queue state is process-global.
/// Players who need to be online (sub type filtering and queueing look for the leader's connection) log in
/// through the global session manager with a <see cref="RecordingClientConnection"/>.
/// </summary>
[Collection("ClientNotifierSeam")]
public class QueueSelectionStateTest(ITestOutputHelper output) : EvosTest(output)
{
    private readonly TestLobby _lobby = new();

    private sealed class CapturingRegistry : IHandlerRegistry
    {
        private readonly Dictionary<Type, Action<WebSocketMessage>> _handlers = new();

        void IHandlerRegistry.Register<T>(Action<T> handler)
        {
            _handlers[typeof(T)] = msg => handler((T)msg);
        }

        public void Dispatch<T>(T message) where T : WebSocketMessage
        {
            _handlers[typeof(T)](message);
        }
    }

    // GetGroupInfo needs the account's last character
    private static long MakeAccount(long accountId)
    {
        PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"queue{accountId}", 1500, 0, "elo");
        account.AccountComponent.LastCharacter = CharacterType.Archer;
        account.CharacterData = new Dictionary<CharacterType, PersistedCharacterData>
        {
            { CharacterType.Archer, new PersistedCharacterData(CharacterType.Archer) }
        };
        DB.Get().AccountDao.CreateAccount(account);
        return accountId;
    }

    // Logs in the way the directory server (CreateSession) and LoginModule (OnPlayerConnect) do
    private RecordingClientConnection Login(long accountId)
    {
        LobbySessionInfo session = _lobby.Sessions.CreateSession(accountId, null, IPAddress.Loopback, hasLiveGame: false);
        RecordingClientConnection conn = _lobby.Connect(accountId);
        _lobby.Sessions.OnPlayerConnect(conn, new RegisterGameClientRequest
        {
            SessionInfo = new LobbySessionInfo { AccountId = accountId, SessionToken = session.SessionToken }
        });
        return conn;
    }

    private GroupInfo FormGroup(long leader, long member)
    {
        long groupId = _lobby.Groups.GetGroupID(leader);
        _lobby.Groups.JoinGroup(groupId, member);
        return _lobby.Groups.GetGroup(groupId);
    }

    private void SelectSubTypes(IClientConnection conn, GameType gameType, ushort mask)
    {
        CapturingRegistry registry = new();
        _lobby.MatchmakingModule(conn).Register(registry);
        registry.Dispatch(new SetGameSubTypeRequest { gameType = gameType, SubTypeMask = mask });
    }

    private void SetReady(IClientConnection conn, bool ready)
    {
        _lobby.MatchmakingModule(conn).SetContextualReadyState(new ContextualReadyState
        {
            ReadyState = ready ? ReadyState.Ready : ReadyState.Unknown,
            GameProcessCode = string.Empty
        });
    }

    [Fact]
    public void RequestedSubTypeMask_SurvivesBeingInAGroup()
    {
        long leader = MakeAccount(9_300_001);
        long member = MakeAccount(9_300_002);
        RecordingClientConnection leaderConn = Login(leader);
        RecordingClientConnection memberConn = Login(member);
        // Practice has no queue to filter the masks by, so the group's mask is exactly the requested one
        _lobby.Groups.SetGameType(leader, GameType.Practice);
        _lobby.Groups.SetGameType(member, GameType.Practice);
        SelectSubTypes(leaderConn, GameType.Practice, 3);
        SelectSubTypes(memberConn, GameType.Practice, 5);
        Assert.Equal(5, _lobby.Groups.GetPlayerGroup(member).SubTypeMask);

        GroupInfo group = FormGroup(leader, member);
        Assert.Equal(3, group.SubTypeMask);

        _lobby.Groups.CreateGroup(member);

        GroupInfo soloGroup = _lobby.Groups.GetPlayerGroup(member);
        Assert.NotEqual(group.GroupId, soloGroup.GroupId);
        Assert.Equal(5, soloGroup.SubTypeMask);
        Assert.Equal(3, group.SubTypeMask);
    }

    // The member's last selection was for another game type; leaving puts them in the group's game type, and the
    // client does not send its selection for it again, so the server must have kept it
    [Fact]
    public void MemberLeaves_SoloGroupHasTheirSelectionForGroupsGameType()
    {
        long leader = MakeAccount(9_300_151);
        long member = MakeAccount(9_300_152);
        RecordingClientConnection leaderConn = Login(leader);
        RecordingClientConnection memberConn = Login(member);
        // Practice and Custom have no queue to filter the masks by
        _lobby.Groups.SetGameType(leader, GameType.Practice);
        SelectSubTypes(leaderConn, GameType.Practice, 3);
        SelectSubTypes(memberConn, GameType.Practice, 6);
        _lobby.Groups.SetGameType(member, GameType.Custom);
        SelectSubTypes(memberConn, GameType.Custom, 5);
        Assert.Equal(5, _lobby.Groups.GetPlayerGroup(member).SubTypeMask);
        FormGroup(leader, member);

        _lobby.Groups.CreateGroup(member);

        GroupInfo soloGroup = _lobby.Groups.GetPlayerGroup(member);
        Assert.Equal(GameType.Practice, soloGroup.SelectedGameType);
        Assert.Equal(6, soloGroup.SubTypeMask);
    }

    [Fact]
    public void GameTypeChange_AppliesLeadersSelectionForNewGameType()
    {
        long leader = MakeAccount(9_300_161);
        long member = MakeAccount(9_300_162);
        RecordingClientConnection leaderConn = Login(leader);
        Login(member);
        // Practice and Custom have no queue to filter the masks by
        _lobby.Groups.SetGameType(leader, GameType.Practice);
        SelectSubTypes(leaderConn, GameType.Practice, 6);
        GroupInfo group = FormGroup(leader, member);
        Assert.Equal(6, group.SubTypeMask);
        // As when the player switches game types: the selection for the new one comes before the game type
        SelectSubTypes(leaderConn, GameType.Custom, 5);
        Assert.Equal(6, group.SubTypeMask);
        leaderConn.GroupRefreshes.Clear();

        _lobby.Groups.SetGameType(leader, GameType.Custom);

        Assert.Equal(5, group.SubTypeMask);
        Assert.Equal([true], leaderConn.GroupRefreshes); // the members are told, with a ready state reset
        _lobby.Groups.SetGameType(leader, GameType.Practice);
        Assert.Equal(6, group.SubTypeMask);
    }

    // Clients, the leader's too, show the game type a group update brings, so one must come whether or not the sub
    // type mask changes. Here it does not: the leader selected no sub types, and no queue filters the default.
    [Fact]
    public void GameTypeChange_MaskUnchanged_MembersTold()
    {
        long leader = MakeAccount(9_300_231);
        long member = MakeAccount(9_300_232);
        RecordingClientConnection leaderConn = Login(leader);
        Login(member);
        // Practice and Custom have no queue to filter the masks by
        _lobby.Groups.SetGameType(leader, GameType.Practice);
        GroupInfo group = FormGroup(leader, member);
        ushort mask = group.SubTypeMask;
        leaderConn.GroupRefreshes.Clear();

        Assert.True(_lobby.Groups.SetGameType(leader, GameType.Custom));

        Assert.Equal(mask, group.SubTypeMask);
        Assert.Equal([true], leaderConn.GroupRefreshes); // the members are told, with a ready state reset
    }

    [Fact]
    public void OnGameTypeChanged_RaisedOnlyWhenItChanges()
    {
        long accountId = MakeAccount(9_300_171);
        _lobby.Groups.CreateGroup(accountId);
        long groupId = _lobby.Groups.GetGroupID(accountId);
        int raised = 0;

        // Tests in other collections may change their own groups concurrently
        void OnGameTypeChanged(GroupInfo group)
        {
            if (group.GroupId == groupId)
            {
                raised++;
            }
        }

        _lobby.Groups.OnGameTypeChanged += OnGameTypeChanged;
        try
        {
            _lobby.Groups.SetGameType(accountId, GroupInfo.DefaultGameType);
            Assert.Equal(0, raised);

            _lobby.Groups.SetGameType(accountId, GameType.Coop);
            Assert.Equal(1, raised);
        }
        finally
        {
            _lobby.Groups.OnGameTypeChanged -= OnGameTypeChanged;
        }
    }

    [Fact]
    public void SetGameSubTypeRequest_ByMember_KeepsTheirMaskButNotTheGroups()
    {
        long leader = MakeAccount(9_300_011);
        long member = MakeAccount(9_300_012);
        RecordingClientConnection leaderConn = Login(leader);
        RecordingClientConnection memberConn = Login(member);
        _lobby.Groups.SetGameType(leader, GameType.Practice);
        SelectSubTypes(leaderConn, GameType.Practice, 3);
        GroupInfo group = FormGroup(leader, member);
        Assert.Equal(3, group.SubTypeMask);

        SelectSubTypes(memberConn, GameType.Practice, 5);

        Assert.Equal(5, _lobby.Groups.GetRequestedSubTypeMask(member, GameType.Practice));
        Assert.Equal(3, group.SubTypeMask);
    }

    // Nobody is online: the game type is the group's, not read from anyone's connection
    [Fact]
    public void LeaderSelectsGameType_EveryMemberReportsIt()
    {
        long leader = MakeAccount(9_300_021);
        long member = MakeAccount(9_300_022);
        _lobby.Groups.CreateGroup(leader);
        FormGroup(leader, member);
        RecordingClientConnection leaderConn = _lobby.Connect(leader);
        CapturingRegistry registry = new();
        _lobby.GroupModule(leaderConn).Register(registry);

        registry.Dispatch(new PlayerGroupInfoUpdateRequest { GameType = GameType.Coop, RequestId = 1 });

        Assert.True(Assert.IsType<PlayerGroupInfoUpdateResponse>(Assert.Single(leaderConn.Sent)).Success);
        Assert.Equal(GameType.Coop, _lobby.Groups.GetGroupInfo(leader).SelectedQueueType);
        Assert.Equal(GameType.Coop, _lobby.Groups.GetGroupInfo(member).SelectedQueueType);
    }

    [Fact]
    public void MemberSelectsGameType_NotTheLeader()
    {
        long leader = MakeAccount(9_300_031);
        long member = MakeAccount(9_300_032);
        _lobby.Groups.CreateGroup(leader);
        GroupInfo group = FormGroup(leader, member);
        RecordingClientConnection memberConn = _lobby.Connect(member);
        CapturingRegistry registry = new();
        _lobby.GroupModule(memberConn).Register(registry);

        registry.Dispatch(new PlayerGroupInfoUpdateRequest { GameType = GameType.Coop, RequestId = 1 });

        Assert.False(Assert.IsType<PlayerGroupInfoUpdateResponse>(Assert.Single(memberConn.Sent)).Success);
        Assert.Equal(GroupInfo.DefaultGameType, group.SelectedGameType);
    }

    // The handlers check leadership before they call SetGameType, and a player may have joined another group in
    // between (a leader accepting their join request moves them), so SetGameType checks it again under the lock
    [Fact]
    public void SetGameType_ByMember_RejectedAndGroupKeepsItsGameType()
    {
        long leader = MakeAccount(9_300_191);
        long member = MakeAccount(9_300_192);
        _lobby.Groups.CreateGroup(leader);
        GroupInfo group = FormGroup(leader, member);

        Assert.False(_lobby.Groups.SetGameType(member, GameType.Coop));

        Assert.Equal(GroupInfo.DefaultGameType, group.SelectedGameType);
        Assert.True(_lobby.Groups.SetGameType(leader, GameType.Coop));
        Assert.Equal(GameType.Coop, group.SelectedGameType);
    }

    [Fact]
    public void MemberLeaves_SoloGroupHasGroupsGameType()
    {
        long leader = MakeAccount(9_300_041);
        long member = MakeAccount(9_300_042);
        _lobby.Groups.CreateGroup(leader);
        FormGroup(leader, member);
        _lobby.Groups.SetGameType(leader, GameType.Coop);

        _lobby.Groups.CreateGroup(member);

        Assert.Equal(GameType.Coop, _lobby.Groups.GetPlayerGroup(member).SelectedGameType);
        Assert.Equal(GameType.Coop, _lobby.Groups.GetGroupInfo(member).SelectedQueueType);
    }

    // A kicked player goes straight into a solo group, which keeps the group's game type
    [Fact]
    public void MemberKicked_SoloGroupHasGroupsGameType()
    {
        long leader = MakeAccount(9_300_051);
        long member = MakeAccount(9_300_052);
        _lobby.Groups.CreateGroup(leader);
        GroupInfo group = FormGroup(leader, member);
        _lobby.Groups.SetGameType(leader, GameType.Coop);

        Assert.True(_lobby.Groups.KickMember(group.GroupId, member));

        GroupInfo soloGroup = _lobby.Groups.GetPlayerGroup(member);
        Assert.NotEqual(group.GroupId, soloGroup.GroupId);
        Assert.Equal(GameType.Coop, soloGroup.SelectedGameType);
        Assert.Equal(GameType.Coop, _lobby.Groups.GetGroupInfo(member).SelectedQueueType);
    }

    [Fact]
    public void JoiningGroup_TakesGroupsGameType()
    {
        long leader = MakeAccount(9_300_061);
        long member = MakeAccount(9_300_062);
        _lobby.Groups.CreateGroup(leader);
        _lobby.Groups.CreateGroup(member);
        _lobby.Groups.SetGameType(member, GameType.Coop);

        FormGroup(leader, member);

        Assert.Equal(GroupInfo.DefaultGameType, _lobby.Groups.GetGroupInfo(member).SelectedQueueType);
    }

    [Fact]
    public void NoGroup_GameTypeNone()
    {
        long accountId = MakeAccount(9_300_071);

        Assert.Equal(GameType.None, _lobby.Groups.GetGroupInfo(accountId).SelectedQueueType);
    }

    [Fact]
    public void Login_StartsWithDefaultSelection()
    {
        long accountId = MakeAccount(9_300_081);
        Login(accountId);
        Assert.Equal(GameType.PvP, _lobby.Groups.GetPlayerGroup(accountId).SelectedGameType);
        _lobby.Groups.SetGameType(accountId, GameType.Coop);
        _lobby.Groups.SetRequestedSubTypeMask(accountId, GameType.Coop, 5);

        Login(accountId);

        Assert.Equal(GameType.PvP, _lobby.Groups.GetPlayerGroup(accountId).SelectedGameType);
        Assert.Equal(1, _lobby.Groups.GetRequestedSubTypeMask(accountId, GameType.Coop));
    }

    [Fact]
    public void Relogin_FromGroup_StartsWithDefaultGameType()
    {
        long leader = MakeAccount(9_300_091);
        long member = MakeAccount(9_300_092);
        Login(leader);
        Login(member);
        FormGroup(leader, member);
        _lobby.Groups.SetGameType(leader, GameType.Coop);

        Login(member);

        Assert.Equal(GameType.PvP, _lobby.Groups.GetPlayerGroup(member).SelectedGameType);
    }

    [Fact]
    public void AllMembersReady_GroupQueued_OneUnreadies_GroupDequeued()
    {
        long leader = MakeAccount(9_300_101);
        long member = MakeAccount(9_300_102);
        RecordingClientConnection leaderConn = Login(leader);
        RecordingClientConnection memberConn = Login(member);
        GroupInfo group = FormGroup(leader, member);
        try
        {
            SetReady(leaderConn, true);
            Assert.False(_lobby.Matchmaking.IsQueued(group));
            Assert.True(_lobby.Groups.GetGroupInfo(member).Members.Single(m => m.AccountID == leader).IsReady);

            SetReady(memberConn, true);
            Assert.True(_lobby.Matchmaking.IsQueued(group));

            SetReady(memberConn, false);
            Assert.False(_lobby.Matchmaking.IsQueued(group));
            Assert.False(group.IsReady(member));
        }
        finally
        {
            _lobby.Matchmaking.RemoveGroupFromQueue(group, true);
        }
    }

    private JoinMatchmakingQueueResponse JoinQueue(RecordingClientConnection conn, GameType gameType)
    {
        CapturingRegistry registry = new();
        _lobby.MatchmakingModule(conn).Register(registry);
        registry.Dispatch(new JoinMatchmakingQueueRequest { GameType = gameType, RequestId = 1 });
        return conn.Sent.OfType<JoinMatchmakingQueueResponse>().Single();
    }

    // A request may name a game type other than the group's: the stock client names the one it shows, which is the
    // group's, but nothing makes another client do so. The group takes it, so that it is in the queue of its own game
    // type, with the sub types its leader selected for it: here vs bots, which in the PvP selection's place would
    // have been the first Coop sub type, vs humans.
    [Fact]
    public void JoinQueueRequest_ForAnotherGameType_GroupTakesIt()
    {
        long accountId = MakeAccount(9_300_201);
        RecordingClientConnection conn = Login(accountId);
        GroupInfo group = _lobby.Groups.GetPlayerGroup(accountId);
        Assert.Equal(GameType.PvP, group.SelectedGameType);
        ushort vsBots = 1 << 1; // SingleGroupVsBots, the second Coop sub type
        SelectSubTypes(conn, GameType.Coop, vsBots);
        try
        {
            Assert.True(JoinQueue(conn, GameType.Coop).Success);

            Assert.Equal(GameType.Coop, group.SelectedGameType);
            Assert.True(_lobby.Matchmaking.GetQueue(GameType.Coop).IsQueued(group.GroupId));
            Assert.False(_lobby.Matchmaking.GetQueue(GameType.PvP).IsQueued(group.GroupId));
            Assert.Equal(vsBots, group.SubTypeMask);
        }
        finally
        {
            _lobby.Matchmaking.RemoveGroupFromQueue(group, true);
        }
    }

    // Ranked is a queueable game type, but the server has no queue for it
    [Fact]
    public void JoinQueueRequest_GameTypeWithoutQueue_RejectedAndGameTypeKept()
    {
        long accountId = MakeAccount(9_300_211);
        RecordingClientConnection conn = Login(accountId);
        GroupInfo group = _lobby.Groups.GetPlayerGroup(accountId);

        Assert.False(JoinQueue(conn, GameType.Ranked).Success);

        Assert.Equal(GameType.PvP, group.SelectedGameType);
        Assert.False(_lobby.Matchmaking.IsQueued(group));
        Assert.False(group.IsReady(accountId));
    }

    // Practice has no queue. The client selects it, readies up the way ClientGameManager.UpdateReadyState does (the
    // ready state and bot difficulties, with the game type the client shows, as in every PlayerInfoUpdateRequest),
    // and once that is acknowledged sends a CreateGameRequest (PracticeManager). Readying up leaves the player ready
    // and the group out of every queue.
    [Fact]
    public void PracticeReadyUp_ReadyAndNotQueued()
    {
        long accountId = MakeAccount(9_300_221);
        RecordingClientConnection conn = Login(accountId);
        GroupInfo group = _lobby.Groups.GetPlayerGroup(accountId);
        CapturingRegistry registry = new();
        _lobby.CharacterModule(conn).Register(registry);
        using LogCapture log = new();

        registry.Dispatch(new PlayerInfoUpdateRequest
        {
            RequestId = 1,
            PlayerInfoUpdate = new LobbyPlayerInfoUpdate { CharacterType = CharacterType.Archer },
            GameType = GameType.Practice
        });
        registry.Dispatch(new PlayerInfoUpdateRequest
        {
            RequestId = 2,
            PlayerInfoUpdate = new LobbyPlayerInfoUpdate
            {
                ContextualReadyState = new ContextualReadyState { ReadyState = ReadyState.Ready },
                AllyDifficulty = BotDifficulty.Medium,
                EnemyDifficulty = BotDifficulty.Medium
            },
            GameType = GameType.Practice
        });

        Assert.Equal(GameType.Practice, group.SelectedGameType);
        Assert.True(group.IsReady(accountId));
        Assert.False(_lobby.Matchmaking.IsQueued(group));
        List<PlayerInfoUpdateResponse> responses = conn.Sent.OfType<PlayerInfoUpdateResponse>().ToList();
        Assert.Equal(2, responses.Count);
        Assert.All(responses, response => Assert.True(response.Success));
        Assert.Empty(log.ErrorsAbout(accountId));
    }

    // What LobbyServerProtocol.HandleClose does: the session is kept as disconnected, and its end takes the player
    // out of their group
    [Fact]
    public void MemberDisconnects_ReadyFlagCleared()
    {
        long leader = MakeAccount(9_300_111);
        long member = MakeAccount(9_300_112);
        Login(leader);
        RecordingClientConnection memberConn = Login(member);
        GroupInfo group = FormGroup(leader, member);
        SetReady(memberConn, true);
        Assert.True(group.IsReady(member));

        _lobby.Sessions.OnPlayerDisconnect(memberConn);

        Assert.Equal(new[] { leader }, group.Members);
        Assert.False(group.IsReady(member));
        Assert.False(_lobby.Groups.IsReady(member));
        Login(member);
        Assert.False(_lobby.Groups.IsReady(member));
    }

    [Fact]
    public void JoiningGroup_Unreadies()
    {
        long leader = MakeAccount(9_300_121);
        long member = MakeAccount(9_300_122);
        _lobby.Groups.CreateGroup(leader);
        _lobby.Groups.CreateGroup(member);
        _lobby.Groups.SetReady(member, true);
        Assert.True(_lobby.Groups.IsReady(member));

        GroupInfo group = FormGroup(leader, member);

        Assert.False(_lobby.Groups.IsReady(member));
        Assert.False(group.IsReady(member));
    }

    [Fact]
    public void LeavingGroup_Unreadies()
    {
        long leader = MakeAccount(9_300_131);
        long member = MakeAccount(9_300_132);
        _lobby.Groups.CreateGroup(leader);
        GroupInfo group = FormGroup(leader, member);
        _lobby.Groups.SetReady(member, true);
        Assert.True(group.IsReady(member));

        _lobby.Groups.CreateGroup(member);

        Assert.False(_lobby.Groups.IsReady(member));
        Assert.False(group.IsReady(member));
    }

    // Online players, where the connection used to clear the flag as well: the group manager does it alone
    [Fact]
    public void OnlineMemberJoinsLeavesAndRejoins_NeverReady()
    {
        long leader = MakeAccount(9_300_181);
        long member = MakeAccount(9_300_182);
        Login(leader);
        Login(member);
        _lobby.Groups.SetReady(member, true);
        Assert.True(_lobby.Groups.IsReady(member));

        GroupInfo group = FormGroup(leader, member);
        Assert.False(group.IsReady(member));

        _lobby.Groups.SetReady(member, true);
        Assert.True(group.IsReady(member));
        _lobby.Groups.CreateGroup(member);
        Assert.False(_lobby.Groups.IsReady(member));

        _lobby.Groups.SetReady(member, true);
        _lobby.Groups.JoinGroup(group.GroupId, member);
        Assert.False(group.IsReady(member));
    }

    [Fact]
    public void NoGroup_CannotBeReady()
    {
        long accountId = MakeAccount(9_300_141);

        _lobby.Groups.SetReady(accountId, true);

        Assert.False(_lobby.Groups.IsReady(accountId));
    }
}
