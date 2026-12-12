using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Chat;
using CentralServer.LobbyServer.Group;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="MapPickBanManager"/>, each on a manager of its own over in-memory accounts and a real group
/// registry. A player is online, in a solo group, once the test logs them in. The bot's whispers to online players
/// and what the groups are told are recorded, and a captain answers by whispering to the bot
/// (<see cref="RecordingBotChat"/>). Time passes only when the test says so, and then the service that makes the
/// overdue choices runs. The maps chosen at random are the ones at <see cref="ScriptedRandom.Index"/>.
/// </summary>
public class MapPickBanManagerTest : EvosTest
{
    private const string Bot = "Maps";
    private const long Admin = 7;

    // The default pool, in order
    private static readonly string[] Pool =
    [
        "Flyway Freighter", "Hexcelence", "EvoS Labs", "Oblivion", "Omni Reactor Core", "Hyperforge", "Cloudspire",
    ];

    private readonly long A = TestIds.Next();
    private readonly long B = TestIds.Next();
    private readonly long C = TestIds.Next();
    private readonly long Mate = TestIds.Next();
    private readonly long Outsider = TestIds.Next();

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly AccountDao _accounts = DB.CreateInMemory().AccountDao;
    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingClientNotifier _notifier = new();
    private readonly RecordingBotChat _chat = new();
    private readonly ScriptedRandom _random = new();
    private readonly GroupManager _groups;
    private readonly MapPickBanManager _manager;

    public MapPickBanManagerTest(ITestOutputHelper output) : base(output)
    {
        foreach (long accountId in new[] { A, B, C, Mate, Outsider })
        {
            _accounts.CreateAccount(TestAccountHelper.MakeAccount(accountId, $"maps{accountId}", 1500, 0, ""));
        }
        _groups = new GroupManager(_sessions, _notifier, _accounts, _time);
        _manager = new MapPickBanManager(_accounts, _sessions, _groups, _notifier, _chat, _time, _random);
    }

    private sealed class ScriptedRandom : Random
    {
        public int Index { get; set; }

        public override int Next(int maxValue) => Index;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private void LogIn(params long[] accountIds)
    {
        foreach (long accountId in accountIds)
        {
            _sessions.OnPlayerReady(_sessions.StartSession(accountId));
        }
    }

    private void LogOut(long accountId) => _sessions.EndSession(accountId);

    private void JoinGroupOf(long captain, long member) => _groups.JoinGroup(_groups.GetGroupID(captain), member);

    private MapPickBanStatus Start(
        int pickCount = 3,
        IReadOnlyList<string>? maps = null,
        TimeSpan? stepTime = null,
        long? captainA = null,
        long? captainB = null)
    {
        MapPickBanResult result = _manager.Start(captainA ?? A, captainB ?? B, pickCount, maps, stepTime, Admin);
        Assert.True(result.Succeeded, result.Message);
        return result.Session!;
    }

    private MapPickBanError StartError(
        int pickCount = 3,
        IReadOnlyList<string>? maps = null,
        TimeSpan? stepTime = null,
        long? captainA = null,
        long? captainB = null)
    {
        MapPickBanResult result = _manager.Start(captainA ?? A, captainB ?? B, pickCount, maps, stepTime, Admin);
        Assert.Null(result.Session);
        return result.Error;
    }

    // Time passes, and then the service runs
    private void Wait(TimeSpan time)
    {
        _time.Advance(time);
        _manager.ProcessDue();
    }

    private void Say(long captain, string text) => _chat.WhisperToBot(captain, Bot, text);

    private MapPickBanStatus Session(MapPickBanStatus session) => _manager.GetSession(session.Id)!;

    private string Handle(long accountId) => _accounts.GetAccount(accountId).Handle;

    // What the bot whispered to the player, oldest first
    private List<string> Whispers(long accountId) =>
        _chat.Whispers.Where(w => w.AccountId == accountId).Select(w => w.Text).ToList();

    // What the player was told as a system message, oldest first
    private List<string> Told(long accountId) =>
        _notifier.SystemMessageTexts.Where(m => m.AccountId == accountId).Select(m => m.Text).ToList();

    private static string Prompt(MapPickBanAction action, IEnumerable<string> maps, string time)
    {
        string verb = action == MapPickBanAction.Ban ? "Ban" : "Pick";
        string past = action == MapPickBanAction.Ban ? "banned" : "picked";
        string list = string.Concat(maps.Select((map, i) => $"  {i + 1}. {map}\n"));
        return $"{verb} a map:\n{list}(Reply with a number or map name within {time}, or a map is {past} at random)";
    }

    private static List<string> Names(IEnumerable<MapOption> maps) => maps.Select(m => m.DisplayName).ToList();

    private static List<(MapPickBanAction, long, string, bool)> Steps(MapPickBanStatus session) =>
        session.Choices.Select(c => (c.Action, c.CaptainAccountId, c.Map.DisplayName, c.Random)).ToList();

    // So that a whisper typed to the bot's name reaches it
    [Fact]
    public void NamesItsBotToTheChat()
    {
        Assert.Equal([Bot], _chat.Bots);
    }

    [Fact]
    public void Start_AsksCaptainAForTheFirstBanAndTellsBothGroups()
    {
        LogIn(A, B, Mate, Outsider);
        JoinGroupOf(A, Mate);

        MapPickBanStatus session = Start();

        Assert.Equal((A, B, 3), (session.CaptainAAccountId, session.CaptainBAccountId, session.PickCount));
        Assert.Equal(MapPickBanManager.DefaultPool, session.Pool.Select(m => m.Name));
        Assert.Equal(Pool, Names(session.Pool));
        Assert.Equal(MapPickBanManager.DefaultStepTime, session.StepTime);
        Assert.Equal(Admin, session.StartedByAccountId);
        Assert.Null(session.Owner);
        Assert.Equal(Now, session.StartedAt);
        Assert.Equal(MapPickBanState.InProgress, session.State);
        Assert.Empty(session.Choices);
        Assert.Equal(6, session.TotalSteps);
        Assert.Equal(A, session.CurrentCaptainAccountId);
        Assert.Equal(MapPickBanAction.Ban, session.CurrentAction);
        Assert.Equal(Now.AddMinutes(2), session.StepDeadline);
        Assert.Empty(session.Result);
        Assert.Null(session.FinishedAt);

        Assert.Equal([Prompt(MapPickBanAction.Ban, Pool, "2 minutes")], Whispers(A));
        Assert.Empty(Whispers(B));
        Assert.True(_chat.Listens(Bot, A));
        Assert.True(_chat.Listens(Bot, B));
        string started = $"{Handle(A)} and {Handle(B)} are picking 3 maps for this match";
        Assert.All(new[] { A, B, Mate }, id => Assert.Equal([started], Told(id)));
        Assert.Empty(Told(Outsider));
        Assert.Equal(session.Id, Assert.Single(_manager.GetSessions()).Id);
        Assert.Equal(A, Session(session).CurrentCaptainAccountId);
    }

    [Fact]
    public void Start_TakesThePoolAndTheStepTimeGiven()
    {
        LogIn(A, B);
        string[] maps =
        [
            "SkywaySnow_Deathmatch", "Skyway_Deathmatch", "RobotFactory_Deathmatch", "Reactor_Deathmatch",
            "Oblivion_Deathmatch", "EvosLab_Deathmatch", "Casino01_Deathmatch",
        ];

        MapPickBanStatus session = Start(1, maps, TimeSpan.FromSeconds(90));

        Assert.Equal(maps, session.Pool.Select(m => m.Name));
        Assert.Equal(TimeSpan.FromSeconds(90), session.StepTime);
        Assert.Equal(Now.AddSeconds(90), session.StepDeadline);
        Assert.Equal(
            [Prompt(MapPickBanAction.Ban, Names(session.Pool), "90 seconds")],
            Whispers(A));
        Assert.Equal([$"{Handle(A)} and {Handle(B)} are picking 1 map for this match"], Told(A));
    }

    [Fact]
    public void Start_TakesTheLimitsOfTheStepTime()
    {
        LogIn(A, B);

        MapPickBanStatus shortest = Start(stepTime: MapPickBanManager.MinStepTime);
        _manager.Abort(shortest.Id);
        MapPickBanStatus longest = Start(stepTime: MapPickBanManager.MaxStepTime);

        Assert.Equal(Prompt(MapPickBanAction.Ban, Pool, "30 seconds"), Whispers(A)[0]);
        Assert.Equal(Prompt(MapPickBanAction.Ban, Pool, "10 minutes"), Whispers(A)[1]);
        Assert.Equal(MapPickBanManager.MaxStepTime, longest.StepTime);
    }

    [Fact]
    public void Start_RefusesAWrongRequest()
    {
        LogIn(A, B);
        string[] pool = MapPickBanManager.DefaultPool.ToArray();

        Assert.All(new[] { 0, 2, 4, 6, 7 }, count => Assert.Equal(MapPickBanError.InvalidRequest, StartError(count)));
        Assert.Equal(MapPickBanError.InvalidRequest, StartError(captainB: A));
        Assert.Equal(MapPickBanError.InvalidRequest,
            StartError(stepTime: MapPickBanManager.MinStepTime - TimeSpan.FromSeconds(1)));
        Assert.Equal(MapPickBanError.InvalidRequest,
            StartError(stepTime: MapPickBanManager.MaxStepTime + TimeSpan.FromSeconds(1)));
        Assert.Equal(MapPickBanError.InvalidRequest, StartError(maps: pool[..6]));
        Assert.Equal(MapPickBanError.InvalidRequest, StartError(maps: [..pool, "SkywaySnow_Deathmatch"]));
        Assert.Equal(MapPickBanError.InvalidRequest, StartError(maps: [..pool[..6], pool[0]]));
        Assert.Equal(MapPickBanError.InvalidRequest, StartError(maps: [..pool[..6], "Nowhere"]));
        Assert.Equal(MapPickBanError.InvalidRequest, StartError(maps: [..pool[..6], null!]));

        Assert.Empty(_chat.Whispers);
        Assert.False(_chat.Listens(Bot, A));
        Assert.Empty(_manager.GetSessions());
    }

    [Fact]
    public void Start_RefusesAnUnknownPlayer()
    {
        LogIn(A);

        Assert.Equal(MapPickBanError.UnknownPlayer, StartError(captainB: TestIds.Next()));
        Assert.Equal(MapPickBanError.UnknownPlayer, StartError(captainA: TestIds.Next()));
    }

    [Fact]
    public void Start_RefusesAnOfflineCaptain()
    {
        LogIn(A);

        MapPickBanResult result = _manager.Start(A, B, 3, null, null, Admin);

        Assert.Equal(MapPickBanError.CaptainOffline, result.Error);
        Assert.Contains(Handle(B), result.Message);
        Assert.Empty(_chat.Whispers);
        Assert.Empty(Told(A));
        Assert.False(_chat.Listens(Bot, A));
        Assert.Empty(_manager.GetSessions());
    }

    [Fact]
    public void Start_RefusesACaptainInAnotherSession()
    {
        LogIn(A, B, C, Outsider);
        MapPickBanStatus first = Start();

        MapPickBanResult result = _manager.Start(C, A, 3, null, null, Admin);

        Assert.Equal(MapPickBanError.CaptainBusy, result.Error);
        Assert.Contains(first.Id.ToString(), result.Message);
        Assert.Equal(MapPickBanError.CaptainBusy, StartError(captainA: B, captainB: C));
        Assert.Empty(Whispers(C));
        Start(captainA: C, captainB: Outsider);
        Assert.Equal(2, _manager.GetSessions().Count);
    }

    // Run as an admin's is, and kept with the token
    [Fact]
    public void Start_ByAService_TheTokensSession()
    {
        LogIn(A, B, C);
        ServiceTokenOwner token = new("token id", "site");

        MapPickBanResult result = _manager.Start(A, B, 3, null, null, token);

        Assert.True(result.Succeeded, result.Message);
        Assert.Null(result.Session!.StartedByAccountId);
        Assert.Equal(token, result.Session.Owner);
        Assert.Equal(token, Session(result.Session).Owner);
        Assert.Equal([Prompt(MapPickBanAction.Ban, Pool, "2 minutes")], Whispers(A));
        Assert.True(_chat.Listens(Bot, B));
        // A captain is in one session at a time, whoever started it
        Assert.Equal(MapPickBanError.CaptainBusy, StartError(captainA: C, captainB: B));
    }

    [Fact]
    public void Draft_ThreeMaps_BansPicksAndTellsTheResult()
    {
        LogIn(A, B, Mate);
        JoinGroupOf(B, Mate);
        MapPickBanStatus session = Start();

        Say(A, "1");
        Assert.Contains($"{Handle(A)} bans Flyway Freighter", Told(Mate));
        Assert.Equal([Prompt(MapPickBanAction.Ban, Pool[1..], "2 minutes")], Whispers(B));
        Say(B, "  hexcelence ");
        Assert.Equal(Prompt(MapPickBanAction.Pick, Pool[2..], "2 minutes"), Whispers(A)[^1]);
        Say(A, "oblivion_deathmatch");
        Say(B, "4");
        Assert.Equal(Prompt(MapPickBanAction.Ban, ["EvoS Labs", "Omni Reactor Core", "Hyperforge"], "2 minutes"),
            Whispers(A)[^1]);
        Say(A, "1");
        _time.Advance(TimeSpan.FromSeconds(10));
        Say(B, "Hyperforge");

        session = Session(session);
        Assert.Equal(MapPickBanState.Completed, session.State);
        Assert.Equal(Now, session.FinishedAt);
        Assert.Null(session.CurrentCaptainAccountId);
        Assert.Null(session.CurrentAction);
        Assert.Null(session.StepDeadline);
        Assert.Equal(["Oblivion", "Cloudspire", "Omni Reactor Core"], Names(session.Result));
        Assert.Equal(
            [
                (MapPickBanAction.Ban, A, "Flyway Freighter", false),
                (MapPickBanAction.Ban, B, "Hexcelence", false),
                (MapPickBanAction.Pick, A, "Oblivion", false),
                (MapPickBanAction.Pick, B, "Cloudspire", false),
                (MapPickBanAction.Ban, A, "EvoS Labs", false),
                (MapPickBanAction.Ban, B, "Hyperforge", false),
            ],
            Steps(session));
        Assert.Equal(Now, session.Choices[^1].At);
        Assert.Equal(Now.AddSeconds(-10), session.Choices[^2].At);

        Assert.Equal(
            [
                $"{Handle(A)} and {Handle(B)} are picking 3 maps for this match",
                $"{Handle(A)} bans Flyway Freighter",
                $"{Handle(B)} bans Hexcelence",
                $"{Handle(A)} picks Oblivion",
                $"{Handle(B)} picks Cloudspire",
                $"{Handle(A)} bans EvoS Labs",
                $"{Handle(B)} bans Hyperforge",
                "Map pick/ban complete! Result:\n"
                + $"  1. Oblivion (picked by {Handle(A)})\n"
                + $"  2. Cloudspire (picked by {Handle(B)})\n"
                + "  3. Omni Reactor Core (final map)",
            ],
            Told(Mate));
        Assert.Equal(Told(Mate), Told(A));
        Assert.Equal(3, Whispers(A).Count);
        Assert.Equal(3, Whispers(B).Count);
        Assert.False(_chat.Listens(Bot, A));
        Assert.False(_chat.Listens(Bot, B));
        Assert.Equal(MapPickBanState.InProgress, Start().State);
    }

    [Theory]
    [InlineData(1, "BBBBBB")]
    [InlineData(3, "BBPPBB")]
    [InlineData(5, "BBPPPP")]
    public void Draft_TheCaptainsTakeTurnsBanningAndPicking(int pickCount, string steps)
    {
        LogIn(A, B);
        MapPickBanStatus session = Start(pickCount);

        for (int i = 0; i < 6; i++)
        {
            Say(i % 2 == 0 ? A : B, "1");
        }

        session = Session(session);
        Assert.Equal(MapPickBanState.Completed, session.State);
        Assert.Equal(steps, string.Concat(session.Choices.Select(c => c.Action == MapPickBanAction.Ban ? "B" : "P")));
        Assert.Equal([A, B, A, B, A, B], session.Choices.Select(c => c.CaptainAccountId));
        Assert.Equal(pickCount, session.Result.Count);
        Assert.Equal(session.Result.Count, session.Result.Distinct().Count());
    }

    [Fact]
    public void Whisper_OutOfTurn_ToldWhoseTurnItIs()
    {
        LogIn(A, B);
        MapPickBanStatus session = Start();

        Say(B, "1");

        Assert.Equal([$"It is {Handle(A)}'s turn to ban a map"], Whispers(B));
        Assert.Empty(Session(session).Choices);
    }

    [Fact]
    public void Whisper_NoMapLeftNamed_AskedAgainWithTheTimeLeft()
    {
        LogIn(A, B);
        MapPickBanStatus session = Start();
        Say(A, "1");
        _time.Advance(TimeSpan.FromSeconds(30));

        Say(B, "7");
        Say(B, "Flyway Freighter");
        Say(B, "");

        List<string> left = Pool[1..].ToList();
        string again = "\n\n" + Prompt(MapPickBanAction.Ban, left, "90 seconds");
        Assert.Equal(
            [
                Prompt(MapPickBanAction.Ban, left, "2 minutes"),
                "Invalid choice. Number must be between 1 and 6." + again,
                "Invalid choice. No map found. Use a number or the exact map name." + again,
                "Invalid choice. No map found. Use a number or the exact map name." + again,
            ],
            Whispers(B));
        Assert.Single(Session(session).Choices);
        Assert.Equal(B, Session(session).CurrentCaptainAccountId);
    }

    [Fact]
    public void TimeUp_TheMapIsChosenAtRandomAndTheNextCaptainAsked()
    {
        LogIn(A, B, Mate);
        JoinGroupOf(A, Mate);
        MapPickBanStatus session = Start();
        _random.Index = 2;

        Wait(TimeSpan.FromMinutes(2) - TimeSpan.FromSeconds(1));
        Assert.Empty(Session(session).Choices);
        Wait(TimeSpan.FromSeconds(1));

        session = Session(session);
        Assert.Equal([(MapPickBanAction.Ban, A, "EvoS Labs", true)], Steps(session));
        Assert.Equal(Now, session.Choices[0].At);
        Assert.Equal(B, session.CurrentCaptainAccountId);
        Assert.Equal(Now.AddMinutes(2), session.StepDeadline);
        Assert.Equal($"{Handle(A)} did not answer in time: EvoS Labs is banned at random", Told(Mate)[^1]);
        Assert.Equal(Told(Mate), Told(B));
        Assert.Equal(
            [Prompt(MapPickBanAction.Ban, ["Flyway Freighter", "Hexcelence", ..Pool[3..]], "2 minutes")],
            Whispers(B));
    }

    [Fact]
    public void TimeUp_ACaptainWhoNeverAnswers_TheSessionStillCompletes()
    {
        LogIn(A, B);
        MapPickBanStatus session = Start(5);

        for (int i = 0; i < 3; i++)
        {
            Say(A, "1");
            Wait(TimeSpan.FromMinutes(2));
        }

        session = Session(session);
        Assert.Equal(MapPickBanState.Completed, session.State);
        Assert.Equal(
            [
                (MapPickBanAction.Ban, A, "Flyway Freighter", false),
                (MapPickBanAction.Ban, B, "Hexcelence", true),
                (MapPickBanAction.Pick, A, "EvoS Labs", false),
                (MapPickBanAction.Pick, B, "Oblivion", true),
                (MapPickBanAction.Pick, A, "Omni Reactor Core", false),
                (MapPickBanAction.Pick, B, "Hyperforge", true),
            ],
            Steps(session));
        Assert.Equal(["EvoS Labs", "Oblivion", "Omni Reactor Core", "Hyperforge", "Cloudspire"], Names(session.Result));
        Assert.Equal(
            "Map pick/ban complete! Result:\n"
            + $"  1. EvoS Labs (picked by {Handle(A)})\n"
            + $"  2. Oblivion (picked by {Handle(B)} at random)\n"
            + $"  3. Omni Reactor Core (picked by {Handle(A)})\n"
            + $"  4. Hyperforge (picked by {Handle(B)} at random)\n"
            + "  5. Cloudspire (final map)",
            Told(A)[^1]);
        Assert.False(_chat.Listens(Bot, B));
    }

    // Before the service runs: the map is chosen at random as the service would have, and the answer not taken
    [Fact]
    public void TimeUp_AnAnswerAfterIt_TooLate()
    {
        LogIn(A, B);
        MapPickBanStatus session = Start();
        _random.Index = 6;
        _time.Advance(TimeSpan.FromMinutes(2));

        Say(A, "1");

        session = Session(session);
        Assert.Equal([(MapPickBanAction.Ban, A, "Cloudspire", true)], Steps(session));
        Assert.Equal(B, session.CurrentCaptainAccountId);
        Assert.Single(Whispers(A));
        Assert.Equal($"{Handle(A)} did not answer in time: Cloudspire is banned at random", Told(A)[^1]);
        Assert.Equal([Prompt(MapPickBanAction.Ban, Pool[..6], "2 minutes")], Whispers(B));
    }

    [Fact]
    public void TimeUp_AnOfflineCaptain_ChosenAtRandomAndNotWhispered()
    {
        LogIn(A, B);
        MapPickBanStatus session = Start();
        Say(A, "1");
        LogOut(B);
        Assert.Single(Whispers(B));

        Wait(TimeSpan.FromMinutes(2));

        session = Session(session);
        Assert.Equal(2, session.Choices.Count);
        Assert.True(session.Choices[1].Random);
        Assert.Single(Whispers(B));
        Assert.Equal(2, Whispers(A).Count);
    }

    [Fact]
    public void LogIn_ACaptainWhoseTurnItIs_AskedAgainWithTheTimeLeft()
    {
        LogIn(A, B, Outsider);
        MapPickBanStatus session = Start();
        LogOut(A);
        _time.Advance(TimeSpan.FromSeconds(45));

        LogIn(A, Outsider);

        Assert.Equal(Prompt(MapPickBanAction.Ban, Pool, "75 seconds"), Whispers(A)[^1]);
        Assert.Equal(2, Whispers(A).Count);
        Assert.Empty(Whispers(Outsider));
        Say(A, "1");
        Assert.Single(Session(session).Choices);
    }

    [Fact]
    public void LogIn_AWaitingCaptain_ToldWhoseTurnItIs()
    {
        LogIn(A, B);
        Start();
        LogOut(B);

        LogIn(B);

        Assert.Equal([$"It is {Handle(A)}'s turn to ban a map"], Whispers(B));
    }

    [Fact]
    public void LogIn_AfterTheTimeIsUp_NotAsked()
    {
        LogIn(A, B);
        MapPickBanStatus session = Start();
        LogOut(A);
        _time.Advance(TimeSpan.FromMinutes(2));

        LogIn(A);

        Assert.Single(Whispers(A));
        Assert.Empty(Session(session).Choices);
    }

    [Fact]
    public void Abort_EndsTheSessionWithNoResult()
    {
        LogIn(A, B, Mate);
        JoinGroupOf(A, Mate);
        MapPickBanStatus session = Start();
        Say(A, "1");
        _time.Advance(TimeSpan.FromSeconds(10));

        MapPickBanResult result = _manager.Abort(session.Id);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(MapPickBanState.Aborted, result.Session!.State);
        Assert.Equal(Now, result.Session.FinishedAt);
        Assert.Null(result.Session.CurrentCaptainAccountId);
        Assert.Null(result.Session.StepDeadline);
        Assert.Single(result.Session.Choices);
        Assert.Empty(result.Session.Result);
        Assert.Equal(MapPickBanState.Aborted, Session(session).State);
        string aborted = $"The map pick/ban of {Handle(A)} and {Handle(B)} was aborted";
        Assert.All(new[] { A, B, Mate }, id => Assert.Equal(aborted, Told(id)[^1]));
        Assert.False(_chat.Listens(Bot, A));
        Assert.False(_chat.Listens(Bot, B));

        Wait(TimeSpan.FromMinutes(2));
        Assert.Single(Session(session).Choices);
        Assert.Equal(MapPickBanState.InProgress, Start().State);
    }

    [Fact]
    public void Abort_RefusesAFinishedOrUnknownSession()
    {
        LogIn(A, B, C, Outsider);
        MapPickBanStatus aborted = Start();
        _manager.Abort(aborted.Id);
        MapPickBanStatus completed = Start(1, captainA: C, captainB: Outsider);
        for (int i = 0; i < 6; i++)
        {
            Say(i % 2 == 0 ? C : Outsider, "1");
        }

        Assert.Equal(MapPickBanError.NotFound, _manager.Abort(Guid.NewGuid()).Error);
        Assert.Equal(MapPickBanError.NotInProgress, _manager.Abort(aborted.Id).Error);
        Assert.Equal(MapPickBanError.NotInProgress, _manager.Abort(completed.Id).Error);
        Assert.Equal(MapPickBanState.Completed, Session(completed).State);
    }

    [Fact]
    public void Finished_KeptForADay()
    {
        LogIn(A, B, C, Outsider);
        MapPickBanStatus finished = Start();
        _manager.Abort(finished.Id);
        Wait(MapPickBanManager.FinishedLifetime);
        MapPickBanStatus running = Start(captainA: C, captainB: Outsider);

        Assert.NotNull(_manager.GetSession(finished.Id));
        Wait(TimeSpan.FromSeconds(1));

        Assert.Null(_manager.GetSession(finished.Id));
        Assert.Equal(running.Id, Assert.Single(_manager.GetSessions()).Id);
        Assert.Equal(MapPickBanError.NotFound, _manager.Abort(finished.Id).Error);
    }

    [Fact]
    public void GetSessions_NewestFirst()
    {
        LogIn(A, B, C, Outsider);
        MapPickBanStatus first = Start();
        _time.Advance(TimeSpan.FromSeconds(1));
        MapPickBanStatus second = Start(captainA: C, captainB: Outsider);

        Assert.Equal([second.Id, first.Id], _manager.GetSessions().Select(s => s.Id));
    }

    // ---- Telling of the choices and the ends ----

    // Records what the manager raises, in order
    private List<(string What, MapPickBanStatus Session)> RecordRaised()
    {
        List<(string, MapPickBanStatus)> raised = [];
        _manager.ChoiceMade += session => raised.Add(("choice", session));
        _manager.SessionFinished += session => raised.Add(("finished", session));
        return raised;
    }

    // The session as the choice left it, the choice its last one
    [Fact]
    public void Answer_ChoiceMade()
    {
        LogIn(A, B);
        MapPickBanStatus session = Start();
        List<(string What, MapPickBanStatus Session)> raised = RecordRaised();
        _time.Advance(TimeSpan.FromSeconds(10));

        Say(A, "1");

        (string what, MapPickBanStatus status) = Assert.Single(raised);
        Assert.Equal("choice", what);
        Assert.Equal(session.Id, status.Id);
        Assert.Equal([(MapPickBanAction.Ban, A, "Flyway Freighter", false)], Steps(status));
        Assert.Equal(Now, status.Choices[0].At);
        Assert.Equal(MapPickBanState.InProgress, status.State);
        Assert.Equal(B, status.CurrentCaptainAccountId);
    }

    // By the sweep, and by an answer that came too late
    [Fact]
    public void TimeUp_ChoiceMadeAtRandom()
    {
        LogIn(A, B);
        Start();
        List<(string What, MapPickBanStatus Session)> raised = RecordRaised();

        Wait(TimeSpan.FromMinutes(2));
        DateTime swept = Now;
        _time.Advance(TimeSpan.FromMinutes(2));
        Say(B, "1");

        Assert.Equal(["choice", "choice"], raised.Select(r => r.What));
        Assert.Equal([(MapPickBanAction.Ban, A, "Flyway Freighter", true)], Steps(raised[0].Session));
        Assert.Equal(swept, raised[0].Session.Choices[^1].At);
        Assert.Equal((MapPickBanAction.Ban, B, "Hexcelence", true), Steps(raised[1].Session)[^1]);
        Assert.Equal(Now, raised[1].Session.Choices[^1].At);
    }

    [Fact]
    public void TimeUp_ChoiceMadeForEachSession()
    {
        LogIn(A, B, C, Outsider);
        MapPickBanStatus first = Start();
        MapPickBanStatus second = Start(captainA: C, captainB: Outsider);
        List<(string What, MapPickBanStatus Session)> raised = RecordRaised();

        Wait(TimeSpan.FromMinutes(2));

        Assert.All(raised, r => Assert.Equal("choice", r.What));
        Assert.Equal(new[] { first.Id, second.Id }.Order(), raised.Select(r => r.Session.Id).Order());
    }

    // The last turn's choice, then the end, with the session completed in both
    [Fact]
    public void LastTurn_ChoiceMadeThenSessionFinished()
    {
        LogIn(A, B);
        Start(1);
        List<(string What, MapPickBanStatus Session)> raised = RecordRaised();
        for (int i = 0; i < 5; i++)
        {
            Say(i % 2 == 0 ? A : B, "1");
        }
        Assert.All(raised, r => Assert.Equal(MapPickBanState.InProgress, r.Session.State));
        _time.Advance(TimeSpan.FromSeconds(10));

        Say(B, "1");

        Assert.Equal(["choice", "choice", "choice", "choice", "choice", "choice", "finished"],
            raised.Select(r => r.What));
        Assert.All(raised[^2..], r =>
        {
            Assert.Equal(MapPickBanState.Completed, r.Session.State);
            Assert.Equal(6, r.Session.Choices.Count);
            Assert.Equal(Now, r.Session.FinishedAt);
            Assert.Equal(["Cloudspire"], Names(r.Session.Result));
        });
    }

    [Fact]
    public void Abort_SessionFinished()
    {
        LogIn(A, B);
        MapPickBanStatus session = Start();
        Say(A, "1");
        List<(string What, MapPickBanStatus Session)> raised = RecordRaised();
        _time.Advance(TimeSpan.FromSeconds(10));

        _manager.Abort(session.Id);

        (string what, MapPickBanStatus status) = Assert.Single(raised);
        Assert.Equal("finished", what);
        Assert.Equal(session.Id, status.Id);
        Assert.Equal(MapPickBanState.Aborted, status.State);
        Assert.Equal(Now, status.FinishedAt);
        Assert.Single(status.Choices);
    }

    [Fact]
    public void NothingChosenOrFinished_NothingRaised()
    {
        LogIn(A, B, C, Outsider);
        MapPickBanStatus session = Start();
        MapPickBanStatus aborted = Start(captainA: C, captainB: Outsider);
        _manager.Abort(aborted.Id);
        List<(string What, MapPickBanStatus Session)> raised = RecordRaised();

        Say(B, "1");
        Say(A, "no such map");
        _manager.Abort(aborted.Id);
        _manager.Abort(Guid.NewGuid());
        Wait(TimeSpan.FromMinutes(2) - TimeSpan.FromSeconds(1));
        Start(captainA: C, captainB: Outsider);

        Assert.Empty(raised);
        Assert.Empty(Session(session).Choices);
    }

    // A handler may call out, the manager included, from another thread: after an answer, an abort and the sweep
    [Fact]
    public void Raised_OutsideTheLock()
    {
        LogIn(A, B, C, Outsider);
        Start();
        MapPickBanStatus aborted = Start(captainA: C, captainB: Outsider);
        List<bool> managerFree = [];
        void CallIn(MapPickBanStatus _) =>
            managerFree.Add(Task.Run(() => _manager.GetSessions()).Wait(TimeSpan.FromSeconds(10)));
        _manager.ChoiceMade += CallIn;
        _manager.SessionFinished += CallIn;

        Say(A, "1");
        _manager.Abort(aborted.Id);
        Wait(TimeSpan.FromMinutes(2));

        Assert.Equal([true, true, true], managerFree);
    }

    [Fact]
    public void HandlerFails_LoggedAndTheChangeStands()
    {
        LogIn(A, B);
        MapPickBanStatus session = Start();
        _manager.ChoiceMade += _ => throw new InvalidOperationException("handler failed");
        List<(string What, MapPickBanStatus Session)> raised = RecordRaised();
        using LogCapture logs = new();

        Say(A, "1");

        Assert.Single(raised);
        Assert.Single(Session(session).Choices);
        Assert.Equal([Prompt(MapPickBanAction.Ban, Pool[1..], "2 minutes")], Whispers(B));
        Assert.Contains(logs.Mentioning(session.Id.ToString()), e => e.ExceptionObject?.Message == "handler failed");
    }
}
