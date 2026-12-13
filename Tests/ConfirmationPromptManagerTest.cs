using CentralServer.LobbyServer.Chat;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="ConfirmationPromptManager"/>, each on a manager of its own with in-memory DAOs. A player is
/// online once the test logs them in. The bot's whispers are recorded whether the player is online or not, and the
/// player answers by whispering to the bot (<see cref="RecordingChatBotPlatform"/>). Time passes only when the test
/// says so, and then the expiry service runs.
/// </summary>
public class ConfirmationPromptManagerTest : EvosTest
{
    private const string Bot = "Confirm";
    private const long Admin = 7;
    private const string Question = "Play for team A?";
    private static readonly TimeSpan NextDelay = TimeSpan.FromSeconds(5);
    // The caps of a service token's pending prompts, low enough to reach
    private const int MaxPendingPerPlayer = 2;
    private const int MaxPending = 3;

    private static readonly ConfirmationPromptDao.PromptOwner Site = new() { Id = "site id", Name = "site" };
    private static readonly ConfirmationPromptDao.PromptOwner OtherSite = new() { Id = "other id", Name = "other" };

    private readonly long Player = TestIds.Next();
    private readonly long SecondPlayer = TestIds.Next();

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly ConfirmationPromptDao _prompts;
    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingChatBotPlatform _chat = new();
    private readonly ConfirmationPromptManager _manager;

    public ConfirmationPromptManagerTest(ITestOutputHelper output) : base(output)
    {
        DB db = DB.CreateInMemory();
        _prompts = db.ConfirmationPromptDao;
        db.AccountDao.CreateAccount(TestAccountHelper.MakeAccount(Player, $"prompt{Player}", 1500, 0, ""));
        db.AccountDao.CreateAccount(
            TestAccountHelper.MakeAccount(SecondPlayer, $"prompt{SecondPlayer}", 1500, 0, ""));
        _manager = new ConfirmationPromptManager(
            _prompts, db.AccountDao, _sessions, _chat, _time, NextDelay, MaxPendingPerPlayer, MaxPending);
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private void LogIn()
    {
        _sessions.OnPlayerReady(_sessions.StartSession(Player));
    }

    private ConfirmationPromptDao.ConfirmationPrompt Create(string text = Question, TimeSpan? lifetime = null)
    {
        ConfirmationPromptResult result = _manager.Create(Player, text, lifetime, Admin);
        Assert.True(result.Succeeded, result.Message);
        return result.Prompt!;
    }

    // Time passes, and then the expiry service runs
    private void Wait(TimeSpan time)
    {
        _time.Advance(time);
        _manager.ProcessDue();
    }

    private ConfirmationPromptState StateOf(ConfirmationPromptDao.ConfirmationPrompt prompt) =>
        _prompts.Find(prompt.Id)!.State;

    // Whether the bot takes the player's answers: one it does not understand gets the prompt again
    private bool TakesAnswers() => _chat.Answers(Bot, Player, "maybe");

    // What the bot whispered to the player, oldest first
    private List<string> Whispers() =>
        _chat.Whispers.Where(w => w.AccountId == Player).Select(w => w.Text).ToList();

    // The bot showed the player the prompt with this text, and asked for an answer
    private static void AssertShows(string text, string whisper)
    {
        Assert.Equal(text + "\n\n(Reply \"yes\" or \"1\" to confirm, \"no\" or \"0\" to decline)", whisper);
    }

    [Fact]
    public void Create_ShowsThePromptToAnOnlinePlayer()
    {
        LogIn();

        ConfirmationPromptDao.ConfirmationPrompt prompt = Create();

        Assert.Equal(Player, prompt.AccountId);
        Assert.Equal(Question, prompt.Text);
        Assert.Equal(ConfirmationPromptState.Pending, prompt.State);
        Assert.Equal(Now, prompt.CreatedAt);
        Assert.Equal(Admin, prompt.CreatedByAccountId);
        Assert.Null(prompt.Owner);
        Assert.Equal(Now + ConfirmationPromptManager.DefaultLifetime, prompt.ExpiresAt);
        Assert.Null(prompt.FinishedAt);
        Assert.Equal(ConfirmationPromptState.Pending, StateOf(prompt));
        Assert.Single(_chat.Whispers);
        Assert.Equal(Bot, _chat.Whispers[0].Bot);
        AssertShows(Question, Whispers()[0]);
        Assert.True(TakesAnswers());
    }

    // Shown as an admin's is, and stored with the token
    [Fact]
    public void Create_ByAService_TheTokensPrompt()
    {
        LogIn();

        ConfirmationPromptResult result = _manager.Create(Player, Question, null,
            new ConfirmationPromptDao.PromptOwner { Id = "token id", Name = "site" });

        Assert.True(result.Succeeded, result.Message);
        ConfirmationPromptDao.ConfirmationPrompt stored = _prompts.Find(result.Prompt!.Id)!;
        Assert.Null(stored.CreatedByAccountId);
        Assert.Equal(("token id", "site"), (stored.Owner!.Id, stored.Owner.Name));
        AssertShows(Question, Assert.Single(Whispers()));
        Assert.True(TakesAnswers());
    }

    [Fact]
    public void Create_TrimsTheTextAndTakesTheLifetimeGiven()
    {
        ConfirmationPromptDao.ConfirmationPrompt prompt = Create("  " + Question + "\n", TimeSpan.FromMinutes(10));

        Assert.Equal(Question, prompt.Text);
        Assert.Equal(Now.AddMinutes(10), prompt.ExpiresAt);
    }

    [Fact]
    public void Create_TakesTheLimits()
    {
        Create(new string('a', ConfirmationPromptManager.MaxTextLength));
        Create(lifetime: ConfirmationPromptManager.MinLifetime);
        Create(lifetime: ConfirmationPromptManager.MaxLifetime);
    }

    [Fact]
    public void Create_RefusesAWrongRequest()
    {
        LogIn();

        Assert.Equal(ConfirmationPromptError.InvalidRequest, _manager.Create(Player, null, null, Admin).Error);
        Assert.Equal(ConfirmationPromptError.InvalidRequest, _manager.Create(Player, " \n ", null, Admin).Error);
        Assert.Equal(ConfirmationPromptError.InvalidRequest,
            _manager.Create(Player, new string('a', ConfirmationPromptManager.MaxTextLength + 1), null, Admin).Error);
        Assert.Equal(ConfirmationPromptError.InvalidRequest,
            _manager.Create(Player, Question, ConfirmationPromptManager.MinLifetime - TimeSpan.FromSeconds(1), Admin).Error);
        Assert.Equal(ConfirmationPromptError.InvalidRequest,
            _manager.Create(Player, Question, ConfirmationPromptManager.MaxLifetime + TimeSpan.FromSeconds(1), Admin).Error);
        Assert.Equal(ConfirmationPromptError.UnknownPlayer, _manager.Create(TestIds.Next(), Question, null, Admin).Error);

        Assert.Empty(_manager.GetPrompts());
        Assert.Empty(_chat.Whispers);
    }

    [Fact]
    public void Create_ForAnOfflinePlayer_ShowsItAtLogin()
    {
        Create();
        Assert.Empty(_chat.Whispers);
        Assert.False(TakesAnswers());

        LogIn();

        AssertShows(Question, Assert.Single(Whispers()));
        Assert.True(TakesAnswers());
    }

    [Theory]
    [InlineData("yes", ConfirmationPromptState.Confirmed, "Confirmed.")]
    [InlineData(" Yes ", ConfirmationPromptState.Confirmed, "Confirmed.")]
    [InlineData("1", ConfirmationPromptState.Confirmed, "Confirmed.")]
    [InlineData("no", ConfirmationPromptState.Declined, "Declined.")]
    [InlineData("NO", ConfirmationPromptState.Declined, "Declined.")]
    [InlineData("0", ConfirmationPromptState.Declined, "Declined.")]
    public void Answer_FinishesThePrompt(string answer, ConfirmationPromptState state, string reply)
    {
        LogIn();
        ConfirmationPromptDao.ConfirmationPrompt prompt = Create();
        _time.Advance(TimeSpan.FromMinutes(1));

        _chat.WhisperToBot(Player, Bot, answer);

        ConfirmationPromptDao.ConfirmationPrompt answered = _manager.GetPrompt(prompt.Id)!;
        Assert.Equal(state, answered.State);
        Assert.Equal(Now, answered.FinishedAt);
        Assert.Equal(reply, Whispers().Last());
        Assert.False(TakesAnswers());
    }

    [Fact]
    public void Answer_NotUnderstood_AsksAgain()
    {
        LogIn();
        ConfirmationPromptDao.ConfirmationPrompt prompt = Create();

        _chat.WhisperToBot(Player, Bot, " maybe ");

        string whisper = Whispers().Last();
        Assert.StartsWith("Sorry, I didn't understand \"maybe\".\n\n", whisper);
        AssertShows(Question, whisper["Sorry, I didn't understand \"maybe\".\n\n".Length..]);
        Assert.Equal(ConfirmationPromptState.Pending, StateOf(prompt));
        Assert.True(TakesAnswers());
    }

    [Fact]
    public void OnePromptAtATime_TheNextOnceTheDelayIsOver()
    {
        LogIn();
        ConfirmationPromptDao.ConfirmationPrompt first = Create("First?");
        ConfirmationPromptDao.ConfirmationPrompt second = Create("Second?");
        AssertShows("First?", Assert.Single(Whispers()));

        _chat.WhisperToBot(Player, Bot, "yes");
        Wait(NextDelay - TimeSpan.FromSeconds(1));
        Assert.Equal(["Confirmed."], Whispers().Skip(1));
        Assert.False(TakesAnswers());

        Wait(TimeSpan.FromSeconds(1));
        AssertShows("Second?", Whispers().Last());

        _chat.WhisperToBot(Player, Bot, "no");
        Assert.Equal(ConfirmationPromptState.Confirmed, StateOf(first));
        Assert.Equal(ConfirmationPromptState.Declined, StateOf(second));
    }

    [Fact]
    public void Create_WhileThePlayerWaitsForTheNext_ShowsItOnceTheDelayIsOver()
    {
        LogIn();
        Create("First?");
        _chat.WhisperToBot(Player, Bot, "yes");

        Create("Second?");
        Assert.Equal("Confirmed.", Whispers().Last());

        Wait(NextDelay);
        AssertShows("Second?", Whispers().Last());
    }

    [Fact]
    public void Cancel_ThePromptShown_TellsThePlayerAndShowsTheNext()
    {
        LogIn();
        ConfirmationPromptDao.ConfirmationPrompt first = Create("First?");
        Create("Second?");
        _time.Advance(TimeSpan.FromMinutes(1));

        ConfirmationPromptResult result = _manager.Cancel(first.Id);

        Assert.True(result.Succeeded);
        Assert.Equal(ConfirmationPromptState.Cancelled, result.Prompt!.State);
        Assert.Equal(Now, result.Prompt.FinishedAt);
        Assert.Equal(ConfirmationPromptState.Cancelled, StateOf(first));
        Assert.Equal("The request was cancelled.", Whispers().Last());
        Assert.False(TakesAnswers());

        Wait(NextDelay);
        AssertShows("Second?", Whispers().Last());
    }

    [Fact]
    public void Cancel_APromptNotShown_TellsNobody()
    {
        LogIn();
        Create("First?");
        ConfirmationPromptDao.ConfirmationPrompt second = Create("Second?");

        Assert.True(_manager.Cancel(second.Id).Succeeded);
        Assert.Single(Whispers());

        _chat.WhisperToBot(Player, Bot, "yes");
        Wait(NextDelay);
        Assert.Equal(2, Whispers().Count);
        Assert.False(TakesAnswers());
    }

    [Fact]
    public void Cancel_WhileThePlayerIsOffline_TellsNobody()
    {
        LogIn();
        ConfirmationPromptDao.ConfirmationPrompt first = Create("First?");
        Create("Second?");
        _sessions.EndSession(Player);

        Assert.True(_manager.Cancel(first.Id).Succeeded);
        Wait(NextDelay);

        Assert.Single(Whispers());
        LogIn();
        AssertShows("Second?", Whispers().Last());
    }

    [Fact]
    public void Cancel_RefusesAPromptThatIsNotPending()
    {
        LogIn();
        ConfirmationPromptDao.ConfirmationPrompt answered = Create("First?");
        ConfirmationPromptDao.ConfirmationPrompt cancelled = Create("Second?");
        _chat.WhisperToBot(Player, Bot, "yes");
        _manager.Cancel(cancelled.Id);

        Assert.Equal(ConfirmationPromptError.NotPending, _manager.Cancel(answered.Id).Error);
        Assert.Equal(ConfirmationPromptError.NotPending, _manager.Cancel(cancelled.Id).Error);
        Assert.Equal(ConfirmationPromptError.NotFound, _manager.Cancel(Guid.NewGuid()).Error);
        Assert.Equal(ConfirmationPromptState.Confirmed, StateOf(answered));
    }

    [Fact]
    public void Expiry_OfThePromptShown_TellsThePlayerAndShowsTheNext()
    {
        LogIn();
        ConfirmationPromptDao.ConfirmationPrompt first = Create("First?", TimeSpan.FromMinutes(1));
        Create("Second?");

        Wait(TimeSpan.FromSeconds(59));
        Assert.Equal(ConfirmationPromptState.Pending, StateOf(first));

        Wait(TimeSpan.FromSeconds(1));
        Assert.Equal(ConfirmationPromptState.Expired, StateOf(first));
        Assert.Equal(Now, _prompts.Find(first.Id)!.FinishedAt);
        Assert.Equal("This request has expired.", Whispers().Last());
        Assert.False(TakesAnswers());

        Wait(NextDelay);
        AssertShows("Second?", Whispers().Last());
    }

    [Fact]
    public void Expiry_OfAnOfflinePlayersPrompt_TellsNobody()
    {
        ConfirmationPromptDao.ConfirmationPrompt prompt = Create(lifetime: TimeSpan.FromMinutes(1));

        Wait(TimeSpan.FromMinutes(1));
        LogIn();

        Assert.Equal(ConfirmationPromptState.Expired, StateOf(prompt));
        Assert.Empty(_chat.Whispers);
    }

    // Between the expiry and the next run of the service
    [Fact]
    public void Answer_AfterTheExpiry_IsTooLate()
    {
        LogIn();
        ConfirmationPromptDao.ConfirmationPrompt prompt = Create(lifetime: TimeSpan.FromMinutes(1));
        _time.Advance(TimeSpan.FromMinutes(1));

        _chat.WhisperToBot(Player, Bot, "yes");

        Assert.Equal(ConfirmationPromptState.Expired, StateOf(prompt));
        Assert.Equal("This request has expired.", Whispers().Last());
        Assert.False(TakesAnswers());
    }

    // Between the expiry and the next run of the service
    [Fact]
    public void Login_SkipsAnExpiredPrompt()
    {
        ConfirmationPromptDao.ConfirmationPrompt expired = Create("First?", TimeSpan.FromMinutes(1));
        Create("Second?");
        _time.Advance(TimeSpan.FromMinutes(1));

        LogIn();
        AssertShows("Second?", Assert.Single(Whispers()));

        _manager.ProcessDue();
        Assert.Equal(ConfirmationPromptState.Expired, StateOf(expired));
        Assert.Single(Whispers());
    }

    [Fact]
    public void Login_ShowsThePromptAgain()
    {
        LogIn();
        ConfirmationPromptDao.ConfirmationPrompt prompt = Create();
        _sessions.EndSession(Player);

        LogIn();

        Assert.Equal(2, Whispers().Count);
        AssertShows(Question, Whispers().Last());
        _chat.WhisperToBot(Player, Bot, "yes");
        Assert.Equal(ConfirmationPromptState.Confirmed, StateOf(prompt));
    }

    [Fact]
    public void FinishedPrompts_AreKeptForADay()
    {
        LogIn();
        ConfirmationPromptDao.ConfirmationPrompt answered = Create("First?");
        _chat.WhisperToBot(Player, Bot, "yes");
        _time.Advance(TimeSpan.FromSeconds(1));
        ConfirmationPromptDao.ConfirmationPrompt pending = Create("Second?", ConfirmationPromptManager.MaxLifetime);

        _time.Advance(ConfirmationPromptDao.FinishedLifetime - TimeSpan.FromSeconds(1));
        Assert.Equal([pending.Id, answered.Id], _manager.GetPrompts().Select(p => p.Id));
        Assert.NotNull(_manager.GetPrompt(answered.Id));

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([pending.Id], _manager.GetPrompts().Select(p => p.Id));
        Assert.Null(_manager.GetPrompt(answered.Id));
        Assert.Equal(ConfirmationPromptError.NotFound, _manager.Cancel(answered.Id).Error);
        Assert.NotNull(_manager.GetPrompt(pending.Id));
    }

    // ---- A service token's caps ----

    private ConfirmationPromptResult CreateAs(ConfirmationPromptDao.PromptOwner owner, long accountId) =>
        _manager.Create(accountId, Question, null, owner);

    private void AssertCreatedAs(ConfirmationPromptDao.PromptOwner owner, long accountId, int times = 1)
    {
        for (int i = 0; i < times; i++)
        {
            ConfirmationPromptResult result = CreateAs(owner, accountId);
            Assert.True(result.Succeeded, result.Message);
        }
    }

    [Fact]
    public void ServiceCreate_UpToTheCapForThePlayer()
    {
        LogIn();
        AssertCreatedAs(Site, Player, MaxPendingPerPlayer);
        int whispered = _chat.Whispers.Count;

        ConfirmationPromptResult refused = CreateAs(Site, Player);

        Assert.Equal(ConfirmationPromptError.TooManyPendingForPlayer, refused.Error);
        Assert.Null(refused.Prompt);
        Assert.Equal(MaxPendingPerPlayer, _manager.GetPrompts(Site.Id).Count);
        Assert.Equal(whispered, _chat.Whispers.Count);
        // Another token's, an admin's, and the token's for another player are not refused
        AssertCreatedAs(OtherSite, Player);
        Create();
        AssertCreatedAs(Site, SecondPlayer);
    }

    [Fact]
    public void ServiceCreate_UpToTheCapInAll()
    {
        AssertCreatedAs(Site, Player, MaxPendingPerPlayer);
        AssertCreatedAs(Site, SecondPlayer, MaxPending - MaxPendingPerPlayer);

        ConfirmationPromptResult refused = CreateAs(Site, SecondPlayer);

        Assert.Equal(ConfirmationPromptError.TooManyPending, refused.Error);
        Assert.Null(refused.Prompt);
        Assert.Equal(MaxPending, _manager.GetPrompts(Site.Id).Count);
        // Another token's and an admin's are not refused
        AssertCreatedAs(OtherSite, SecondPlayer);
        Assert.True(_manager.Create(SecondPlayer, Question, null, Admin).Succeeded);
        Assert.Equal(MaxPending + 2, _manager.GetPrompts().Count);
    }

    // A finished prompt no longer counts: one answered, then one cancelled
    [Fact]
    public void ServiceCreate_APromptFinished_FreesItsPlace()
    {
        LogIn();
        ConfirmationPromptDao.ConfirmationPrompt shown = CreateAs(Site, Player).Prompt!;
        ConfirmationPromptDao.ConfirmationPrompt cancelled = CreateAs(Site, Player).Prompt!;
        AssertCreatedAs(Site, SecondPlayer, MaxPending - MaxPendingPerPlayer);
        Assert.Equal(ConfirmationPromptError.TooManyPendingForPlayer, CreateAs(Site, Player).Error);

        _chat.WhisperToBot(Player, Bot, "yes");
        AssertCreatedAs(Site, Player);
        Assert.Equal(ConfirmationPromptError.TooManyPending, CreateAs(Site, SecondPlayer).Error);

        _manager.Cancel(cancelled.Id);
        AssertCreatedAs(Site, SecondPlayer);

        Assert.Equal(ConfirmationPromptState.Confirmed, StateOf(shown));
    }

    // ---- Telling of the ends ----

    // Records what the manager raises, in order
    private List<ConfirmationPromptDao.ConfirmationPrompt> RecordFinished()
    {
        List<ConfirmationPromptDao.ConfirmationPrompt> raised = [];
        _manager.PromptFinished += raised.Add;
        return raised;
    }

    // The prompt as it finished, then
    private void AssertFinished(
        ConfirmationPromptDao.ConfirmationPrompt raised,
        ConfirmationPromptDao.ConfirmationPrompt prompt,
        ConfirmationPromptState state)
    {
        Assert.Equal(prompt.Id, raised.Id);
        Assert.Equal(state, raised.State);
        Assert.Equal(Now, raised.FinishedAt);
        Assert.Equal(state, StateOf(prompt));
    }

    [Theory]
    [InlineData("yes", ConfirmationPromptState.Confirmed)]
    [InlineData("no", ConfirmationPromptState.Declined)]
    public void Answer_PromptFinished(string answer, ConfirmationPromptState state)
    {
        LogIn();
        ConfirmationPromptDao.ConfirmationPrompt prompt = Create();
        List<ConfirmationPromptDao.ConfirmationPrompt> raised = RecordFinished();
        _time.Advance(TimeSpan.FromMinutes(1));

        _chat.WhisperToBot(Player, Bot, answer);

        AssertFinished(Assert.Single(raised), prompt, state);
    }

    [Fact]
    public void Cancel_PromptFinished()
    {
        ConfirmationPromptDao.ConfirmationPrompt prompt = Create();
        List<ConfirmationPromptDao.ConfirmationPrompt> raised = RecordFinished();
        _time.Advance(TimeSpan.FromMinutes(1));

        _manager.Cancel(prompt.Id);

        AssertFinished(Assert.Single(raised), prompt, ConfirmationPromptState.Cancelled);
    }

    // Each prompt the sweep expires, oldest first
    [Fact]
    public void Expiry_PromptFinishedForEach()
    {
        ConfirmationPromptDao.ConfirmationPrompt first = Create("First?", TimeSpan.FromMinutes(1));
        _time.Advance(TimeSpan.FromSeconds(1));
        ConfirmationPromptDao.ConfirmationPrompt second = Create("Second?", TimeSpan.FromMinutes(1));
        List<ConfirmationPromptDao.ConfirmationPrompt> raised = RecordFinished();

        Wait(TimeSpan.FromMinutes(2));

        Assert.Equal(2, raised.Count);
        AssertFinished(raised[0], first, ConfirmationPromptState.Expired);
        AssertFinished(raised[1], second, ConfirmationPromptState.Expired);
    }

    [Fact]
    public void AnswerAfterTheExpiry_PromptFinishedExpired()
    {
        LogIn();
        ConfirmationPromptDao.ConfirmationPrompt prompt = Create(lifetime: TimeSpan.FromMinutes(1));
        List<ConfirmationPromptDao.ConfirmationPrompt> raised = RecordFinished();
        _time.Advance(TimeSpan.FromMinutes(1));

        _chat.WhisperToBot(Player, Bot, "yes");

        AssertFinished(Assert.Single(raised), prompt, ConfirmationPromptState.Expired);
    }

    [Fact]
    public void NothingFinished_NothingRaised()
    {
        LogIn();
        ConfirmationPromptDao.ConfirmationPrompt shown = Create("First?");
        ConfirmationPromptDao.ConfirmationPrompt cancelled = Create("Second?");
        _manager.Cancel(cancelled.Id);
        List<ConfirmationPromptDao.ConfirmationPrompt> raised = RecordFinished();

        _chat.WhisperToBot(Player, Bot, "maybe");
        _manager.Cancel(cancelled.Id);
        _manager.Cancel(Guid.NewGuid());
        Wait(TimeSpan.FromMinutes(1));

        Assert.Empty(raised);
        Assert.Equal(ConfirmationPromptState.Pending, StateOf(shown));
    }

    // A handler may call out, the manager included, from another thread
    [Fact]
    public void Raised_OutsideTheLock()
    {
        LogIn();
        ConfirmationPromptDao.ConfirmationPrompt answered = Create("First?");
        ConfirmationPromptDao.ConfirmationPrompt cancelled = Create("Second?");
        ConfirmationPromptDao.ConfirmationPrompt expired = Create("Third?", TimeSpan.FromMinutes(1));
        List<bool> managerFree = [];
        _manager.PromptFinished += _ =>
            managerFree.Add(Task.Run(() => _manager.Cancel(Guid.NewGuid())).Wait(TimeSpan.FromSeconds(10)));

        _chat.WhisperToBot(Player, Bot, "yes");
        _manager.Cancel(cancelled.Id);
        Wait(TimeSpan.FromMinutes(1));

        Assert.Equal([true, true, true], managerFree);
        Assert.Equal(ConfirmationPromptState.Confirmed, StateOf(answered));
        Assert.Equal(ConfirmationPromptState.Expired, StateOf(expired));
    }

    [Fact]
    public void HandlerFails_LoggedAndTheChangeStands()
    {
        ConfirmationPromptDao.ConfirmationPrompt prompt = Create();
        _manager.PromptFinished += _ => throw new InvalidOperationException("handler failed");
        List<ConfirmationPromptDao.ConfirmationPrompt> raised = RecordFinished();
        using LogCapture logs = new();

        ConfirmationPromptResult result = _manager.Cancel(prompt.Id);

        Assert.True(result.Succeeded);
        Assert.Equal(ConfirmationPromptState.Cancelled, StateOf(prompt));
        Assert.Single(raised);
        Assert.Contains(logs.Mentioning(prompt.Id.ToString()), e => e.ExceptionObject?.Message == "handler failed");
    }
}
