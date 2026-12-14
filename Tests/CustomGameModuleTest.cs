using CentralServer.BridgeServer;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.GameLifecycle;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="CustomGameModule"/>'s handlers. Each player has a custom game module and the
/// <see cref="GameLifecycleModule"/> that passes it custom game creation, registered as the protocol registers them,
/// and the player's connection joins games through the game lifecycle module, as the protocol's does.
/// Joined to [Collection("ClientNotifierSeam")] because GroupManager state is
/// process-global; serializing avoids cross-talk.
/// </summary>
[Collection("ClientNotifierSeam")]
public class CustomGameModuleTest(ITestOutputHelper output) : EvosTest(output)
{
    private readonly TestLobby _lobby = new();

    private (RecordingClientConnection conn, CapturingRegistry registry) MakeModules(long accountId)
    {
        var conn = _lobby.Connect(accountId);
        var module = _lobby.CustomGameModule(conn);
        var gameLifecycle = _lobby.GameLifecycleModule(conn, module);
        conn.JoinGameHook = game =>
        {
            gameLifecycle.JoinGame(game);
            conn.CurrentGame = gameLifecycle.CurrentGame;
        };
        var registry = new CapturingRegistry();
        module.Register(registry);
        gameLifecycle.Register(registry);
        return (conn, registry);
    }

    // LocalizationPayload does not override Equals, so we compare fields directly.
    private static void AssertLocalization(LocalizationPayload payload, string expectedTerm, string expectedContext)
    {
        Assert.NotNull(payload);
        Assert.Equal(expectedTerm, payload.Term);
        Assert.Equal(expectedContext, payload.Context);
    }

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

    // Registers a login so that the account can be found by the returned handle
    private static string MakeLogin(long accountId)
    {
        DB.Get().LoginDao.Save(new LoginDao.LoginEntry
        {
            AccountId = accountId,
            Username = $"player{accountId}",
            Salt = "",
            Hash = "",
        });
        return $"Player{accountId}#{accountId}";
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

    // Creates a custom game owned by the account and puts the player in it
    private Game JoinNewCustomGame(RecordingClientConnection conn, long owner)
    {
        Game game = CreateCustomGame(owner);
        conn.JoinGame(game);
        return game;
    }

    // Responds the way the client does
    private static void RespondToInvite(CapturingRegistry registry, CustomGameInvite invite, bool accepted)
    {
        registry.Dispatch(new GameInviteConfirmationResponse
        {
            Accepted = accepted,
            GameCreatorAccountId = invite.InviterAccountId,
            InitialRequestId = invite.InitialRequestId,
            ResponseId = invite.InviteId
        });
    }

    private static Team TeamOf(Game game, long accountId)
    {
        return game.TeamInfo.TeamPlayerInfo.Single(p => p.AccountId == accountId).TeamId;
    }

    private static GameInvitationResponse InviteToGame(
        RecordingClientConnection conn,
        CapturingRegistry registry,
        string inviteeHandle)
    {
        registry.Dispatch(new GameInvitationRequest
        {
            RequestId = 12,
            InviteeHandle = inviteeHandle
        });

        return Assert.IsType<GameInvitationResponse>(Assert.Single(conn.Sent));
    }

    // Case 4: BalancedTeamRequest with no game: one BalancedTeamResponse, Success = false.
    [Fact]
    public void BalancedTeamRequest_NoGame_SendsFailedResponse()
    {
        long accountId = TestIds.Next();
        var (conn, registry) = MakeModules(accountId);

        registry.Dispatch(new BalancedTeamRequest
        {
            RequestId = 4,
            Slots = new List<BalanceTeamSlot>()
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<BalancedTeamResponse>(conn.Sent[0]);
        Assert.False(response.Success);
    }

    // Case 7: JoinGameRequest for an unknown process code: failed JoinGameResponse with the
    // failure payload; ResetReadyStateCalls == 1.
    [Fact]
    public void JoinGameRequest_UnknownProcessCode_FailedResponseAndResetReadyState()
    {
        long accountId = TestIds.Next();
        var (conn, registry) = MakeModules(accountId);

        registry.Dispatch(new JoinGameRequest
        {
            RequestId = 7,
            GameServerProcessCode = "no-such-game-xyz",
            AsSpectator = false
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<JoinGameResponse>(conn.Sent[0]);
        Assert.False(response.Success);
        Assert.NotNull(response.LocalizedFailure);
        Assert.Equal(1, conn.ResetReadyStateCalls);
    }

    // Case 8a: GameInvitationRequest while not in a custom game: one failed response, NotInAGame.
    [Fact]
    public void GameInvitationRequest_NotInCustomGame_NotInAGame()
    {
        long accountId = TestIds.Next();
        var (conn, registry) = MakeModules(accountId);

        GameInvitationResponse response = InviteToGame(conn, registry, "someone");

        Assert.False(response.Success);
        Assert.Equal("someone", response.InviteeHandle);
        AssertLocalization(response.LocalizedFailure, "NotInAGame", "Invite");
    }

    // Case 8d: GameInviteConfirmationResponse to an unknown invite: "no longer available" if accepted.
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void GameInviteConfirmationResponse_UnknownInvite(bool accepted, int expectedSystemMessages)
    {
        long accountId = TestIds.Next();
        var (conn, registry) = MakeModules(accountId);

        registry.Dispatch(new GameInviteConfirmationResponse
        {
            ResponseId = -9999,
            Accepted = accepted
        });

        Assert.Empty(conn.Sent);
        Assert.Equal(expectedSystemMessages, conn.SystemMessages.Count);
        if (accepted)
        {
            AssertLocalization(conn.SystemMessages[0], "GameCreatorNoLongerHasAGameForYou", "Invite");
        }
    }

    // A custom game takes in the creator's group, so a member's block refuses it
    [Fact]
    public void CreateGameRequest_CustomWithBlockedMember_FailsNamingMember()
    {
        using var scope = new ClientNotifierScope();
        long accountId = MakeAccount();
        long member = MakeAccount();
        _lobby.Groups.CreateGroup(accountId);
        _lobby.Groups.JoinGroup(_lobby.Groups.GetGroupID(accountId), member);
        _lobby.Availability.Block(member, "event", "a tournament match", DisableFlags.Games);
        var (conn, registry) = MakeModules(accountId);
        try
        {
            registry.Dispatch(new CreateGameRequest
            {
                RequestId = 11,
                GameConfig = new LobbyGameConfig
                {
                    GameType = GameType.Custom,
                    TeamAPlayers = 4,
                    TeamBPlayers = 4,
                    SubTypes = new List<GameSubType> { new GameSubType() }
                }
            });

            var response = Assert.IsType<CreateGameResponse>(Assert.Single(conn.Sent));
            Assert.False(response.Success);
            AssertLocalization(response.LocalizedFailure, "GameModeUnavailable", "Global");
            Assert.Equal([$"Test#{member} cannot join matches due to a tournament match."], conn.TextSystemMessages);
            Assert.Null(_lobby.CustomGames.GetMyGame(accountId));
            Assert.Null(conn.CurrentGame);
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(accountId);
        }
    }

    // A custom game would take a member out of the game they are in
    [Fact]
    public void CreateGameRequest_CustomWithMemberInGame_FailsNamingMember()
    {
        using var scope = new ClientNotifierScope();
        long accountId = MakeAccount();
        long member = MakeAccount();
        _lobby.LogIn(member).InGame = true;
        _lobby.Groups.CreateGroup(accountId);
        _lobby.Groups.JoinGroup(_lobby.Groups.GetGroupID(accountId), member);
        var (conn, registry) = MakeModules(accountId);
        try
        {
            registry.Dispatch(new CreateGameRequest
            {
                RequestId = 11,
                GameConfig = new LobbyGameConfig
                {
                    GameType = GameType.Custom,
                    TeamAPlayers = 4,
                    TeamBPlayers = 4,
                    SubTypes = new List<GameSubType> { new GameSubType() }
                }
            });

            var response = Assert.IsType<CreateGameResponse>(Assert.Single(conn.Sent));
            Assert.False(response.Success);
            AssertLocalization(response.LocalizedFailure, "OtherPlayerInGame", "Invite");
            Assert.False(response.AllowRetry);
            Assert.Empty(conn.TextSystemMessages);
            Assert.Null(_lobby.CustomGames.GetMyGame(accountId));
            Assert.Null(conn.CurrentGame);
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(accountId);
        }
    }

    // A player who joins the creator's group while the game is being created has not been checked: they are neither on
    // its team nor put in it
    [Fact]
    public void CreateGameRequest_PlayerJoinsGroupMeanwhile_GameOfCheckedMembersOnly()
    {
        using var scope = new ClientNotifierScope();
        long accountId = MakeAccount();
        long joiner = MakeAccount();
        RecordingClientConnection conn = _lobby.LogIn(accountId);
        List<Game> joined = [];
        conn.JoinGameHook = joined.Add;
        List<Game> joinerJoined = [];
        _lobby.LogIn(joiner).JoinGameHook = joinerJoined.Add;
        // The group as the creation finds it: the creator alone the first time, with the joiner every time after
        GroupInfo alone = new(TestIds.Next());
        alone.AddPlayer(accountId);
        GroupInfo withJoiner = new(alone.GroupId);
        withJoiner.AddPlayer(accountId);
        withJoiner.AddPlayer(joiner);
        int reads = 0;
        Mock<IGroupRegistry> groups = new();
        groups.Setup(g => g.GetPlayerGroup(accountId)).Returns(() => reads++ == 0 ? alone : withJoiner);
        CustomGameModule module = _lobby.CustomGameModule(conn, groups.Object);
        try
        {
            module.CreateGame(new CreateGameRequest
            {
                RequestId = 11,
                GameConfig = new LobbyGameConfig
                {
                    GameType = GameType.Custom,
                    TeamAPlayers = 4,
                    TeamBPlayers = 4,
                    SubTypes = [new GameSubType()]
                }
            });

            Assert.True(Assert.Single(conn.Sent.OfType<CreateGameResponse>()).Success);
            Game game = _lobby.CustomGames.GetMyGame(accountId);
            Assert.Equal(new[] { accountId }, game.TeamInfo.TeamPlayerInfo.Select(p => p.AccountId));
            Assert.Same(game, Assert.Single(joined));
            Assert.Empty(joinerJoined);
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(accountId);
        }
    }

    [Fact]
    public void JoinGameRequest_Blocked_FailsAndNotInGame()
    {
        using var scope = new ClientNotifierScope();
        long owner = MakeAccount();
        long accountId = MakeAccount();
        Game game = CreateCustomGame(owner);
        _lobby.Availability.Block(accountId, "event", "a tournament match", DisableFlags.Games);
        var (conn, registry) = MakeModules(accountId);
        try
        {
            registry.Dispatch(new JoinGameRequest
            {
                RequestId = 13,
                GameServerProcessCode = game.ProcessCode,
                AsSpectator = false
            });

            var response = Assert.IsType<JoinGameResponse>(Assert.Single(conn.Sent));
            Assert.False(response.Success);
            AssertLocalization(response.LocalizedFailure, "GameModeUnavailable", "Global");
            Assert.Equal(["You cannot join matches due to a tournament match."], conn.TextSystemMessages);
            Assert.Null(conn.CurrentGame);
            Assert.DoesNotContain(game.TeamInfo.TeamPlayerInfo, p => p.AccountId == accountId);
            Assert.Equal(1, conn.ResetReadyStateCalls);
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(owner);
        }
    }

    // Only the owner changes a game's settings and teams: a player who joined it gets a failed response, and the game
    // stays as it was
    [Fact]
    public void GameInfoUpdateRequest_NotOwner_FailsAndGameUnchanged()
    {
        using var scope = new ClientNotifierScope();
        long owner = MakeAccount();
        long accountId = MakeAccount();
        Game game = CreateCustomGame(owner);
        var (conn, registry) = MakeModules(accountId);
        try
        {
            Assert.NotNull(_lobby.CustomGames.JoinGame(accountId, game.ProcessCode, false, out _));

            registry.Dispatch(new GameInfoUpdateRequest
            {
                RequestId = 14,
                GameInfo = game.GameInfo,
                TeamInfo = new LobbyTeamInfo { TeamPlayerInfo = [] }
            });

            var response = Assert.IsType<GameInfoUpdateResponse>(Assert.Single(conn.Sent));
            Assert.False(response.Success);
            Assert.Equal(14, response.ResponseId);
            Assert.Equal(Team.TeamA, TeamOf(game, owner));
            Assert.Equal(Team.TeamA, TeamOf(game, accountId));
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(owner);
        }
    }

    // Case 11: GameInvitationRequest from a custom game checks the invitee.
    [Fact]
    public void GameInvitationRequest_UnknownHandle_PlayerNotFound()
    {
        using var scope = new ClientNotifierScope();
        long accountId = MakeAccount();
        var (conn, registry) = MakeModules(accountId);
        JoinNewCustomGame(conn, accountId);
        try
        {
            GameInvitationResponse response = InviteToGame(conn, registry, "NoSuchPlayer#9999");

            Assert.False(response.Success);
            AssertLocalization(response.LocalizedFailure, "PlayerNotFound", "Invite");
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(accountId);
        }
    }

    [Fact]
    public void GameInvitationRequest_OwnHandle_CantInviteYourself()
    {
        using var scope = new ClientNotifierScope();
        long accountId = MakeAccount();
        string handle = MakeLogin(accountId);
        var (conn, registry) = MakeModules(accountId);
        JoinNewCustomGame(conn, accountId);
        try
        {
            GameInvitationResponse response = InviteToGame(conn, registry, handle);

            Assert.False(response.Success);
            AssertLocalization(response.LocalizedFailure, "CantInviteYourself", "Invite");
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(accountId);
        }
    }

    [Fact]
    public void GameInvitationRequest_OfflineInvitee_PlayerNotFound()
    {
        using var scope = new ClientNotifierScope();
        long accountId = MakeAccount();
        string inviteeHandle = MakeLogin(MakeAccount());
        var (conn, registry) = MakeModules(accountId);
        JoinNewCustomGame(conn, accountId);
        try
        {
            GameInvitationResponse response = InviteToGame(conn, registry, inviteeHandle + "(Dev)");

            Assert.False(response.Success);
            Assert.Equal(inviteeHandle, response.InviteeHandle);
            AssertLocalization(response.LocalizedFailure, "PlayerNotFound", "Invite");
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(accountId);
        }
    }

    [Fact]
    public void GameInvitationRequest_InviterBlocksInvitee_YouAreBlocking()
    {
        using var scope = new ClientNotifierScope();
        long inviteeAccountId = MakeAccount();
        long accountId = MakeAccount(inviteeAccountId);
        var (conn, registry) = MakeModules(accountId);
        JoinNewCustomGame(conn, accountId);
        try
        {
            GameInvitationResponse response = InviteToGame(conn, registry, MakeLogin(inviteeAccountId));

            Assert.False(response.Success);
            AssertLocalization(response.LocalizedFailure, "YouAreBlocking", "Invite");
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(accountId);
        }
    }

    // A blocked inviter is told that the invite was sent
    [Fact]
    public void GameInvitationRequest_InviteeBlocksInviter_ReportsSuccessWithoutInvite()
    {
        using var scope = new ClientNotifierScope();
        long accountId = MakeAccount();
        long inviteeAccountId = MakeAccount(accountId);
        var (conn, registry) = MakeModules(accountId);
        Game game = JoinNewCustomGame(conn, accountId);
        try
        {
            GameInvitationResponse response = InviteToGame(conn, registry, MakeLogin(inviteeAccountId));

            Assert.True(response.Success);
            Assert.Null(response.LocalizedFailure);
            // no pending invite, otherwise this would fail
            Assert.NotNull(_lobby.CustomGames.Invites.Create(accountId, inviteeAccountId, game.ProcessCode, 0));
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(accountId);
        }
    }

    // Case 13: GameInviteConfirmationResponse to a pending invite
    [Fact]
    public void GameInviteConfirmationResponse_Accepted_JoinsGame()
    {
        using var scope = new ClientNotifierScope();
        long owner = MakeAccount();
        long accountId = MakeAccount();
        var (conn, registry) = MakeModules(accountId);
        Game game = CreateCustomGame(owner);
        try
        {
            CustomGameInvite invite = _lobby.CustomGames.Invites.Create(owner, accountId, game.ProcessCode, 5);

            RespondToInvite(registry, invite, true);

            Assert.Same(game, conn.CurrentGame);
            Assert.Equal(Team.TeamA, TeamOf(game, accountId));
            Assert.Equal(1, conn.ResetReadyStateCalls);
            Assert.Empty(conn.SystemMessages);
            Assert.Empty(scope.Notifier.SystemMessages);
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(owner);
        }
    }

    [Fact]
    public void GameInviteConfirmationResponse_AcceptedWithTeamsFull_JoinsAsSpectator()
    {
        using var scope = new ClientNotifierScope();
        long owner = MakeAccount();
        long accountId = MakeAccount();
        var (conn, registry) = MakeModules(accountId);
        Game game = CreateCustomGame(owner, teamPlayers: 1, spectators: 1);
        try
        {
            Assert.NotNull(_lobby.CustomGames.JoinGame(MakeAccount(), game.ProcessCode, false, out _));
            CustomGameInvite invite = _lobby.CustomGames.Invites.Create(owner, accountId, game.ProcessCode, 5);

            RespondToInvite(registry, invite, true);

            Assert.Same(game, conn.CurrentGame);
            Assert.Equal(Team.Spectator, TeamOf(game, accountId));
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(owner);
        }
    }

    [Fact]
    public void GameInviteConfirmationResponse_AcceptedWithGameFull_TellsBoth()
    {
        using var scope = new ClientNotifierScope();
        long owner = MakeAccount();
        long accountId = MakeAccount();
        var (conn, registry) = MakeModules(accountId);
        Game game = CreateCustomGame(owner, teamPlayers: 1);
        try
        {
            Assert.NotNull(_lobby.CustomGames.JoinGame(MakeAccount(), game.ProcessCode, false, out _));
            CustomGameInvite invite = _lobby.CustomGames.Invites.Create(owner, accountId, game.ProcessCode, 5);

            RespondToInvite(registry, invite, true);

            Assert.Null(conn.CurrentGame);
            AssertLocalization(Assert.Single(conn.SystemMessages), "GameCreatorNoLongerHasAGameForYou", "Invite");
            var (inviter, message) = Assert.Single(scope.Notifier.SystemMessages);
            Assert.Equal(owner, inviter);
            AssertLocalization(message, "FailedToJoinGame", "Invite");
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(owner);
        }
    }

    [Fact]
    public void GameInviteConfirmationResponse_Rejected_TellsInviter()
    {
        using var scope = new ClientNotifierScope();
        long owner = MakeAccount();
        long accountId = MakeAccount();
        var (conn, registry) = MakeModules(accountId);
        Game game = CreateCustomGame(owner);
        try
        {
            CustomGameInvite invite = _lobby.CustomGames.Invites.Create(owner, accountId, game.ProcessCode, 5);

            RespondToInvite(registry, invite, false);

            Assert.Null(conn.CurrentGame);
            Assert.Empty(conn.SystemMessages);
            var (inviter, message) = Assert.Single(scope.Notifier.SystemMessages);
            Assert.Equal(owner, inviter);
            AssertLocalization(message, "OtherPlayerRejectedInvite", "Invite");
            Assert.Null(_lobby.CustomGames.Invites.Take(invite.InviteId, accountId));
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(owner);
        }
    }

    [Fact]
    public void GameInviteConfirmationResponse_WrongGameCreator_DoesNotJoin()
    {
        using var scope = new ClientNotifierScope();
        long owner = MakeAccount();
        long accountId = MakeAccount();
        var (conn, registry) = MakeModules(accountId);
        Game game = CreateCustomGame(owner);
        try
        {
            CustomGameInvite invite = _lobby.CustomGames.Invites.Create(owner, accountId, game.ProcessCode, 5);

            registry.Dispatch(new GameInviteConfirmationResponse
            {
                Accepted = true,
                GameCreatorAccountId = owner + 1,
                InitialRequestId = invite.InitialRequestId,
                ResponseId = invite.InviteId
            });

            Assert.Null(conn.CurrentGame);
            AssertLocalization(Assert.Single(conn.SystemMessages), "GameCreatorNoLongerHasAGameForYou", "Invite");
            Assert.Empty(scope.Notifier.SystemMessages);
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(owner);
        }
    }

    [Fact]
    public void GameInviteConfirmationResponse_AcceptedInQueue_DoesNotJoin()
    {
        using var scope = new ClientNotifierScope();
        long owner = MakeAccount();
        long accountId = MakeAccount();
        var (conn, registry) = MakeModules(accountId);
        conn.InQueue = true;
        Game game = CreateCustomGame(owner);
        try
        {
            CustomGameInvite invite = _lobby.CustomGames.Invites.Create(owner, accountId, game.ProcessCode, 5);

            RespondToInvite(registry, invite, true);

            Assert.Null(conn.CurrentGame);
            Assert.DoesNotContain(game.TeamInfo.TeamPlayerInfo, p => p.AccountId == accountId);
            AssertLocalization(Assert.Single(conn.SystemMessages), "OtherPlayerAlreadyQueueing", "Invite");
            var (inviter, message) = Assert.Single(scope.Notifier.SystemMessages);
            Assert.Equal(owner, inviter);
            AssertLocalization(message, "FailedToJoinGame", "Invite");
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(owner);
        }
    }

    // Blocked from games (GameTypeAvailabilityManager) after the invite was sent
    [Fact]
    public void GameInviteConfirmationResponse_AcceptedWhileBlocked_DoesNotJoin()
    {
        using var scope = new ClientNotifierScope();
        long owner = MakeAccount();
        long accountId = MakeAccount();
        var (conn, registry) = MakeModules(accountId);
        Game game = CreateCustomGame(owner);
        try
        {
            CustomGameInvite invite = _lobby.CustomGames.Invites.Create(owner, accountId, game.ProcessCode, 5);
            _lobby.Availability.Block(accountId, "event", "a tournament match", DisableFlags.Games);

            RespondToInvite(registry, invite, true);

            Assert.Null(conn.CurrentGame);
            Assert.DoesNotContain(game.TeamInfo.TeamPlayerInfo, p => p.AccountId == accountId);
            Assert.Equal(["You cannot join matches due to a tournament match."], conn.TextSystemMessages);
            Assert.Empty(conn.SystemMessages);
            var (inviter, message) = Assert.Single(scope.Notifier.SystemMessages);
            Assert.Equal(owner, inviter);
            AssertLocalization(message, "FailedToJoinGame", "Invite");
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(owner);
        }
    }

    // A stale popup clicked after joining a game
    [Fact]
    public void GameInviteConfirmationResponse_AcceptedAfterJoiningGame_NoMessages()
    {
        using var scope = new ClientNotifierScope();
        long owner = MakeAccount();
        long accountId = MakeAccount();
        var (conn, registry) = MakeModules(accountId);
        Game game = CreateCustomGame(owner);
        try
        {
            CustomGameInvite invite = _lobby.CustomGames.Invites.Create(owner, accountId, game.ProcessCode, 5);
            JoinNewCustomGame(conn, accountId);

            RespondToInvite(registry, invite, true);

            Assert.NotSame(game, conn.CurrentGame);
            Assert.Empty(conn.SystemMessages);
            Assert.Empty(scope.Notifier.SystemMessages);
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(owner);
            _lobby.CustomGames.DeleteGame(accountId);
        }
    }
}
