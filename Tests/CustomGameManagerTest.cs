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

    // A game with one spectator slot, 1v1 unless the test asks for bigger teams. The owner takes a player slot.
    private Game CreateGame(long owner, int teamPlayers = 1)
    {
        _lobby.Groups.CreateGroup(owner);
        Game game = _lobby.CustomGames.CreateGame(
            owner,
            [owner],
            new LobbyGameConfig
            {
                TeamAPlayers = teamPlayers,
                TeamBPlayers = teamPlayers,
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

    // The client, the draft and the game server tell the slots apart by their ids
    [Fact]
    public void JoinGame_AfterAnotherPlayerLeft_IdsUnique()
    {
        using var scope = new ClientNotifierScope();
        long owner = MakeAccount();
        long first = MakeAccount();
        long second = MakeAccount();
        long third = MakeAccount();
        Game game = CreateGame(owner, teamPlayers: 2);
        try
        {
            Assert.NotNull(_lobby.CustomGames.JoinGame(first, game.ProcessCode, false, out _));
            Assert.NotNull(_lobby.CustomGames.JoinGame(second, game.ProcessCode, false, out _));
            game.OnPlayerDisconnectedFromLobby(first);
            Assert.NotNull(_lobby.CustomGames.JoinGame(third, game.ProcessCode, false, out _));

            Assert.Equal([owner, second, third], game.GetPlayers());
            Assert.Equal([1, 3, 4], game.TeamInfo.TeamPlayerInfo.Select(p => p.PlayerId));
        }
        finally
        {
            _lobby.CustomGames.DeleteGame(owner);
        }
    }

    // ---- Concurrency ----

    // Each player who joins takes a slot of their own, and those there is no slot for are refused
    [Fact]
    public void ParallelJoins_NoMoreThanTheSlots()
    {
        using var scope = new ClientNotifierScope();
        long[] joiners = Enumerable.Range(0, 10).Select(_ => MakeAccount()).ToArray();
        for (int round = 0; round < 50; round++)
        {
            long owner = MakeAccount();
            Game game = CreateGame(owner, teamPlayers: 4);
            try
            {
                using Barrier barrier = new(joiners.Length);
                int joined = 0;
                Thread[] threads = joiners.Select(joiner => new Thread(() =>
                {
                    barrier.SignalAndWait();
                    if (_lobby.CustomGames.JoinGame(joiner, game.ProcessCode, false, out _) is not null)
                    {
                        Interlocked.Increment(ref joined);
                    }
                })).ToArray();
                foreach (Thread thread in threads)
                {
                    thread.Start();
                }
                foreach (Thread thread in threads)
                {
                    thread.Join();
                }

                Assert.Equal(7, joined);
                Assert.Equal(4, game.TeamInfo.TeamAPlayerInfo.Count());
                Assert.Equal(4, game.TeamInfo.TeamBPlayerInfo.Count());
                Assert.Equal(Enumerable.Range(1, 8), game.TeamInfo.TeamPlayerInfo.Select(p => p.PlayerId));
            }
            finally
            {
                _lobby.CustomGames.DeleteGame(owner);
            }
        }
    }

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
