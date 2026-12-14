using CentralServer.LobbyServer.Gamemode;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for a start flow that throws (<c>Game.RunStartFlow</c>): the PvP one (<c>PvpGame.StartGameAsync</c>) and the
/// custom game's (<c>CustomGame.StartCustomGameAsync</c>), on 1v1 games with no server. A player's connection throws
/// when the game is assigned to it, which both flows do right after the status becomes <c>FreelancerSelecting</c>,
/// before the draft and any wait. Also that the PvP flow calls a match off before its first wait.
/// The players log in to the process-wide session registry, which the flows read, and their accounts are in
/// <c>DB.Get()</c>, so each test uses accounts of its own.
/// Joined to [Collection("ClientNotifierSeam")]: the flows notify through the global notifier.
/// </summary>
[Collection("ClientNotifierSeam")]
public class StartFlowTest(ITestOutputHelper output) : EvosTest(output)
{
    private const CharacterType Character = CharacterType.Scoundrel;

    private static readonly TestLobby Lobby = new();

    // The connections of the players this test logged in
    private readonly Dictionary<long, RecordingClientConnection> _connections = [];

    // A PvP game with no server: its game info gets an address and a process code of its own
    private sealed class StartingGame() : PvpGame(null)
    {
        private readonly string _processCode = $"test-{Guid.NewGuid()}";

        protected override string GetGameServerURI() => "";

        protected override string GetGameServerProcessCode() => _processCode;
    }

    private MatchPlayerData MakePlayer(bool online = true)
    {
        long accountId = TestIds.Next();
        PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"start{accountId}", 1500, 0, "elo");
        account.AccountComponent.LastCharacter = Character;
        account.CharacterData = new Dictionary<CharacterType, PersistedCharacterData>
        {
            { Character, new PersistedCharacterData(Character) }
        };
        DB.Get().AccountDao.CreateAccount(account);
        if (online)
        {
            _connections[accountId] = Lobby.LogIn(accountId);
        }
        return new MatchPlayerData(accountId, account.Handle, "elo", account.ExperienceComponent.EloValues, 0,
            [Character], []);
    }

    private static GameSubType OneVsOne() => new()
    {
        LocalizedName = "StartFlow@Test",
        Mods = [],
        GameMapConfigs = [new GameMapConfig("TestMap")],
        GameOverrides = new GameValueOverrides(),
        TeamAPlayers = 1,
        TeamBPlayers = 1,
    };

    // The player's connection throws once the game is assigned to it; returns what it throws
    private Exception FailOnAssignment(long accountId)
    {
        InvalidOperationException failure = new("assignment failed (test)");
        _connections[accountId].GameAssignedHook = _ => throw failure;
        return failure;
    }

    private static List<GameAssignmentNotification> Unassignments(RecordingClientConnection conn)
    {
        return conn.Sent.OfType<GameAssignmentNotification>().Where(n => n.GameInfo is null).ToList();
    }

    [Fact]
    public async Task CustomGame_StartThrows_MatchCancelled()
    {
        using ClientNotifierScope _ = new();
        using LogCapture logs = new();
        long owner = MakePlayer().AccountId;
        long other = MakePlayer().AccountId;
        Lobby.Groups.CreateGroup(owner);
        CustomGame game = new(new FakeCustomGameHost(), owner, [owner], new LobbyGameConfig
        {
            TeamAPlayers = 1,
            TeamBPlayers = 1,
            SubTypes = [new GameSubType { Mods = [] }],
        }, TestSubTypeFiles.Catalog().Get(GameType.Custom));
        game.Join(other, false);
        Exception failure = FailOnAssignment(other);
        int raised = 0;
        game.OnGameFinished += _ => raised++;

        await game.StartCustomGameAsync();

        Assert.True(game.IsCancelled);
        Assert.Equal(1, raised);
        Assert.Single(Unassignments(_connections[owner]));
        // Cancelled where it threw, not later on for want of a server
        Assert.Equal(GameStatus.FreelancerSelecting, game.GameStatus);
        Assert.Single(logs.Errors(), e => e.ExceptionObject == failure);
    }

    [Fact]
    public async Task PvpGame_StartThrows_MatchCancelled()
    {
        using ClientNotifierScope _ = new();
        using LogCapture logs = new();
        StartingGame game = new();
        MatchPlayerData teamA = MakePlayer();
        MatchPlayerData teamB = MakePlayer();
        Exception failure = FailOnAssignment(teamB.AccountId);
        int raised = 0;
        game.OnGameFinished += _ => raised++;

        await game.StartGameAsync([teamA], [teamB], GameType.PvP, [OneVsOne()], null!, 0);

        Assert.True(game.IsCancelled);
        Assert.Equal(1, raised);
        Assert.Single(Unassignments(_connections[teamA.AccountId]));
        Assert.Equal(GameStatus.FreelancerSelecting, game.GameStatus);
        Assert.Single(logs.Errors(), e => e.ExceptionObject == failure);
    }

    // The flow runs on the caller's thread up to its first wait, so a match that cannot start is called off by the
    // time the call returns (IMatchmakingManager.StartGame): here for a player who is offline as the teams are filled
    [Fact]
    public void PvpGame_PlayerOffline_CalledOffBeforeTheStartReturns()
    {
        using ClientNotifierScope _ = new();
        StartingGame game = new();
        MatchPlayerData teamA = MakePlayer();
        MatchPlayerData teamB = MakePlayer(online: false);

        Task start = game.StartGameAsync([teamA], [teamB], GameType.PvP, [OneVsOne()], null!, 0);

        Assert.True(start.IsCompleted);
        Assert.True(game.IsCancelled);
    }
}
