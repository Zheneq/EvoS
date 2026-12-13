using CentralServer.BridgeServer;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for the real <c>Game.OnGameEnded</c>, on a 1v1 game with no server that ends with a summary, and for the
/// other ends that raise <c>Game.OnGameFinished</c> (a cancelled match, the lobby shutting down; not a custom game
/// still in its lobby). What follows the reported end waits on a fake clock that only a test advances: the results to
/// the players wait for the GG window unless a test's policy has none, and shutting the server down waits until a test
/// lets the wait pass. The reports (Trust War, stats, Discord) are not sent: a test's game stands in for them.
/// The game reaches the process-wide managers (<see cref="MatchmakingManager"/> for Elo,
/// <see cref="QueuePenaltyManager"/>, the session registry, <c>DB.Get()</c>), so each test uses accounts of its own.
/// Joined to [Collection("ClientNotifierSeam")]: issuing a penalty notifies through the global notifier.
/// Not covered: a game that ends with no summary (the server is lost); the real method needs a server then.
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

    // The connections of the players this test logged in
    private readonly Dictionary<long, RecordingClientConnection> _connections = [];

    // No accolades: a test's summary has none of what they are made of
    private static readonly FinalizationPolicy Pvp = FinalizationPolicy.Pvp with { ProcessAccolades = false };

    // The results go out at the end, with no GG window
    private static readonly FinalizationPolicy NoGGWindow = Pvp with { HasGGWindow = false };

    private sealed class EndingGame : PvpGame
    {
        // history: the database's match history unless a test stands one in
        public EndingGame(FinalizationPolicy? policy = null, MatchHistoryDao? history = null) : base(null)
        {
            Finalizer = new MatchFinalizer(
                this,
                policy ?? Pvp,
                history ?? DB.Get().MatchHistoryDao,
                MatchmakingManager.Instance,
                new StandInReports(this),
                Time);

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

        // As BridgeServerProtocol does when the game server reports the end
        public void End(LobbyGameSummary summary) => OnGameEnded(null, summary, null);

        // As a dodge in the draft, or a player or the server lost before launch
        public void Cancel() => CancelMatch();

        // The clock the end of the game waits on, from the results to shutting the game server down
        public FakeTimeProvider Time { get; } = new(DateTimeOffset.UtcNow);

        // Stands in for Trust War, stats and the Discord reports
        public Task Reports { get; set; } = Task.CompletedTask;

        public int ReportsStarted { get; private set; }

        private int _terminations;

        // Counted on whichever thread the end of the game carries on
        public int Terminations => Volatile.Read(ref _terminations);

        public override void Terminate()
        {
            Interlocked.Increment(ref _terminations);
            base.Terminate();
        }

        private sealed class StandInReports(EndingGame game) : IGameReports
        {
            public Task SendAsync(IFinalizationHost _, LobbyGameSummary summary, bool sendStats)
            {
                game.ReportsStarted++;
                return game.Reports;
            }
        }
    }

    // Lets the wait between the results and shutting the game server down pass. The end of the game carries on after it
    // on another thread, so the test waits for the termination.
    private static void PassShutdownWait(EndingGame game)
    {
        game.Time.Advance(LobbyConfiguration.GetServerShutdownTime());
        Assert.True(SpinWait.SpinUntil(() => game.Terminations > 0, TimeSpan.FromSeconds(5)), "The game was not terminated");
    }

    // A match history that is down
    private sealed class FailingMatchHistoryDao : MatchHistoryDao
    {
        public List<PersistedCharacterMatchData> Find(long accountId) => [];

        public List<PersistedCharacterMatchData> Find(long accountId, bool isAfter, DateTime afterTime, int limit) => [];

        public List<PersistedCharacterMatchData> FindBySubType(MatchHistoryDao.SubTypeQuery query) => [];

        public PersistedCharacterMatchData? FindByProcessCode(long accountId, string processCode) => null;

        public PersistedCharacterMatchData? FindByTimestamp(long accountId, string timestamp) => null;

        public void Save(ICollection<MatchHistoryDao.MatchEntry> matchEntries) =>
            throw new InvalidOperationException("match history is down");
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
        _connections[accountId] = Lobby.LogIn(accountId);
        return new MatchPlayerData(accountId, account.Handle, eloKey, account.ExperienceComponent.EloValues,
            subTypeIndex, [Character], []);
    }

    private (EndingGame Game, MatchPlayerData TeamA, MatchPlayerData TeamB) StartGame(
        FinalizationPolicy? policy = null,
        MatchHistoryDao? history = null)
    {
        EndingGame game = new(policy, history);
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
        CustomGame game = new(owner, new LobbyGameConfig
        {
            TeamAPlayers = 1,
            TeamBPlayers = 1,
            SubTypes = [new GameSubType()],
        });
        game.GameInfo.GameStatus = status;
        IGameRegistry registry = new GameManager(new ServerManager(), Lobby.Penalties);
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
        IGameRegistry registry = new GameManager(new ServerManager(), Lobby.Penalties);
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
        IGameRegistry registry = new GameManager(new ServerManager(), Lobby.Penalties);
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

    [Fact]
    public void GameEnded_SkipEloUpdate_EloUnchangedAndEventRaised()
    {
        using ClientNotifierScope _ = new();
        (EndingGame game, MatchPlayerData teamA, MatchPlayerData teamB) = StartGame();
        game.SetSkipEloUpdate(true);
        int raised = 0;
        game.OnGameFinished += _ => raised++;

        game.End(Won(teamA, teamB));

        Assert.Equal(1500, CurrentElo(teamA));
        Assert.Equal(1500, CurrentElo(teamB));
        Assert.Equal(1, raised);
    }

    // The results go out when the GG window ends, counted from the end of the game: they don't wait for the Elo update,
    // which comes before the event. With no GG window they are sent before it.
    [Fact]
    public void End_ResultsSentBeforeElo()
    {
        using ClientNotifierScope _ = new();
        (EndingGame game, MatchPlayerData teamA, MatchPlayerData teamB) = StartGame(NoGGWindow);
        List<bool> resultsSent = [];
        game.OnGameFinished += _ => resultsSent.AddRange(
            new[] { teamA, teamB }.Select(p => _connections[p.AccountId].Sent.OfType<MatchResultsNotification>().Any()));

        game.End(Won(teamA, teamB));

        Assert.Equal([true, true], resultsSent);
    }

    // A player who leaves soon after the end gets a short block (QueuePenaltyManager), until 8 s after the end, as the
    // results are counted from it. A slow Elo update, stood in for by a slow handler, does not push it back.
    [Fact]
    public void End_StopTimeCountedFromTheEnd()
    {
        using ClientNotifierScope _ = new();
        (EndingGame game, MatchPlayerData teamA, MatchPlayerData teamB) = StartGame();
        DateTime raisedAt = default;
        game.OnGameFinished += _ =>
        {
            raisedAt = game.Time.GetUtcNow().UtcDateTime;
            game.Time.Advance(TimeSpan.FromSeconds(1));
        };

        game.End(Won(teamA, teamB));

        Assert.True(game.StopTime - TimeSpan.FromSeconds(8) <= raisedAt,
            $"Stop time {game.StopTime:O} is more than 8 s after the event at {raisedAt:O}");
    }

    // The reports (Trust War, stats, Discord) are not waited for: a stats API that never answers does not keep the game
    // from ending
    [Fact]
    public void End_ReportsNeverFinish_GameStillTerminated()
    {
        using ClientNotifierScope _ = new();
        (EndingGame game, MatchPlayerData teamA, MatchPlayerData teamB) = StartGame(NoGGWindow);
        game.Reports = new TaskCompletionSource().Task;

        game.End(Won(teamA, teamB));
        PassShutdownWait(game);

        Assert.Equal(1, game.ReportsStarted);
        Assert.Equal(1, game.Terminations);
    }

    // Nor does a report that fails
    [Fact]
    public void End_ReportsFail_GameStillTerminated()
    {
        using ClientNotifierScope _ = new();
        (EndingGame game, MatchPlayerData teamA, MatchPlayerData teamB) = StartGame(NoGGWindow);
        game.Reports = Task.FromException(new InvalidOperationException("report failed"));

        game.End(Won(teamA, teamB));
        PassShutdownWait(game);

        Assert.Equal(1, game.ReportsStarted);
        Assert.Equal(1, game.Terminations);
    }

    // A match history that can't be saved to is logged: Elo, the event, the pardon pass and the game server's shutdown
    // still follow
    [Fact]
    public void End_HistorySaveFails_RestOfTheEndStillRuns()
    {
        using ClientNotifierScope _ = new();
        (EndingGame game, MatchPlayerData teamA, MatchPlayerData teamB) =
            StartGame(NoGGWindow, new FailingMatchHistoryDao());
        LobbyServerPlayerInfo leaver = game.GetPlayerInfo(teamA.AccountId);
        leaver.ReplacedWithBots = true;
        Lobby.Penalties.IssueQueuePenalties(teamA.AccountId, game);
        leaver.ReplacedWithBots = false; // reconnected (Game.ReconnectPlayer)
        Assert.Equal(1, OffenseCount(teamA.AccountId));
        int raised = 0;
        game.OnGameFinished += _ => raised++;

        game.End(Won(teamA, teamB));
        PassShutdownWait(game);

        Assert.True(CurrentElo(teamA) > 1500);
        Assert.Equal(1, raised);
        Assert.Equal(GameStatus.Stopped, game.GameStatus);
        Assert.Equal(0, OffenseCount(teamA.AccountId));
        Assert.Equal(1, game.Terminations);
    }

    // Nor does a pardon pass that fails (here a pardon's subscriber, as the Discord audit is) keep the game server up
    [Fact]
    public void End_PardonFails_GameStillFinalized()
    {
        using ClientNotifierScope _ = new();
        (EndingGame game, MatchPlayerData teamA, MatchPlayerData teamB) = StartGame(NoGGWindow);
        LobbyServerPlayerInfo leaver = game.GetPlayerInfo(teamA.AccountId);
        leaver.ReplacedWithBots = true;
        Lobby.Penalties.IssueQueuePenalties(teamA.AccountId, game);
        leaver.ReplacedWithBots = false; // reconnected (Game.ReconnectPlayer)
        int pardons = 0;
        Action<QueuePenaltyManager.PardonReport> handler = report =>
        {
            if (report.Game != game) return;
            pardons++;
            throw new InvalidOperationException("pardon audit failed");
        };
        Lobby.Penalties.OnPardon += handler;
        try
        {
            game.End(Won(teamA, teamB));
        }
        finally
        {
            Lobby.Penalties.OnPardon -= handler;
        }
        PassShutdownWait(game);

        Assert.Equal(1, pardons);
        Assert.Equal(1, game.Terminations);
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
