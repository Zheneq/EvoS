using CentralServer.LobbyServer.Gamemode;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.CustomGames;
using CharacterManager = EvoS.DirectoryServer.Character.CharacterManager;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for a player leaving a custom game (<c>CustomGame.OnPlayerLeft</c>), through <c>LeaveGameRequest</c>
/// (<c>DisconnectPlayer</c>) or a closing socket (<c>OnPlayerDisconnectedFromLobby</c>): in its lobby, after it has
/// started and after launch. The game is a 1v1 with a spectator, with no server; its status is set by hand. The
/// players log in to the process-wide session registry, which the game reads, their accounts are in <c>DB.Get()</c>
/// and the owner's group is in the global group registry, so each test uses accounts of its own.
/// Joined to [Collection("ClientNotifierSeam")]: the game notifies its players through the global notifier.
/// </summary>
[Collection("ClientNotifierSeam")]
public class CustomGameLeaveTest(ITestOutputHelper output) : EvosTest(output)
{
    private static readonly TestLobby Lobby = new();

    // The connections of the players this test logged in
    private readonly Dictionary<long, RecordingClientConnection> _connections = [];

    public enum Leaving
    {
        // LeaveGameRequest
        Request,
        // The player's socket closes
        SocketClosed,
    }

    // An account as the lobby makes them (data for every character), logged in
    private long MakePlayer()
    {
        long accountId = TestIds.Next();
        PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"leave{accountId}", 1500, 0, "elo");
        account.AccountComponent.LastCharacter = CharacterType.Archer;
        account.CharacterData = CharacterManager.GetPersistedCharacterData(accountId);
        DB.Get().AccountDao.CreateAccount(account);
        _connections[accountId] = Lobby.LogIn(accountId);
        return accountId;
    }

    // A 1v1 custom game with a spectator, everyone's connection in it. The owner is on team A, or a spectator.
    private (CustomGame Game, long Owner, long TeamB, long Spectator) MakeGame(
        GameStatus status,
        bool ownerSpectates = false)
    {
        long owner = MakePlayer();
        Lobby.Groups.CreateGroup(owner);
        CustomGame game = Lobby.GameFactory.CreateCustomGame(new FakeCustomGameHost(), owner, [owner], new LobbyGameConfig
        {
            TeamAPlayers = 1,
            TeamBPlayers = 1,
            Spectators = 1,
            SubTypes = [new GameSubType { Mods = [] }],
        }, TestSubTypeFiles.Catalog().Get(GameType.Custom));
        long teamA = owner;
        long spectator;
        if (ownerSpectates)
        {
            game.GetPlayerInfo(owner).TeamId = Team.Spectator;
            spectator = owner;
            teamA = MakePlayer();
            game.Join(teamA, false);
        }
        else
        {
            spectator = MakePlayer();
        }
        long teamB = MakePlayer();
        game.Join(teamB, false);
        if (!ownerSpectates)
        {
            game.Join(spectator, true);
        }
        Assert.Equal(Team.TeamA, game.GetPlayerInfo(teamA).TeamId);
        Assert.Equal(Team.TeamB, game.GetPlayerInfo(teamB).TeamId);
        Assert.Equal(Team.Spectator, game.GetPlayerInfo(spectator).TeamId);

        game.GameInfo.GameStatus = status;
        foreach (long accountId in game.GetPlayers())
        {
            _connections[accountId].CurrentGame = game;
            _connections[accountId].Sent.Clear();
        }
        return (game, owner, teamB, spectator);
    }

    private static void Leave(Game game, long accountId, Leaving leaving)
    {
        switch (leaving)
        {
            case Leaving.Request:
                game.DisconnectPlayer(accountId);
                break;
            case Leaving.SocketClosed:
                game.OnPlayerDisconnectedFromLobby(accountId);
                break;
        }
    }

    private List<GameAssignmentNotification> Unassignments(long accountId)
    {
        return _connections[accountId].Sent.OfType<GameAssignmentNotification>().Where(n => n.GameInfo is null).ToList();
    }

    private int GameInfoNotifications(long accountId) => _connections[accountId].Sent.OfType<GameInfoNotification>().Count();

    // Nobody can rejoin before launch, and the draft and the start flow go by the roster the game started with
    [Theory]
    [InlineData(GameStatus.FreelancerSelecting, Leaving.Request)]
    [InlineData(GameStatus.FreelancerSelecting, Leaving.SocketClosed)]
    [InlineData(GameStatus.LoadoutSelecting, Leaving.Request)]
    [InlineData(GameStatus.LoadoutSelecting, Leaving.SocketClosed)]
    [InlineData(GameStatus.Launching, Leaving.Request)]
    [InlineData(GameStatus.Launching, Leaving.SocketClosed)]
    public void PlayerLeavesStartedGame_Cancelled(GameStatus status, Leaving leaving)
    {
        using ClientNotifierScope scope = new();
        (CustomGame game, long owner, long teamB, _) = MakeGame(status);
        int raised = 0;
        game.OnGameFinished += _ => raised++;

        Leave(game, teamB, leaving);

        Assert.True(game.IsCancelled);
        Assert.NotNull(game.GetPlayerInfo(teamB));
        Assert.Equal(GameResult.NoResult, Assert.Single(Unassignments(owner)).GameResult);
        Assert.Equal(1, raised);
    }

    // The owner is no exception once the game has started: no OwnerLeft
    [Theory]
    [InlineData(Leaving.Request)]
    [InlineData(Leaving.SocketClosed)]
    public void OwnerLeavesStartedGame_Cancelled(Leaving leaving)
    {
        using ClientNotifierScope scope = new();
        (CustomGame game, long owner, long teamB, _) = MakeGame(GameStatus.FreelancerSelecting);
        int raised = 0;
        game.OnGameFinished += _ => raised++;

        Leave(game, owner, leaving);

        Assert.True(game.IsCancelled);
        Assert.Equal(GameResult.NoResult, Assert.Single(Unassignments(teamB)).GameResult);
        Assert.Equal(1, raised);
    }

    // Spectators do not affect the game: one who leaves is taken out, so that the game server does not wait for them
    [Theory]
    [InlineData(GameStatus.FreelancerSelecting, Leaving.Request, false)]
    [InlineData(GameStatus.LoadoutSelecting, Leaving.SocketClosed, false)]
    [InlineData(GameStatus.Launching, Leaving.Request, false)]
    [InlineData(GameStatus.FreelancerSelecting, Leaving.Request, true)]
    [InlineData(GameStatus.FreelancerSelecting, Leaving.SocketClosed, true)]
    public void SpectatorLeavesStartedGame_RemovedAndGameGoesOn(GameStatus status, Leaving leaving, bool ownerSpectates)
    {
        using ClientNotifierScope scope = new();
        (CustomGame game, _, long teamB, long spectator) = MakeGame(status, ownerSpectates);
        int raised = 0;
        game.OnGameFinished += _ => raised++;

        Leave(game, spectator, leaving);

        Assert.False(game.IsCancelled);
        Assert.Equal(0, raised);
        Assert.Equal(status, game.GameStatus);
        Assert.DoesNotContain(game.TeamInfo.TeamPlayerInfo, p => p.AccountId == spectator);
        Assert.Equal(2, game.TeamInfo.TeamPlayerInfo.Count);
        GameInfoNotification notification = _connections[teamB].Sent.OfType<GameInfoNotification>().Last();
        Assert.DoesNotContain(notification.TeamInfo.TeamPlayerInfo, p => p.AccountId == spectator);
        Assert.Empty(Unassignments(teamB));
    }

    // In its lobby, the players are only gathering for the game: a player who leaves is taken out
    [Theory]
    [InlineData(Leaving.Request)]
    [InlineData(Leaving.SocketClosed)]
    public void PlayerLeavesLobby_Removed(Leaving leaving)
    {
        using ClientNotifierScope scope = new();
        (CustomGame game, long owner, long teamB, _) = MakeGame(GameStatus.Assembling);

        Leave(game, teamB, leaving);

        Assert.False(game.IsCancelled);
        Assert.Null(game.GetPlayerInfo(teamB));
        Assert.Equal(1, GameInfoNotifications(owner));
        Assert.Empty(Unassignments(owner));
    }

    [Theory]
    [InlineData(Leaving.Request)]
    [InlineData(Leaving.SocketClosed)]
    public void OwnerLeavesLobby_Dispersed(Leaving leaving)
    {
        using ClientNotifierScope scope = new();
        (CustomGame game, long owner, long teamB, long spectator) = MakeGame(GameStatus.Assembling);
        int raised = 0;
        game.OnGameFinished += _ => raised++;

        Leave(game, owner, leaving);

        Assert.False(game.IsCancelled);
        Assert.Equal(GameResult.OwnerLeft, Assert.Single(Unassignments(teamB)).GameResult);
        Assert.Equal(GameResult.OwnerLeft, Assert.Single(Unassignments(spectator)).GameResult);
        Assert.Equal(0, raised);
    }

    // Once launched, the game goes on without them: the game server has a bot take over
    [Theory]
    [InlineData(Leaving.Request)]
    [InlineData(Leaving.SocketClosed)]
    public void LeavesLaunchedGame_NothingChanges(Leaving leaving)
    {
        using ClientNotifierScope scope = new();
        (CustomGame game, long owner, long teamB, long spectator) = MakeGame(GameStatus.Launched);

        Leave(game, teamB, leaving);
        Leave(game, spectator, leaving);
        Leave(game, owner, leaving);

        Assert.False(game.IsCancelled);
        Assert.Equal(3, game.TeamInfo.TeamPlayerInfo.Count);
        Assert.All(_connections.Values, conn => Assert.Empty(conn.Sent));
    }
}
