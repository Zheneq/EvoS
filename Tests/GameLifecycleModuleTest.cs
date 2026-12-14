using CentralServer.BridgeServer;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.GameLifecycle;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="GameLifecycleModule"/> state behaviour and handlers.
/// Joined to [Collection("ClientNotifierSeam")] because GroupManager state is
/// process-global; serializing avoids cross-talk.
/// </summary>
[Collection("ClientNotifierSeam")]
public class GameLifecycleModuleTest : EvosTest
{
    private readonly TestLobby _lobby = new();

    public GameLifecycleModuleTest(ITestOutputHelper output) : base(output)
    {
    }

    private (GameLifecycleModule module, RecordingClientConnection conn, CapturingRegistry registry)
        MakeModuleWithRegistry(long accountId)
    {
        var conn = _lobby.Connect(accountId);
        var module = _lobby.GameLifecycleModule(conn);
        var registry = new CapturingRegistry();
        module.Register(registry);
        return (module, conn, registry);
    }

    private (GameLifecycleModule module, RecordingClientConnection conn)
        MakeModule(long accountId)
    {
        var conn = _lobby.Connect(accountId);
        var module = _lobby.GameLifecycleModule(conn);
        return (module, conn);
    }

    // LocalizationPayload does not override Equals, so we compare fields directly.
    private static void AssertLocalization(LocalizationPayload payload, string expectedTerm, string expectedContext)
    {
        Assert.NotNull(payload);
        Assert.Equal(expectedTerm, payload.Term);
        Assert.Equal(expectedContext, payload.Context);
    }

    // Case 1: Fresh module: CurrentGame null, IsInGame() false, PlayerInfo null.
    [Fact]
    public void FreshModule_CurrentGameNull_IsInGameFalse_PlayerInfoNull()
    {
        long accountId = TestIds.Next();
        var (module, _) = MakeModule(accountId);

        Assert.Null(module.CurrentGame);
        Assert.False(module.IsInGame());
        Assert.Null(module.PlayerInfo);
    }

    // Case 2: LeaveGame(null) returns false (null-server log path), no sends.
    [Fact]
    public void LeaveGame_NullGame_ReturnsFalse_NoSends()
    {
        long accountId = TestIds.Next();
        var (module, conn) = MakeModule(accountId);

        bool result = module.LeaveGame(null);

        Assert.False(result);
        Assert.Empty(conn.Sent);
    }

    // Case 3: LeaveGame(someGame) when not in a game — can't construct a Game easily
    // (abstract, heavy deps); dropping this case per plan's drop-and-note clause.

    // Case 5: PreviousGameInfoRequest with no game: one response, PreviousGameInfo == null.
    [Fact]
    public void PreviousGameInfoRequest_NoGame_NullPreviousGameInfo()
    {
        long accountId = TestIds.Next();
        var (_, conn, registry) = MakeModuleWithRegistry(accountId);

        registry.Dispatch(new PreviousGameInfoRequest { RequestId = 5 });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<PreviousGameInfoResponse>(conn.Sent[0]);
        Assert.Null(response.PreviousGameInfo);
    }

    // Case 6: LeaveGameRequest with no current game: LeaveGameResponse (Success = true) +
    // GameStatusNotification (Stopped) + one SendGameUnassignmentNotification call — in that order.
    [Fact]
    public void LeaveGameRequest_NoCurrentGame_SendsThreeResponsesInOrder()
    {
        long accountId = TestIds.Next();
        var (_, conn, registry) = MakeModuleWithRegistry(accountId);

        registry.Dispatch(new LeaveGameRequest { RequestId = 6 });

        Assert.Equal(2, conn.Sent.Count);
        var leaveResponse = Assert.IsType<LeaveGameResponse>(conn.Sent[0]);
        Assert.True(leaveResponse.Success);
        var statusNotification = Assert.IsType<GameStatusNotification>(conn.Sent[1]);
        Assert.Equal(GameStatus.Stopped, statusNotification.GameStatus);
        Assert.Equal(1, conn.GameUnassignmentCalls);
    }

    // Case 8b: RankedLeaderboardOverviewRequest sends exactly one failed response.
    [Fact]
    public void RankedLeaderboardOverviewRequest_SendsOneFailedResponse()
    {
        long accountId = TestIds.Next();
        var (_, conn, registry) = MakeModuleWithRegistry(accountId);

        registry.Dispatch(new RankedLeaderboardOverviewRequest { RequestId = 9 });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<RankedLeaderboardOverviewResponse>(conn.Sent[0]);
        Assert.False(response.Success);
    }

    // Case 8c: CalculateFreelancerStatsRequest sends exactly one failed response.
    [Fact]
    public void CalculateFreelancerStatsRequest_SendsOneFailedResponse()
    {
        long accountId = TestIds.Next();
        var (_, conn, registry) = MakeModuleWithRegistry(accountId);

        registry.Dispatch(new CalculateFreelancerStatsRequest { RequestId = 10 });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<CalculateFreelancerStatsResponse>(conn.Sent[0]);
        Assert.False(response.Success);
    }

    // Case 8e: PlayerPanelUpdatedNotification no-throw.
    [Fact]
    public void PlayerPanelUpdatedNotification_NoThrow()
    {
        long accountId = TestIds.Next();
        var (_, _, registry) = MakeModuleWithRegistry(accountId);

        var ex = Record.Exception(() => registry.Dispatch(new PlayerPanelUpdatedNotification()));

        Assert.Null(ex);
    }

    // Practice reads the selected character from the account
    private static long MakeAccount(params long[] blockedAccounts)
    {
        long accountId = TestIds.Next();
        DB.Get().AccountDao.CreateAccount(new PersistedAccountData
        {
            AccountId = accountId,
            Handle = $"Test#{accountId}",
            AccountComponent = new AccountComponent
            {
                LastCharacter = CharacterType.Archer,
            },
            CharacterData = new Dictionary<CharacterType, PersistedCharacterData>
            {
                { CharacterType.Archer, new PersistedCharacterData(CharacterType.Archer) }
            },
            SocialComponent = new SocialComponent
            {
                BlockedAccounts = new HashSet<long>(blockedAccounts)
            },
        });
        return accountId;
    }

    // Creates a custom game owned by the account. The owner takes a player slot.
    private Game CreateCustomGame(long owner, int teamPlayers = 4, int spectators = 0)
    {
        _lobby.Groups.CreateGroup(owner);
        Game game = _lobby.CustomGames.CreateGame(
            owner,
            [owner],
            new LobbyGameConfig
            {
                TeamAPlayers = teamPlayers,
                TeamBPlayers = teamPlayers,
                Spectators = spectators,
                SubTypes = new List<GameSubType> { new GameSubType() }
            },
            TestSubTypeFiles.Catalog().Get(GameType.Custom),
            out LocalizationPayload error);
        Assert.True(game is not null, error?.ToString());
        return game;
    }

    // Creates a custom game owned by the account and puts the module in it
    private Game JoinNewCustomGame(GameLifecycleModule module, long owner)
    {
        Game game = CreateCustomGame(owner);
        module.JoinGame(game);
        return game;
    }

    private static CreateGameResponse CreateGame(RecordingClientConnection conn, CapturingRegistry registry, GameType gameType)
    {
        registry.Dispatch(new CreateGameRequest
        {
            RequestId = 11,
            GameConfig = new LobbyGameConfig { GameType = gameType }
        });

        return Assert.IsType<CreateGameResponse>(Assert.Single(conn.Sent));
    }

    // Case 9: solo games refuse players in a group.
    [Theory]
    [InlineData(GameType.Tutorial)]
    [InlineData(GameType.Practice)]
    public void CreateGameRequest_SoloGameInGroup_FailedResponse(GameType gameType)
    {
        using var scope = new ClientNotifierScope();
        long accountId = MakeAccount();
        _lobby.Groups.CreateGroup(accountId);
        _lobby.Groups.JoinGroup(_lobby.Groups.GetGroupID(accountId), TestIds.Next());
        var (_, conn, registry) = MakeModuleWithRegistry(accountId);

        CreateGameResponse response = CreateGame(conn, registry, gameType);

        Assert.False(response.Success);
        Assert.Equal("BadGroupSizeForQueue", response.LocalizedFailure.Term);
        Assert.Equal("Matchmaking", response.LocalizedFailure.Context);
        LocalizationPayload.Serializer.Deserialize(
            new MemoryStream(Assert.Single(response.LocalizedFailure.ArgumentsAsBinaryData)),
            out object groupSize);
        Assert.Equal(2, Assert.IsType<LocalizationArg_Int32>(groupSize).m_value);
        Assert.True(response.AllowRetry);
    }

    // Case 10: a solo group passes the group check. No game servers are registered in tests,
    // so the request gets as far as picking a server.
    [Theory]
    [InlineData(GameType.Tutorial, "WaitingForStatus")]
    [InlineData(GameType.Practice, "FailedStartGameServer")]
    public void CreateGameRequest_SoloGameSoloGroup_PassesGroupCheck(GameType gameType, string expectedTerm)
    {
        using var scope = new ClientNotifierScope();
        long accountId = MakeAccount();
        _lobby.Groups.CreateGroup(accountId);
        var (_, conn, registry) = MakeModuleWithRegistry(accountId);

        CreateGameResponse response = CreateGame(conn, registry, gameType);

        Assert.False(response.Success);
        Assert.Equal(expectedTerm, response.LocalizedFailure.Term);
    }

    // Blocked from games (GameTypeAvailabilityManager): every game type, the solo ones included
    [Theory]
    [InlineData(GameType.Custom)]
    [InlineData(GameType.Practice)]
    [InlineData(GameType.Tutorial)]
    public void CreateGameRequest_Blocked_FailsWithReason(GameType gameType)
    {
        using var scope = new ClientNotifierScope();
        long accountId = MakeAccount();
        _lobby.Groups.CreateGroup(accountId);
        _lobby.Availability.Block(accountId, "event", "a tournament match", DisableFlags.Games);
        var (module, conn, registry) = MakeModuleWithRegistry(accountId);
        try
        {
            CreateGameResponse response = CreateGame(conn, registry, gameType);

            Assert.False(response.Success);
            AssertLocalization(response.LocalizedFailure, "GameModeUnavailable", "Global");
            Assert.Equal(["You cannot create matches due to a tournament match."], conn.TextSystemMessages);
            Assert.Null(module.CurrentGame);
            Assert.Empty(conn.AssignedGames);
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(accountId);
        }
    }

    // Case 12: joining a game drops the player's pending invites
    [Fact]
    public void JoinGame_DropsPendingInvites()
    {
        using var scope = new ClientNotifierScope();
        long accountId = MakeAccount();
        var (module, _) = MakeModule(accountId);
        CustomGameInvite invite = _lobby.CustomGames.Invites.Create(TestIds.Next(), accountId, "CustomGame-other", 1);
        Assert.NotNull(invite);

        JoinNewCustomGame(module, accountId);
        try
        {
            Assert.Null(_lobby.CustomGames.Invites.Take(invite.InviteId, accountId));
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(accountId);
        }
    }
}
