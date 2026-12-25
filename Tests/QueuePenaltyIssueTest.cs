using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.Static;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for the rules deciding whether a leaver is penalized (<see cref="QueuePenaltyManager.IssueQueuePenalties"/>).
/// </summary>
public class QueuePenaltyIssueTest : EvosTest
{
    private const int PlayerCount = 8;

    private static readonly TestLobby Lobby = new();

    public QueuePenaltyIssueTest(ITestOutputHelper output) : base(output)
    {
    }

    private sealed class TestGame : TestPvpGame
    {
        // The clock of the game's end, set to the wall clock when the game ends (End): the shared penalty manager
        // compares the stop time with the system clock. What follows the end waits on it, and nothing advances it.
        private readonly FakeTimeProvider _endClock = new(DateTimeOffset.UtcNow);

        // Statuses from Launched on come from the game server, earlier ones are set by the lobby.
        public TestGame(bool draft, GameStatus status, IEnumerable<long> accountIds) : base(Lobby)
        {
            // The real end of the game, with nothing recorded or reported
            Finalizer = new MatchFinalizer(
                this,
                FinalizationPolicy.Pvp with { ProcessAccolades = false },
                Mock.Of<MatchHistoryDao>(),
                Lobby.Penalties,
                new QueuePriorityCompensation(this, Lobby.Priority, _endClock),
                new StubGameReports(),
                _endClock);
            GameSubType = new GameSubType
            {
                Mods = draft ? [GameSubType.SubTypeMods.RankedFreelancerSelection] : []
            };
            GameInfo = TestGames.PvpGameInfo(status);
            TeamInfo = new LobbyServerTeamInfo
            {
                TeamPlayerInfo = accountIds
                    .Select(id => new LobbyServerPlayerInfo { AccountId = id, Handle = LobbyServerUtils.GetHandle(id) })
                    .ToList()
            };
            if (status >= GameStatus.Launched)
            {
                ReportStatus(status);
            }
        }

        public LobbyServerPlayerInfo Player(int index) => TeamInfo.TeamPlayerInfo[index];

        // Mirrors the game server reporting a status change
        public void ReportStatus(GameStatus status) => OnStatusUpdate(null, status);

        // As the game server reports the end; a null result means it was lost and sent no summary
        public void End(GameResult? result)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (now > _endClock.GetUtcNow())
            {
                _endClock.SetUtcNow(now);
            }
            OnGameEnded(null, result is null ? null : new LobbyGameSummary { GameResult = result.Value }, null);
        }

        public void AddProxies(int index, int count) => TestGames.AddProxies(TeamInfo, Player(index), count);

        public void AddNpcBot() => TestGames.AddNpcBot(TeamInfo);

        // Mirrors PvpGame.StartGameAsync, which sets Started itself right after launching the game.
        public void SetLobbyStatus(GameStatus status) => GameInfo.GameStatus = status;

        // Mirrors a player disconnecting from the lobby before the game is launched (AFK in draft, left character select).
        public void CancelBecauseOf(int index) => CancelMatch(Player(index).Handle, Player(index).AccountId);

        // Mirrors MatchParameters.SkipQueuePenalties, which PvpGame.StartGameAsync copies
        public void SetSkipQueuePenalties(bool skip) => SkipQueuePenalties = skip;

        // The dodges reported, instead of the admin log on Discord
        public List<string> LoggedDodges { get; } = [];

        protected override void LogDodge(string dodgerHandle) => LoggedDodges.Add(dodgerHandle);
    }

    private static long[] MakeAccounts(int count)
    {
        long[] accountIds = new long[count];
        for (int i = 0; i < count; i++)
        {
            long accountId = TestIds.Next();
            DB.Get().AccountDao.CreateAccount(new PersistedAccountData
            {
                AccountId = accountId,
                Handle = $"TestLeaver#{accountId}",
                UserName = $"TestLeaver{accountId}",
                AdminComponent = new AdminComponent(),
            });
            accountIds[i] = accountId;
        }
        return accountIds;
    }

    private static QueuePenalties? Penalties(long accountId)
    {
        return DB.Get().AccountDao
            .GetAccount(accountId)
            .AdminComponent
            .ActiveQueuePenalties
            ?.GetValueOrDefault(GameType.PvP);
    }

    private static int OffenseCount(long accountId)
    {
        return Penalties(accountId)?.QueueDodgeCount ?? 0;
    }

    // Offenses from earlier games, still on parole
    private static void SetPriorOffenses(long accountId, int count)
    {
        DB.Get().AccountDao.GetAccount(accountId).AdminComponent.ActiveQueuePenalties = new()
        {
            [GameType.PvP] = new QueuePenalties
            {
                QueueDodgeCount = count,
                QueueDodgeParoleTimeout = DateTime.UtcNow.AddDays(1),
            }
        };
    }

    // Mirrors Game.OnPlayerDisconnect: the leaver is replaced with a bot before penalties are issued.
    private static void Leave(TestGame game, int index)
    {
        game.Player(index).ReplacedWithBots = true;
        Lobby.Penalties.IssueQueuePenalties(game.Player(index).AccountId, game);
    }

    // Leaving long enough before the match is won not to be pardoned for leaving near the end
    private static void LeaveEarly(TestGame game, int index)
    {
        Leave(game, index);
        Backdate(game, index, LobbyConfiguration.GetQueuePenaltyLateLeaveWindow() + TimeSpan.FromMinutes(1));
    }

    // Moves the player's last leave back in time
    private static void Backdate(TestGame game, int index, TimeSpan by)
    {
        long accountId = game.Player(index).AccountId;
        QueuePenaltyManager.GamePenalty penalty = game.LeaverPenalties.Entries[accountId];
        game.LeaverPenalties.Entries[accountId] = penalty with { LeftAt = penalty.LeftAt - by };
    }

    // --- When leaving is penalized ---

    [Theory]
    [InlineData(true, GameStatus.FreelancerSelecting, true)]    // drafting
    [InlineData(true, GameStatus.LoadoutSelecting, true)]
    [InlineData(true, GameStatus.Launching, true)]
    [InlineData(true, GameStatus.Connecting, false)]            // loading
    [InlineData(true, GameStatus.Loading, false)]
    [InlineData(true, GameStatus.Loaded, false)]
    [InlineData(true, GameStatus.Started, true)]                // match started
    [InlineData(false, GameStatus.FreelancerSelecting, false)]  // character select (blocked, but not an offense)
    [InlineData(false, GameStatus.Connecting, false)]           // loading
    [InlineData(false, GameStatus.Loading, false)]
    [InlineData(false, GameStatus.Loaded, false)]
    [InlineData(false, GameStatus.Started, true)]               // match started
    public void Leaver_OffenseOnlyInDraftOrStartedMatch(bool draft, GameStatus status, bool expectPenalty)
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft, status, MakeAccounts(PlayerCount));

        Leave(game, 0);

        Assert.Equal(expectPenalty ? 1 : 0, OffenseCount(game.Player(0).AccountId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Leaver_NotPenalizedWhenOnlyLobbyConsidersGameStarted(bool draft)
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft, GameStatus.Connecting, MakeAccounts(PlayerCount));
        game.SetLobbyStatus(GameStatus.Started);

        Leave(game, 0);

        Assert.Equal(0, OffenseCount(game.Player(0).AccountId));
    }

    [Theory]
    [InlineData(true, GameStatus.FreelancerSelecting, true)]
    [InlineData(true, GameStatus.LoadoutSelecting, true)]
    [InlineData(true, GameStatus.Launching, true)]
    [InlineData(false, GameStatus.FreelancerSelecting, false)]
    [InlineData(false, GameStatus.LoadoutSelecting, false)]
    [InlineData(false, GameStatus.Launching, false)]
    public void Dodger_OffenseForCancellingDraftOnly(bool draft, GameStatus status, bool expectPenalty)
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft, status, MakeAccounts(PlayerCount));

        game.CancelBecauseOf(0);

        Assert.Equal(expectPenalty ? 1 : 0, OffenseCount(game.Player(0).AccountId));
    }

    // --- Leaving character select outside of Draft: a short block that doesn't escalate ---

    [Theory]
    [InlineData(GameStatus.FreelancerSelecting, true)]  // duplicate freelancer resolution
    [InlineData(GameStatus.LoadoutSelecting, true)]
    [InlineData(GameStatus.Launching, false)]           // loading
    public void CharacterSelectLeaver_BlockedBrieflyWithoutOffense(GameStatus status, bool expectBlock)
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: false, status, MakeAccounts(PlayerCount));
        long leaver = game.Player(0).AccountId;
        SetPriorOffenses(leaver, 2);
        TimeSpan duration = LobbyConfiguration.GetQueuePenaltyCharacterSelectDuration();
        DateTime before = DateTime.UtcNow;

        game.DisconnectPlayer(leaver); // GameLifecycleModule.HandleLeaveGameRequest

        Assert.True(game.IsCancelled);
        Assert.Equal(2, OffenseCount(leaver));
        DateTime blockTimeout = Penalties(leaver)!.QueueDodgeBlockTimeout;
        if (expectBlock)
        {
            Assert.InRange(blockTimeout, before.Add(duration), DateTime.UtcNow.Add(duration));
        }
        else
        {
            Assert.True(blockTimeout <= DateTime.UtcNow);
        }
    }

    [Fact]
    public void CharacterSelectLeaver_KeepsLongerBlock()
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: false, GameStatus.LoadoutSelecting, MakeAccounts(PlayerCount));
        long leaver = game.Player(0).AccountId;
        SetPriorOffenses(leaver, 1);
        DateTime longerBlock = DateTime.UtcNow.AddMinutes(10);
        Penalties(leaver)!.QueueDodgeBlockTimeout = longerBlock;

        game.CancelBecauseOf(0);

        Assert.Equal(longerBlock, Penalties(leaver)!.QueueDodgeBlockTimeout);
    }

    // --- A match skipping queue penalties (a match event's): leaving it is not held against anyone ---

    [Theory]
    [InlineData(true, GameStatus.FreelancerSelecting)]  // drafting
    [InlineData(true, GameStatus.Started)]
    [InlineData(false, GameStatus.LoadoutSelecting)]    // character select
    [InlineData(false, GameStatus.Started)]
    public void SkipQueuePenalties_LeaverNotPenalized(bool draft, GameStatus status)
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft, status, MakeAccounts(PlayerCount));
        game.SetSkipQueuePenalties(true);

        Leave(game, 0);

        Assert.Null(Penalties(game.Player(0).AccountId));
        Assert.Empty(game.LeaverPenalties.Entries);
    }

    [Theory]
    [InlineData(true, GameStatus.FreelancerSelecting)]  // drafting
    [InlineData(false, GameStatus.LoadoutSelecting)]    // character select
    public void SkipQueuePenalties_DodgerNeitherPenalizedNorLogged(bool draft, GameStatus status)
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft, status, MakeAccounts(PlayerCount));
        game.SetSkipQueuePenalties(true);

        game.CancelBecauseOf(0);

        Assert.True(game.IsCancelled);
        Assert.Null(Penalties(game.Player(0).AccountId));
        Assert.Empty(game.LoggedDodges);
    }

    [Fact]
    public void Dodger_Logged()
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: true, GameStatus.FreelancerSelecting, MakeAccounts(PlayerCount));

        game.CancelBecauseOf(0);

        Assert.Equal([game.Player(0).Handle], game.LoggedDodges);
    }

    // --- Leaving a running game ---

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Leaver_BlockedForModeBaseDuration(bool draft)
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft, GameStatus.Started, MakeAccounts(PlayerCount));
        TimeSpan baseDuration = draft
            ? LobbyConfiguration.GetQueuePenaltyDraftBaseDuration()
            : LobbyConfiguration.GetQueuePenaltyPvPBaseDuration();
        DateTime before = DateTime.UtcNow;

        Leave(game, 0);

        DateTime blockTimeout = Penalties(game.Player(0).AccountId).QueueDodgeBlockTimeout;
        Assert.InRange(blockTimeout, before.Add(baseDuration), DateTime.UtcNow.Add(baseDuration));
    }

    // --- Leaving the same game again: the block is re-applied, but it's still one offense ---

    [Fact]
    public void LeavingAgain_ReappliesSameBlockWithoutNewOffense()
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: false, GameStatus.Started, MakeAccounts(PlayerCount));
        long leaver = game.Player(0).AccountId;
        SetPriorOffenses(leaver, 1);
        Leave(game, 0); // second offense, escalated once
        game.Player(0).ReplacedWithBots = false; // reconnected (Game.ReconnectPlayer)
        Penalties(leaver)!.QueueDodgeBlockTimeout = DateTime.UtcNow.AddSeconds(-1); // ran out while back in the game
        TimeSpan escalatedSpan = TimeSpan.FromTicks((long)Math.Min(
            LobbyConfiguration.GetQueuePenaltyPvPBaseDuration().Ticks * LobbyConfiguration.GetQueuePenaltyEscalationRatio(),
            LobbyConfiguration.GetQueuePenaltyEscalationCap().Ticks));
        DateTime before = DateTime.UtcNow;

        Leave(game, 0);

        Assert.Equal(2, OffenseCount(leaver));
        Assert.InRange(Penalties(leaver)!.QueueDodgeBlockTimeout, before.Add(escalatedSpan), DateTime.UtcNow.Add(escalatedSpan));
    }

    [Fact]
    public void LeavingAgain_PardonedAsOneOffense()
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: false, GameStatus.Started, MakeAccounts(PlayerCount));
        long leaver = game.Player(0).AccountId;
        SetPriorOffenses(leaver, 1);
        Leave(game, 0);
        game.Player(0).ReplacedWithBots = false; // reconnected (Game.ReconnectPlayer)
        Leave(game, 0);

        game.End(null);

        Assert.Equal(1, OffenseCount(leaver));
    }

    // --- Collapse: once enough players have left, further leavers are not penalized ---

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(true, 3)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(false, 3)]
    public void LeaverPenalizedUntilGameCollapses(bool draft, int alreadyReplaced)
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft, GameStatus.Started, MakeAccounts(PlayerCount));
        for (int i = 0; i < alreadyReplaced; i++)
        {
            game.Player(i).ReplacedWithBots = true;
        }

        Leave(game, alreadyReplaced);

        bool expectPenalty = alreadyReplaced < LobbyConfiguration.GetQueuePenaltyCollapseThreshold();
        Assert.Equal(expectPenalty ? 1 : 0, OffenseCount(game.Player(alreadyReplaced).AccountId));
    }

    // --- Everyone left: the game broke down, so earlier leavers are pardoned ---

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryoneLeft_PardonsEarlierLeavers(bool draft)
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft, GameStatus.Started, MakeAccounts(PlayerCount));
        for (int i = 0; i < PlayerCount - 1; i++)
        {
            Leave(game, i);
        }
        Assert.Equal(1, OffenseCount(game.Player(0).AccountId)); // still penalized while someone stays

        Leave(game, PlayerCount - 1);

        for (int i = 0; i < PlayerCount; i++)
        {
            Assert.Equal(0, OffenseCount(game.Player(i).AccountId));
        }
    }

    [Fact]
    public void EveryoneLeft_IgnoresBotsAndProxies()
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: false, GameStatus.Started, MakeAccounts(2));
        game.AddProxies(0, 3);
        game.AddProxies(1, 3);
        game.AddNpcBot();
        Leave(game, 0);
        Assert.Equal(1, OffenseCount(game.Player(0).AccountId));

        Leave(game, 1);

        Assert.Equal(0, OffenseCount(game.Player(0).AccountId));
        Assert.Equal(0, OffenseCount(game.Player(1).AccountId));
    }

    [Fact]
    public void EveryoneLeavingAfterGameEnded_DoesNotPardonLeavers()
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: false, GameStatus.Started, MakeAccounts(PlayerCount));
        Leave(game, 0);
        game.ReportStatus(GameStatus.Stopped);

        for (int i = 1; i < PlayerCount; i++)
        {
            Leave(game, i);
        }

        Assert.Equal(1, OffenseCount(game.Player(0).AccountId));
    }

    // --- Game result: leaving a game that ended without a result is not penalized ---

    [Theory]
    [InlineData(true, null, true)]                      // game server lost
    [InlineData(false, null, true)]
    [InlineData(false, GameResult.NoResult, true)]
    [InlineData(false, GameResult.ServerCrashed, true)]
    [InlineData(true, GameResult.TeamAWon, false)]
    [InlineData(false, GameResult.TeamBWon, false)]
    [InlineData(false, GameResult.TieGame, false)]
    public void GameEnded_PardonsLeaversOnlyWithoutResult(bool draft, GameResult? result, bool expectPardon)
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft, GameStatus.Started, MakeAccounts(PlayerCount));
        LeaveEarly(game, 0);

        game.End(result);

        Assert.Equal(expectPardon ? 0 : 1, OffenseCount(game.Player(0).AccountId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GameEndedWithResult_PardonsLeaversWhoCameBack(bool draft)
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft, GameStatus.Started, MakeAccounts(PlayerCount));
        LeaveEarly(game, 0);
        LeaveEarly(game, 1);
        game.Player(1).ReplacedWithBots = false; // reconnected (Game.ReconnectPlayer)

        game.End(GameResult.TeamAWon);

        Assert.Equal(1, OffenseCount(game.Player(0).AccountId));
        Assert.Equal(0, OffenseCount(game.Player(1).AccountId));
    }

    [Fact]
    public void GameEndedByAdminWithNoResult_PardonsLeavers()
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: false, GameStatus.Started, MakeAccounts(PlayerCount));
        Leave(game, 0);

        game.AdminEndGame(GameResult.NoResult);
        game.End(GameResult.TieGame); // the game server can only end the game as a tie

        Assert.Equal(0, OffenseCount(game.Player(0).AccountId));
    }

    // --- Leaving right before the match is won (e.g. quitting on the end screen) is not penalized ---

    [Theory]
    [InlineData(true, GameResult.TeamAWon, true)]
    [InlineData(false, GameResult.TeamAWon, true)]
    [InlineData(false, GameResult.TeamBWon, true)]
    [InlineData(false, GameResult.TieGame, false)]
    public void GameEndedRightAfterLeaving_PardonsLeaverOnlyIfWon(bool draft, GameResult result, bool expectPardon)
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft, GameStatus.Started, MakeAccounts(PlayerCount));
        Leave(game, 0);

        game.End(result);

        Assert.Equal(expectPardon ? 0 : 1, OffenseCount(game.Player(0).AccountId));
    }

    [Theory]
    [InlineData(-5, true)] // just within the window
    [InlineData(5, false)] // just outside
    public void GameWonAfterLeaving_PardonsLeaverOnlyWithinWindow(int secondsPastWindow, bool expectPardon)
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: false, GameStatus.Started, MakeAccounts(PlayerCount));
        Leave(game, 0);
        Backdate(game, 0, LobbyConfiguration.GetQueuePenaltyLateLeaveWindow().Add(TimeSpan.FromSeconds(secondsPastWindow)));

        game.End(GameResult.TeamAWon);

        Assert.Equal(expectPardon ? 0 : 1, OffenseCount(game.Player(0).AccountId));
    }

    [Theory]
    [InlineData(GameResult.TeamAWon)]
    [InlineData(GameResult.TeamBWon)]
    [InlineData(GameResult.TieGame)]
    public void GameEndedByAdminRightAfterLeaving_KeepsLeaverPenalized(GameResult result)
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: false, GameStatus.Started, MakeAccounts(PlayerCount));
        Leave(game, 0);

        game.AdminEndGame(result); // in-game admin commands
        game.End(result);

        Assert.Equal(1, OffenseCount(game.Player(0).AccountId));
    }

    [Fact]
    public void LeavingAgainRightBeforeWin_PardonedAsOneOffense()
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: false, GameStatus.Started, MakeAccounts(PlayerCount));
        long leaver = game.Player(0).AccountId;
        SetPriorOffenses(leaver, 1);
        LeaveEarly(game, 0);
        game.Player(0).ReplacedWithBots = false; // reconnected (Game.ReconnectPlayer)
        Penalties(leaver)!.QueueDodgeBlockTimeout = DateTime.UtcNow.AddSeconds(-1); // ran out while back in the game
        Leave(game, 0);

        game.End(GameResult.TeamAWon);

        Assert.Equal(1, OffenseCount(leaver));
    }

    [Theory]
    [InlineData(true, GameStatus.FreelancerSelecting, true)]
    [InlineData(true, GameStatus.LoadoutSelecting, true)]
    [InlineData(true, GameStatus.Launching, true)]
    [InlineData(false, GameStatus.FreelancerSelecting, false)]
    [InlineData(false, GameStatus.LoadoutSelecting, false)]
    public void LeavingBeforeLaunch_CancelsMatchRightAway(bool draft, GameStatus status, bool expectPenalty)
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft, status, MakeAccounts(PlayerCount));

        game.DisconnectPlayer(game.Player(0).AccountId); // GameLifecycleModule.HandleLeaveGameRequest

        Assert.True(game.IsCancelled);
        Assert.Equal(expectPenalty ? 1 : 0, OffenseCount(game.Player(0).AccountId));
    }

    [Fact]
    public void DisconnectingFromLobbyBeforeLaunch_CancelsMatchRightAway()
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: true, GameStatus.FreelancerSelecting, MakeAccounts(PlayerCount));

        game.OnPlayerDisconnectedFromLobby(game.Player(0).AccountId);

        Assert.True(game.IsCancelled);
        Assert.Equal(1, OffenseCount(game.Player(0).AccountId));
    }

    [Theory]
    [InlineData(GameStatus.Loading)]
    [InlineData(GameStatus.Started)]
    public void LeavingLaunchedGame_DoesNotCancelMatch(GameStatus status)
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: true, status, MakeAccounts(PlayerCount));

        game.DisconnectPlayer(game.Player(0).AccountId);
        game.OnPlayerDisconnectedFromLobby(game.Player(0).AccountId);

        Assert.False(game.IsCancelled);
    }

    [Fact]
    public void CancelledMatch_CancellingAgain_DoesNotPenalizeAnyoneElse()
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: true, GameStatus.FreelancerSelecting, MakeAccounts(PlayerCount));
        game.CancelBecauseOf(3);

        // PvpGame.StartGameAsync's next connectivity check: everyone has left the canceled game
        game.CancelBecauseOf(0);

        Assert.True(game.IsCancelled);
        Assert.Equal(1, OffenseCount(game.Player(3).AccountId));
        Assert.Equal(0, OffenseCount(game.Player(0).AccountId));
    }

    [Fact]
    public void AdminEndingFinishedGameWithNoResult_KeepsItsResult()
    {
        TestGame game = new(draft: false, GameStatus.Started, MakeAccounts(PlayerCount));
        game.End(GameResult.TeamAWon);

        game.AdminEndGame(GameResult.NoResult);

        Assert.True(game.HasResult);
    }

    [Fact]
    public void LobbyShutdown_PardonsLeaversOfRunningMatch()
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: false, GameStatus.Started, MakeAccounts(PlayerCount));
        Leave(game, 0);
        IGameRegistry registry = new GameManager(new ServerManager());
        registry.RegisterGame(game.ProcessCode, game);

        registry.StopAllGames();

        Assert.Equal(0, OffenseCount(game.Player(0).AccountId));
    }

    [Fact]
    public void LobbyShutdown_KeepsPenaltiesOfFinishedMatch()
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: false, GameStatus.Started, MakeAccounts(PlayerCount));
        LeaveEarly(game, 0);
        game.End(GameResult.TeamAWon);
        IGameRegistry registry = new GameManager(new ServerManager());
        registry.RegisterGame(game.ProcessCode, game);

        registry.StopAllGames();

        Assert.Equal(1, OffenseCount(game.Player(0).AccountId));
    }

    [Fact]
    public void CancelledDraftEndingWithoutResult_KeepsDodgerPenalized()
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: true, GameStatus.LoadoutSelecting, MakeAccounts(PlayerCount));
        game.CancelBecauseOf(0);

        // The end of a game whose server was lost. Game.OnServerDisconnect no longer ends a cancelled match, which its
        // shut-down server disconnecting would; the penalty pass keeps the dodger's penalty all the same.
        game.End(null);

        Assert.Equal(1, OffenseCount(game.Player(0).AccountId));
    }

    [Theory]
    [InlineData(GameResult.TeamAWon, true)]
    [InlineData(GameResult.NoResult, false)]
    [InlineData(null, false)]
    public void LeavingRightAfterGameEnded_BlockedOnlyAfterResult(GameResult? result, bool expectBlock)
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: false, GameStatus.Started, MakeAccounts(PlayerCount));
        game.End(result);

        Leave(game, 0);

        DateTime blockTimeout = Penalties(game.Player(0).AccountId)?.QueueDodgeBlockTimeout ?? DateTime.MinValue;
        Assert.Equal(expectBlock, blockTimeout > DateTime.UtcNow);
        Assert.Equal(0, OffenseCount(game.Player(0).AccountId)); // not an offense
    }

    // --- Pardons ---

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pardon_ForgivesLeaverAndCutsBlock(bool draft)
    {
        using ClientNotifierScope scope = new(Lobby);
        TestGame game = new(draft, GameStatus.Started, MakeAccounts(PlayerCount));
        long leaver = game.Player(0).AccountId;
        Leave(game, 0);

        Lobby.Penalties.PardonQueuePenalties(game, QueuePenaltyManager.PardonReason.NoResult);

        Assert.Equal(0, OffenseCount(leaver));
        Assert.True(Penalties(leaver)!.QueueDodgeBlockTimeout <= DateTime.UtcNow.AddSeconds(15));
        Assert.Contains(scope.Notifier.SystemMessages, m => m.AccountId == leaver);
    }

    [Fact]
    public void Pardon_ForgivesLeaverWhoseBlockRanOut()
    {
        using ClientNotifierScope scope = new(Lobby);
        TestGame game = new(draft: false, GameStatus.Started, MakeAccounts(PlayerCount));
        long leaver = game.Player(0).AccountId;
        Leave(game, 0);
        Penalties(leaver)!.QueueDodgeBlockTimeout = DateTime.UtcNow.AddSeconds(-1);

        Lobby.Penalties.PardonQueuePenalties(game, QueuePenaltyManager.PardonReason.NoResult);

        Assert.Equal(0, OffenseCount(leaver));
        Assert.DoesNotContain(scope.Notifier.SystemMessages, m => m.AccountId == leaver); // no block left to cut
    }

    [Fact]
    public void Pardon_OnlyForgivesPenaltiesFromThisGame()
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: false, GameStatus.Started, MakeAccounts(PlayerCount));
        long stayer = game.Player(1).AccountId;
        SetPriorOffenses(stayer, 2);
        Leave(game, 0);

        Lobby.Penalties.PardonQueuePenalties(game, QueuePenaltyManager.PardonReason.NoResult);

        Assert.Equal(2, OffenseCount(stayer));
    }

    [Fact]
    public void Pardon_ForgivesEachPenaltyOnce()
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: false, GameStatus.Started, MakeAccounts(PlayerCount));
        long leaver = game.Player(0).AccountId;
        SetPriorOffenses(leaver, 1);
        Leave(game, 0);

        Lobby.Penalties.PardonQueuePenalties(game, QueuePenaltyManager.PardonReason.NoResult);
        Lobby.Penalties.PardonQueuePenalties(game, QueuePenaltyManager.PardonReason.NoResult);

        Assert.Equal(1, OffenseCount(leaver));
    }

    [Fact]
    public void Pardon_CameBack_SkipsLeaversWhoDidNotReturn()
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: false, GameStatus.Started, MakeAccounts(PlayerCount));
        Leave(game, 0);
        Leave(game, 1);
        game.Player(1).ReplacedWithBots = false; // reconnected (Game.ReconnectPlayer)

        Lobby.Penalties.PardonQueuePenalties(game, QueuePenaltyManager.PardonReason.CameBack);

        Assert.Equal(1, OffenseCount(game.Player(0).AccountId));
        Assert.Equal(0, OffenseCount(game.Player(1).AccountId));
    }

    // --- Reports for auditing ---

    [Fact]
    public void Penalty_Reported()
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: true, GameStatus.Started, MakeAccounts(PlayerCount));
        long leaver = game.Player(0).AccountId;
        List<QueuePenaltyManager.PenaltyReport> reports = [];
        Action<QueuePenaltyManager.PenaltyReport> handler = r =>
        {
            if (r.Game == game) reports.Add(r);
        };
        Lobby.Penalties.OnPenalty += handler;
        try
        {
            Leave(game, 0);
            game.Player(0).ReplacedWithBots = false; // reconnected (Game.ReconnectPlayer)
            Penalties(leaver)!.QueueDodgeBlockTimeout = DateTime.UtcNow.AddSeconds(-1);
            Leave(game, 0);
        }
        finally
        {
            Lobby.Penalties.OnPenalty -= handler;
        }

        TimeSpan draftBase = LobbyConfiguration.GetQueuePenaltyDraftBaseDuration();
        Assert.Equal(
            [
                new QueuePenaltyManager.PenaltyReport(leaver, game, draftBase, 1, LeftAgain: false),
                new QueuePenaltyManager.PenaltyReport(leaver, game, draftBase, 1, LeftAgain: true),
            ],
            reports);
    }

    [Theory]
    [InlineData(GameResult.TeamAWon)]
    [InlineData(GameResult.NoResult)]
    public void Pardon_ReportedWithReason(GameResult result)
    {
        using ClientNotifierScope _ = new(Lobby);
        TestGame game = new(draft: false, GameStatus.Started, MakeAccounts(PlayerCount));
        LeaveEarly(game, 0);
        LeaveEarly(game, 1);
        game.Player(1).ReplacedWithBots = false; // reconnected (Game.ReconnectPlayer)
        Leave(game, 2);
        List<QueuePenaltyManager.PardonReport> reports = [];
        Action<QueuePenaltyManager.PardonReport> handler = r =>
        {
            if (r.Game == game) reports.Add(r);
        };
        Lobby.Penalties.OnPardon += handler;
        try
        {
            game.End(result);
        }
        finally
        {
            Lobby.Penalties.OnPardon -= handler;
        }

        QueuePenaltyManager.PardonReport[] expected = result == GameResult.NoResult
            ?
            [
                new(game.Player(0).AccountId, game, QueuePenaltyManager.PardonReason.NoResult, 0),
                new(game.Player(1).AccountId, game, QueuePenaltyManager.PardonReason.NoResult, 0),
                new(game.Player(2).AccountId, game, QueuePenaltyManager.PardonReason.NoResult, 0),
            ]
            :
            [
                new(game.Player(1).AccountId, game, QueuePenaltyManager.PardonReason.CameBack, 0),
                new(game.Player(2).AccountId, game, QueuePenaltyManager.PardonReason.LeftNearEnd, 0),
            ];
        Assert.Equal(expected.OrderBy(r => r.AccountId), reports.OrderBy(r => r.AccountId));
    }
}
