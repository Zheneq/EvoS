using CentralServer.LobbyServer.Gamemode;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for the end of a real game: <c>Game.OnGameEnded</c> through its <see cref="MatchFinalizer"/>, on a 1v1 game
/// with no server that ends with a summary, and the other ends that raise <c>Game.OnGameFinished</c> (a cancelled match,
/// the lobby shutting down; not a custom game still in its lobby). The steps of the end, their order, waits and
/// failures are <see cref="MatchFinalizerTest"/>'s; these are about the game: its event, and what the real Elo update,
/// penalty manager and match history make of its end. What follows the reported end waits on a fake clock nobody
/// advances, and the reports (Trust War, stats, Discord) are not sent.
/// The game reaches the process-wide managers (<see cref="MatchmakingManager"/> for Elo,
/// <see cref="QueuePenaltyManager"/>, the session registry, <c>DB.Get()</c>), so each test uses accounts of its own.
/// Joined to [Collection("ClientNotifierSeam")]: issuing a penalty notifies through the global notifier.
/// </summary>
[Collection("ClientNotifierSeam")]
public class GameEndedTest(ITestOutputHelper output) : EvosTest(output)
{
    private const string Deathmatch = "Deathmatch@SubTypes";
    // The game's second sub type, which a player can have queued for while the game is played as the first, as an
    // asymmetric player has (the queue starts their game as the base)
    private const string OtherSubType = "Asymmetric2Deathmatch@SubTypes";
    private const int OtherSubTypeIndex = 1;
    private const CharacterType Character = CharacterType.Scoundrel;

    private static readonly TestLobby Lobby = new();

    private sealed class EndingGame : TestPvpGame
    {
        public EndingGame()
        {
            // The real Elo update, penalty manager and match history. No accolades: a test's summary has none of what
            // they are made of.
            Finalizer = new MatchFinalizer(
                this,
                FinalizationPolicy.Pvp with { ProcessAccolades = false },
                DB.Get().MatchHistoryDao,
                new StubGameReports(),
                new FakeTimeProvider(DateTimeOffset.UtcNow));
            // As the manager does when it creates a game
            OnGameFinished += MatchmakingManager.Instance.UpdateElo;

            // Map configs, as every queue sub type has: the game's config is cloned with them
            GameSubType = new GameSubType
            {
                LocalizedName = Deathmatch,
                Mods = [],
                GameMapConfigs = [],
                TeamAPlayers = 1,
                TeamBPlayers = 1,
            };
            GameInfo = TestGames.PvpGameInfo(GameStatus.Launched);
            GameInfo.GameConfig.SubTypes =
            [
                GameSubType,
                new GameSubType
                {
                    LocalizedName = OtherSubType,
                    Mods = [],
                    GameMapConfigs = [],
                    TeamAPlayers = 1,
                    TeamBPlayers = 1,
                },
            ];
            GameInfo.GameConfig.InstanceSubTypeBit = 1;
            OnStatusUpdate(null, GameStatus.Started);
        }

        // As PvpGame.StartGameAsync does; the players must be logged in
        public void Fill(MatchPlayerData teamA, MatchPlayerData teamB)
        {
            Assert.True(FillTeam([teamA], Team.TeamA, GameSubType));
            Assert.True(FillTeam([teamB], Team.TeamB, GameSubType));
        }

        public void SetSkipEloUpdate(bool skip) => SkipEloUpdate = skip;

        // As the queue or a match event starts it
        public void SetSubTypeSnapshot(SubTypeSnapshot subTypes) => SubTypeSnapshot = subTypes;

        // As BridgeServerProtocol does when the game server reports the end
        public void End(LobbyGameSummary summary) => OnGameEnded(null, summary, null);

        // As a dodge in the draft, or a player or the server lost before launch
        public void Cancel() => CancelMatch();
    }

    // A game matchmaking starts, with no server: its game info gets an address and a process code of its own
    private sealed class StartedGame(TimeProvider time) : TestPvpGame(time)
    {
        private readonly string _processCode = $"test-{Guid.NewGuid()}";

        protected override string GetGameServerURI() => "";

        protected override string GetGameServerProcessCode() => _processCode;

        public void End(LobbyGameSummary summary) => OnGameEnded(null, summary, null);
    }

    private MatchPlayerData MakePlayer(int subTypeIndex = 0)
    {
        long accountId = TestIds.Next();
        string eloKey = Elo.GetEloKey(GameType.PvP, new GameSubType { LocalizedName = Deathmatch });
        PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"ended{accountId}", 1500, 0, eloKey);
        account.AdminComponent = new AdminComponent();
        account.AccountComponent.LastCharacter = Character;
        account.CharacterData = new Dictionary<CharacterType, PersistedCharacterData>
        {
            { Character, new PersistedCharacterData(Character) }
        };
        DB.Get().AccountDao.CreateAccount(account);
        Lobby.LogIn(accountId);
        return MatchPlayerData.Of(account, eloKey, subTypeIndex, [Character]);
    }

    private (EndingGame Game, MatchPlayerData TeamA, MatchPlayerData TeamB) StartGame()
    {
        EndingGame game = new();
        MatchPlayerData teamA = MakePlayer();
        MatchPlayerData teamB = MakePlayer();
        game.Fill(teamA, teamB);
        return (game, teamA, teamB);
    }

    // A 1v1 custom game created by a logged-in player, registered with a registry of its own, as CustomGameManager
    // registers one from its lobby on
    private (CustomGame Game, IGameRegistry Registry) RegisterCustomGame(GameStatus status)
    {
        long owner = MakePlayer().AccountId;
        Lobby.Groups.CreateGroup(owner);
        CustomGame game = Lobby.GameFactory.CreateCustomGame(new FakeCustomGameHost(), owner, [owner], new LobbyGameConfig
        {
            TeamAPlayers = 1,
            TeamBPlayers = 1,
            SubTypes = [new GameSubType()],
        }, TestSubTypeFiles.Catalog().Get(GameType.Custom));
        game.GameInfo.GameStatus = status;
        IGameRegistry registry = new GameManager(new ServerManager());
        registry.RegisterGame(game.ProcessCode, game);
        return (game, registry);
    }

    private static LobbyGameSummary Won(MatchPlayerData teamA, MatchPlayerData teamB)
    {
        return new LobbyGameSummary
        {
            GameResult = GameResult.TeamAWon,
            PlayerGameSummaryList =
            [
                new PlayerGameSummary { AccountId = teamA.AccountId, Team = (int)Team.TeamA, CharacterPlayed = Character },
                new PlayerGameSummary { AccountId = teamB.AccountId, Team = (int)Team.TeamB, CharacterPlayed = Character },
            ],
        };
    }

    private static float CurrentElo(MatchPlayerData player)
    {
        DB.Get().AccountDao.GetAccount(player.AccountId).ExperienceComponent.EloValues
            .GetElo(player.EloKey, out float elo, out _);
        return elo;
    }

    [Fact]
    public void OnGameFinished_RaisedOnceWithSummarySet()
    {
        using ClientNotifierScope _ = new();
        (EndingGame game, MatchPlayerData teamA, MatchPlayerData teamB) = StartGame();
        LobbyGameSummary summary = Won(teamA, teamB);
        List<LobbyGameSummary> seen = [];
        game.OnGameFinished += finished => seen.Add(finished.GameSummary);

        game.End(summary);

        Assert.Same(summary, Assert.Single(seen));
        Assert.Equal(GameStatus.Stopped, game.GameStatus);
    }

    [Fact]
    public void OnGameFinished_MatchCancelled_RaisedOnceWithNoSummary()
    {
        using ClientNotifierScope _ = new();
        EndingGame game = StartGame().Game;
        List<(LobbyGameSummary? Summary, bool Cancelled)> seen = [];
        game.OnGameFinished += finished => seen.Add((finished.GameSummary, finished.IsCancelled));

        game.Cancel();
        game.Cancel();

        Assert.Equal([(null, true)], seen);
    }

    // The lobby shutting down ends a running game with no summary, before its status becomes Stopped, as at any other
    // end
    [Fact]
    public void OnGameFinished_LobbyShutsDown_RaisedOnceBeforeStopped()
    {
        using ClientNotifierScope _ = new();
        EndingGame game = StartGame().Game;
        IGameRegistry registry = new GameManager(new ServerManager());
        registry.RegisterGame(game.ProcessCode, game);
        List<(LobbyGameSummary? Summary, GameStatus Status)> seen = [];
        game.OnGameFinished += finished => seen.Add((finished.GameSummary, finished.GameStatus));

        registry.StopAllGames();

        Assert.Equal([(null, GameStatus.Started)], seen);
        Assert.Equal(GameStatus.Stopped, game.GameStatus);
    }

    // A custom game's players are only gathering for it in its lobby: it has not begun
    [Fact]
    public void OnGameFinished_CustomGameInLobby_LobbyShutsDown_NotRaised()
    {
        using ClientNotifierScope _ = new();
        (CustomGame game, IGameRegistry registry) = RegisterCustomGame(GameStatus.Assembling);
        int raised = 0;
        game.OnGameFinished += _ => raised++;

        registry.StopAllGames();

        Assert.Equal(0, raised);
    }

    // Started, it has left its lobby
    [Fact]
    public void OnGameFinished_CustomGameInCharacterSelect_LobbyShutsDown_Raised()
    {
        using ClientNotifierScope _ = new();
        (CustomGame game, IGameRegistry registry) = RegisterCustomGame(GameStatus.FreelancerSelecting);
        int raised = 0;
        game.OnGameFinished += _ => raised++;

        registry.StopAllGames();

        Assert.Equal(1, raised);
    }

    // A game whose end was reported and that is still finishing (results, stats) when the lobby shuts down
    [Fact]
    public void OnGameFinished_EndedThenLobbyShutsDown_NotRaisedAgain()
    {
        using ClientNotifierScope _ = new();
        (EndingGame game, MatchPlayerData teamA, MatchPlayerData teamB) = StartGame();
        IGameRegistry registry = new GameManager(new ServerManager());
        registry.RegisterGame(game.ProcessCode, game);
        int raised = 0;
        game.OnGameFinished += _ => raised++;

        game.End(Won(teamA, teamB));
        registry.StopAllGames();

        Assert.Equal(1, raised);
    }

    // The penalty pass after the event still runs: a leaver who came back and stayed until the win is pardoned
    [Fact]
    public void OnGameFinished_ThrowingHandler_RestOfTheEndStillRuns()
    {
        using ClientNotifierScope _ = new();
        (EndingGame game, MatchPlayerData teamA, MatchPlayerData teamB) = StartGame();
        LobbyServerPlayerInfo leaver = game.GetPlayerInfo(teamA.AccountId);
        leaver.ReplacedWithBots = true;
        Lobby.Penalties.IssueQueuePenalties(teamA.AccountId, game);
        leaver.ReplacedWithBots = false; // reconnected (Game.ReconnectPlayer)
        Assert.Equal(1, OffenseCount(teamA.AccountId));
        game.OnGameFinished += _ => throw new InvalidOperationException("handler failed");

        game.End(Won(teamA, teamB));

        Assert.Equal(0, OffenseCount(teamA.AccountId));
        Assert.Equal(GameStatus.Stopped, game.GameStatus);
    }

    // Each handler is called on its own: one that throws does not keep the others from running
    [Fact]
    public void OnGameFinished_ThrowingHandler_OtherHandlersStillRun()
    {
        using ClientNotifierScope _ = new();
        (EndingGame game, MatchPlayerData teamA, MatchPlayerData teamB) = StartGame();
        game.OnGameFinished += _ => throw new InvalidOperationException("handler failed");
        int raised = 0;
        game.OnGameFinished += _ => raised++;

        game.End(Won(teamA, teamB));

        Assert.Equal(1, raised);
    }

    [Fact]
    public void GameEnded_UpdatesElo()
    {
        using ClientNotifierScope _ = new();
        (EndingGame game, MatchPlayerData teamA, MatchPlayerData teamB) = StartGame();

        game.End(Won(teamA, teamB));

        Assert.True(CurrentElo(teamA) > 1500);
        Assert.True(CurrentElo(teamB) < 1500);
    }

    // Matchmaking updates Elo at the end of the games it starts, before any other handler of the end runs
    [Fact]
    public void GameStartedByMatchmaking_Ends_EloUpdatedForTheOtherHandlers()
    {
        using ClientNotifierScope _ = new();
        // Nobody advances it, so the start stops at its first wait: two players of a team picked the same character
        FakeTimeProvider time = new(DateTimeOffset.UtcNow);
        StartedGame game = new(time);
        IMatchmakingManager matchmaking = new MatchmakingManager(
            Lobby.Sessions, Mock.Of<IGroupRegistry>(), Mock.Of<IQueuePenaltyManager>(), Lobby.Availability, Lobby.SubTypes,
            Mock.Of<IQueuePriorityManager>(), Mock.Of<IGameFactory>(factory => factory.CreatePvpGame() == game),
            Lobby.Servers, Lobby.Notifier, Lobby.Accounts, DB.Get().MatchHistoryDao, time);
        MatchPlayerData teamA = MakePlayer();
        MatchPlayerData teamB = MakePlayer();
        GameSubType subType = new()
        {
            LocalizedName = Deathmatch,
            Mods = [],
            GameMapConfigs = [new GameMapConfig("TestMap")],
            GameOverrides = new GameValueOverrides(),
            TeamAPlayers = 2,
            TeamBPlayers = 1,
        };

        PvpGame started = matchmaking.StartGame(
            [teamA, MakePlayer()], [teamB], GameType.PvP, [subType], null!, 0, MatchParameters.Default);
        Assert.Same(game, started);
        Assert.Equal(GameStatus.FreelancerSelecting, started.GameStatus);
        float eloSeen = 0;
        started.OnGameFinished += _ => eloSeen = CurrentElo(teamA);
        game.End(Won(teamA, teamB));

        Assert.True(eloSeen > 1500);
        Assert.True(CurrentElo(teamB) < 1500);
    }

    [Fact]
    public void GameEnded_SkipEloUpdate_EloKept()
    {
        using ClientNotifierScope _ = new();
        (EndingGame game, MatchPlayerData teamA, MatchPlayerData teamB) = StartGame();
        game.SetSkipEloUpdate(true);

        game.End(Won(teamA, teamB));

        Assert.Equal(1500, CurrentElo(teamA));
        Assert.Equal(1500, CurrentElo(teamB));
    }

    // With the matchmaking config of the sub types the match was made with, whatever the queue has now: here one whose
    // Elo pot is empty
    [Fact]
    public void GameEnded_EloWithTheConfigOfTheGamesSnapshot()
    {
        using ClientNotifierScope _ = new();
        (EndingGame game, MatchPlayerData teamA, MatchPlayerData teamB) = StartGame();
        FakeConfigFiles files = TestSubTypeFiles.Repository()
            .With(TestSubTypeFiles.PvPMatchmaking, """{ "subTypes": { "default": { "EloBasePot": 0 } } }""");
        game.SetSubTypeSnapshot(new SubTypeCatalog(files).Get(GameType.PvP));

        game.End(Won(teamA, teamB));

        Assert.Equal(1500, CurrentElo(teamA));
        Assert.Equal(1500, CurrentElo(teamB));
    }

    // A player is shown the game as the sub type they queued for, which the game's own config does not take: the game
    // is still recorded as its sub type, which the Elo update's confidence reads from the match history
    [Fact]
    public void SendGameInfo_PlayerOfAnotherSubType_GameRecordedAsItsOwn()
    {
        using ClientNotifierScope _ = new();
        EndingGame game = new();
        MatchPlayerData teamA = MakePlayer();
        MatchPlayerData teamB = MakePlayer(OtherSubTypeIndex);
        game.Fill(teamA, teamB);
        RecordingClientConnection conn = new() { AccountId = teamB.AccountId };

        game.SendGameInfo(conn);
        game.End(Won(teamA, teamB));

        GameInfoNotification notification = Assert.IsType<GameInfoNotification>(Assert.Single(conn.Sent));
        Assert.Equal(OtherSubType, notification.GameInfo.GameConfig.SelectedSubType.LocalizedName);
        Assert.Equal(Deathmatch, game.GameInfo.GameConfig.SelectedSubType.LocalizedName);
        PersistedCharacterMatchData entry = DB.Get().MatchHistoryDao.Find(teamA.AccountId).First();
        Assert.Equal(Deathmatch, entry.MatchComponent.SubTypeLocTag);
    }

    // Each player's history entry keeps the sub type they played the game as, the one they queued for, by which the
    // Elo update's confidence looks their matches up; the game is recorded as its own for both
    [Fact]
    public void End_HistoryKeepsTheSubTypeEachPlayerPlayed()
    {
        using ClientNotifierScope _ = new();
        EndingGame game = new();
        MatchPlayerData teamA = MakePlayer();
        MatchPlayerData teamB = MakePlayer(OtherSubTypeIndex);
        game.Fill(teamA, teamB);

        game.End(Won(teamA, teamB));

        Assert.Equal([game.GameInfo.GameServerProcessCode], PlayedAs(teamA, Deathmatch));
        Assert.Empty(PlayedAs(teamA, OtherSubType));
        Assert.Equal([game.GameInfo.GameServerProcessCode], PlayedAs(teamB, OtherSubType));
        Assert.Empty(PlayedAs(teamB, Deathmatch));
        Assert.Equal(Deathmatch, DB.Get().MatchHistoryDao.Find(teamB.AccountId).Single().MatchComponent.SubTypeLocTag);
    }

    // An unrated game is in its players' history, as a sub type of its own, so that it does not count for the Elo
    // update's confidence in the sub type it was played as
    [Fact]
    public void End_Unrated_RecordedAsAnUnratedGameOfItsSubType()
    {
        using ClientNotifierScope _ = new();
        EndingGame game = new();
        MatchPlayerData teamA = MakePlayer();
        MatchPlayerData teamB = MakePlayer(OtherSubTypeIndex);
        game.Fill(teamA, teamB);
        game.SetSkipEloUpdate(true);

        game.End(Won(teamA, teamB));

        string processCode = game.GameInfo.GameServerProcessCode;
        Assert.Empty(PlayedAs(teamA, Deathmatch));
        Assert.Equal([processCode], PlayedAs(teamA, MatchHistoryDao.MatchEntry.UnratedSubType(Deathmatch)));
        Assert.Empty(PlayedAs(teamB, OtherSubType));
        Assert.Equal([processCode], PlayedAs(teamB, MatchHistoryDao.MatchEntry.UnratedSubType(OtherSubType)));
        Assert.Equal(processCode, DB.Get().MatchHistoryDao.Find(teamA.AccountId).Single().GameServerProcessCode);
    }

    // The game ids of the player's matches of the sub type in the match history, as the Elo update's confidence
    // looks them up
    private static List<string> PlayedAs(MatchPlayerData player, string subType)
    {
        return DB.Get().MatchHistoryDao
            .FindBySubType(new MatchHistoryDao.SubTypeQuery(player.AccountId, GameType.PvP, subType, DateTime.MinValue, 10))
            .Select(match => match.GameServerProcessCode)
            .ToList();
    }

    private static int OffenseCount(long accountId)
    {
        return DB.Get().AccountDao.GetAccount(accountId).AdminComponent.ActiveQueuePenalties
            ?.GetValueOrDefault(GameType.PvP)?.QueueDodgeCount ?? 0;
    }
}
