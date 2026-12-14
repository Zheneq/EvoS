using CentralServer.BridgeServer;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.Gamemode;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for joining custom games through <see cref="CustomGameManager"/>.
/// Joined to [Collection("ClientNotifierSeam")] because it replaces the process-global client notifier
/// and uses process-global GroupManager state.
/// </summary>
[Collection("ClientNotifierSeam")]
public class CustomGameManagerTest(ITestOutputHelper output) : EvosTest(output)
{
    private readonly TestLobby _lobby = new();

    private static long MakeAccount()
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
        });
        return accountId;
    }

    // A 1v1 game with one spectator slot. The owner takes a player slot.
    private Game CreateGame(long owner)
    {
        _lobby.Groups.CreateGroup(owner);
        Game game = _lobby.CustomGames.CreateGame(
            owner,
            [owner],
            new LobbyGameConfig
            {
                TeamAPlayers = 1,
                TeamBPlayers = 1,
                Spectators = 1,
                SubTypes = [new GameSubType()],
            },
            TestSubTypeFiles.Catalog().Get(GameType.Custom),
            out LocalizationPayload error);
        Assert.True(game is not null, error?.ToString());
        return game;
    }

    private static Team TeamOf(Game game, long accountId) => game.TeamInfo.TeamPlayerInfo.Single(p => p.AccountId == accountId).TeamId;

    [Fact]
    public void JoinGameAsInvitee_TakesPlayerSlotThenSpectatorSlot()
    {
        using var scope = new ClientNotifierScope();
        long owner = MakeAccount();
        long player = MakeAccount();
        long spectator = MakeAccount();
        long extra = MakeAccount();
        Game game = CreateGame(owner);
        try
        {
            Assert.Same(game, _lobby.CustomGames.JoinGameAsInvitee(player, game.ProcessCode, out LocalizationPayload failure));
            Assert.Null(failure);
            Assert.Equal(Team.TeamB, TeamOf(game, player));

            Assert.Same(game, _lobby.CustomGames.JoinGameAsInvitee(spectator, game.ProcessCode, out failure));
            Assert.Null(failure);
            Assert.Equal(Team.Spectator, TeamOf(game, spectator));

            Assert.Null(_lobby.CustomGames.JoinGameAsInvitee(extra, game.ProcessCode, out failure));
            Assert.Equal("GameCreatorNoLongerHasAGameForYou", failure.Term);
            Assert.Equal("Invite", failure.Context);
            Assert.DoesNotContain(game.TeamInfo.TeamPlayerInfo, p => p.AccountId == extra);
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(owner);
        }
    }

    [Fact]
    public void JoinGame_FullTeams_DoesNotFallBackToSpectator()
    {
        using var scope = new ClientNotifierScope();
        long owner = MakeAccount();
        long player = MakeAccount();
        long extra = MakeAccount();
        Game game = CreateGame(owner);
        try
        {
            Assert.NotNull(_lobby.CustomGames.JoinGame(player, game.ProcessCode, false, out _));

            Assert.Null(_lobby.CustomGames.JoinGame(extra, game.ProcessCode, false, out LocalizationPayload failure));
            Assert.Equal("GameCreatorNoLongerHasAGameForYou", failure.Term);
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(owner);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("no-such-game-xyz")]
    public void JoinGameAsInvitee_UnknownGame_NoLongerAvailable(string processCode)
    {
        Assert.Null(_lobby.CustomGames.JoinGameAsInvitee(TestIds.Next(), processCode, out LocalizationPayload failure));
        Assert.Equal("GameCreatorNoLongerHasAGameForYou", failure.Term);
        Assert.Equal("Invite", failure.Context);
    }

    [Fact]
    public void DeleteGame_RemovesItsInvites()
    {
        using var scope = new ClientNotifierScope();
        long owner = MakeAccount();
        long invitee = TestIds.Next();
        Game game = CreateGame(owner);
        CustomGameInvite invite;
        try
        {
            invite = _lobby.CustomGames.Invites.Create(owner, invitee, game.ProcessCode, 1);
            Assert.NotNull(invite);
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(owner);
        }

        Assert.Null(_lobby.CustomGames.Invites.Take(invite.InviteId, invitee));
    }

    // ---- Concurrency ----

    // Games are created while others are looked up and listed (each creation lists them too): no read meets the
    // dictionaries mid-change, which would throw at the creator, who would then get no CreateGameResponse
    [Fact]
    public void ParallelCreateAndRead_NoThrow()
    {
        using var scope = new ClientNotifierScope();
        long[] owners = Enumerable.Range(0, 200).Select(_ => MakeAccount()).ToArray();
        foreach (long owner in owners)
        {
            _lobby.Groups.CreateGroup(owner);
        }
        SubTypeSnapshot subTypes = _lobby.SubTypes.Get(GameType.Custom);
        try
        {
            Parallel.ForEach(owners, owner => Parallel.Invoke(
                () => Assert.NotNull(_lobby.CustomGames.CreateGame(
                    owner,
                    [owner],
                    new LobbyGameConfig { TeamAPlayers = 1, TeamBPlayers = 1, SubTypes = [new GameSubType()] },
                    subTypes,
                    out _)),
                () => _lobby.CustomGames.GetMyGame(owner),
                () => _lobby.CustomGames.JoinGame(TestIds.Next(), $"CustomGame-{owner}", false, out _),
                () => _lobby.CustomGames.Subscribe(_lobby.Connect(TestIds.Next()))));

            Assert.All(owners, owner => Assert.NotNull(_lobby.CustomGames.GetMyGame(owner)));
        }
        finally
        {
            foreach (long owner in owners)
            {
                _lobby.CustomGames.DeleteGame(owner);
            }
        }
    }
}
