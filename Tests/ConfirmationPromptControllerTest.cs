using System.Security.Claims;
using System.Text.Json;
using CentralServer.LobbyServer.Chat;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;
using static CentralServer.ApiServer.ConfirmationPromptController;

namespace Tests;

/// <summary>
/// Tests for the admin API's confirmation prompt handlers, called directly with a
/// <see cref="ConfirmationPromptManager"/> of the test's own. What the manager does is
/// <see cref="ConfirmationPromptManagerTest"/>'s; these test what the API takes and answers.
/// </summary>
public class ConfirmationPromptControllerTest : EvosTest
{
    private const string Question = "Play for team A?";

    private static readonly long AdminId = TestIds.Next();
    private static readonly ClaimsPrincipal Admin = new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.Name, "admin"),
        new Claim(ClaimTypes.NameIdentifier, AdminId.ToString()),
    ]));

    private readonly long Player = TestIds.Next();

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly AccountDao _accounts;
    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingChatBotPlatform _chat = new();
    private readonly ConfirmationPromptManager _prompts;

    public ConfirmationPromptControllerTest(ITestOutputHelper output) : base(output)
    {
        DB db = DB.CreateInMemory();
        _accounts = db.AccountDao;
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(AdminId, "admin", 1500, 0, ""));
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(Player, "player", 1500, 0, ""));
        _prompts = new ConfirmationPromptManager(
            db.ConfirmationPromptDao, _accounts, _sessions, _chat, _time, TimeSpan.FromSeconds(5));
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private IResult Create(CreatePromptRequest request) => CreatePrompt(request, Admin, _prompts, _accounts);

    private PromptModel CreateQuestion() =>
        Answered<PromptModel>(Create(new CreatePromptRequest { accountId = Player, text = Question }));

    private PromptsResponse List() => Answered<PromptsResponse>(GetPrompts(Admin, _prompts, _accounts));

    private IResult Get(Guid id) => GetPrompt(id, Admin, _prompts, _accounts);

    private IResult Cancel(Guid id) => CancelPrompt(id, Admin, _prompts, _accounts);

    private static T Answered<T>(IResult result) => Assert.IsType<Ok<T>>(result).Value!;

    // The refusal and its kind
    private static PromptErrorModel Refusal<TResult>(IResult result, ConfirmationPromptError kind)
        where TResult : IValueHttpResult<PromptErrorModel>
    {
        PromptErrorModel body = Assert.IsType<TResult>(result).Value!;
        Assert.Equal(kind.ToString(), body.error);
        return body;
    }

    [Fact]
    public void GetPrompts_NoneYet()
    {
        Assert.Empty(List().prompts);
    }

    [Fact]
    public void GetSettings_OfANewPrompt()
    {
        PromptSettingsResponse settings = Answered<PromptSettingsResponse>(GetSettings(Admin));

        Assert.Equal(500, settings.maxTextLength);
        Assert.Equal(24 * 60, settings.defaultLifetimeMinutes);
        Assert.Equal(1, settings.minLifetimeMinutes);
        Assert.Equal(7 * 24 * 60, settings.maxLifetimeMinutes);
    }

    [Fact]
    public void CreatePrompt_ThePrompt()
    {
        PromptModel prompt = CreateQuestion();

        Assert.NotEqual(Guid.Empty, prompt.id);
        Assert.Equal(Player, prompt.accountId);
        Assert.Equal($"player#{Player}", prompt.handle);
        Assert.Equal(Question, prompt.text);
        Assert.Equal(ConfirmationPromptState.Pending, prompt.state);
        Assert.Equal(Now, prompt.createdAt);
        Assert.Equal(AdminId, prompt.createdByAccountId);
        Assert.Equal($"admin#{AdminId}", prompt.createdByHandle);
        Assert.Null(prompt.owner);
        Assert.Equal(Now.AddDays(1), prompt.expiresAt);
        Assert.Null(prompt.finishedAt);

        PromptModel listed = Assert.Single(List().prompts);
        Assert.Equivalent(prompt, listed, strict: true);
        Assert.Equivalent(prompt, Answered<PromptModel>(Get(prompt.id)), strict: true);
    }

    // An admin sees a service's prompt with its token, and cancels it as any other
    [Fact]
    public void ServicesPrompt_ShownWithItsToken()
    {
        Guid id = _prompts.Create(Player, Question, null,
            new ConfirmationPromptDao.PromptOwner { Id = "token id", Name = "site" }).Prompt!.Id;

        PromptModel listed = Assert.Single(List().prompts);
        Assert.Null(listed.createdByAccountId);
        Assert.Null(listed.createdByHandle);
        Assert.Equal(("token id", "site"), (listed.owner!.id, listed.owner.name));
        Assert.Equivalent(listed, Answered<PromptModel>(Get(id)), strict: true);
        Assert.Equal(ConfirmationPromptState.Cancelled, Answered<PromptModel>(Cancel(id)).state);
    }

    [Fact]
    public void CreatePrompt_TakesTheLifetimeInMinutes()
    {
        PromptModel prompt = Answered<PromptModel>(Create(
            new CreatePromptRequest { accountId = Player, text = Question, lifetimeMinutes = 10 }));

        Assert.Equal(Now.AddMinutes(10), prompt.expiresAt);
    }

    [Fact]
    public void CreatePrompt_ManagerRefuses_BadRequest()
    {
        Refusal<BadRequest<PromptErrorModel>>(
            Create(new CreatePromptRequest { accountId = Player }), ConfirmationPromptError.InvalidRequest);
        Refusal<BadRequest<PromptErrorModel>>(
            Create(new CreatePromptRequest { accountId = Player, text = new string('a', 501) }),
            ConfirmationPromptError.InvalidRequest);
        Refusal<BadRequest<PromptErrorModel>>(
            Create(new CreatePromptRequest { accountId = Player, text = Question, lifetimeMinutes = 0 }),
            ConfirmationPromptError.InvalidRequest);
        Refusal<BadRequest<PromptErrorModel>>(
            Create(new CreatePromptRequest { accountId = Player, text = Question, lifetimeMinutes = 7 * 24 * 60 + 1 }),
            ConfirmationPromptError.InvalidRequest);
        Assert.Empty(List().prompts);
    }

    [Fact]
    public void CreatePrompt_UnknownPlayer_BadRequest()
    {
        PromptErrorModel refusal = Refusal<BadRequest<PromptErrorModel>>(
            Create(new CreatePromptRequest { accountId = TestIds.Next(), text = Question }),
            ConfirmationPromptError.UnknownPlayer);

        Assert.StartsWith("No player", refusal.message);
        Assert.Empty(List().prompts);
    }

    // The player's answer is the prompt's state
    [Fact]
    public void GetPrompt_AnsweredPrompt()
    {
        _sessions.OnPlayerReady(_sessions.StartSession(Player));
        PromptModel created = CreateQuestion();
        _time.Advance(TimeSpan.FromMinutes(1));

        _chat.WhisperToBot(Player, "Confirm", "yes");

        PromptModel prompt = Answered<PromptModel>(Get(created.id));
        Assert.Equal(ConfirmationPromptState.Confirmed, prompt.state);
        Assert.Equal(Now, prompt.finishedAt);
        Assert.Equal(ConfirmationPromptState.Confirmed, Assert.Single(List().prompts).state);
    }

    [Fact]
    public void GetPrompt_NoSuchPrompt_NotFound()
    {
        Refusal<NotFound<PromptErrorModel>>(Get(Guid.NewGuid()), ConfirmationPromptError.NotFound);
    }

    [Fact]
    public void CancelPrompt_ThePromptCancelled()
    {
        PromptModel created = CreateQuestion();
        _time.Advance(TimeSpan.FromMinutes(1));

        PromptModel cancelled = Answered<PromptModel>(Cancel(created.id));

        Assert.Equal(created.id, cancelled.id);
        Assert.Equal(ConfirmationPromptState.Cancelled, cancelled.state);
        Assert.Equal(Now, cancelled.finishedAt);
        Assert.Equivalent(cancelled, Assert.Single(List().prompts), strict: true);
    }

    // By its name, as the API's JSON has it, not its number
    [Fact]
    public void PromptModel_StateIsSentByName()
    {
        PromptModel cancelled = Answered<PromptModel>(Cancel(CreateQuestion().id));

        string json = JsonSerializer.Serialize(cancelled, JsonSerializerOptions.Web);

        Assert.Contains("\"state\":\"Cancelled\"", json);
    }

    [Fact]
    public void CancelPrompt_Twice_Conflict()
    {
        PromptModel created = CreateQuestion();
        Cancel(created.id);

        PromptErrorModel refusal = Refusal<Conflict<PromptErrorModel>>(
            Cancel(created.id), ConfirmationPromptError.NotPending);

        Assert.Equal("The prompt is cancelled already", refusal.message);
    }

    [Fact]
    public void CancelPrompt_NoSuchPrompt_NotFound()
    {
        Refusal<NotFound<PromptErrorModel>>(Cancel(Guid.NewGuid()), ConfirmationPromptError.NotFound);
    }

    // A day after it finished, a prompt is gone
    [Fact]
    public void FinishedPrompt_GoneAfterADay()
    {
        PromptModel created = CreateQuestion();
        Cancel(created.id);

        _time.Advance(ConfirmationPromptDao.FinishedLifetime + TimeSpan.FromSeconds(1));

        Assert.Empty(List().prompts);
        Refusal<NotFound<PromptErrorModel>>(Get(created.id), ConfirmationPromptError.NotFound);
        Refusal<NotFound<PromptErrorModel>>(Cancel(created.id), ConfirmationPromptError.NotFound);
    }

    [Fact]
    public void NotAnAdmin_Unauthorized()
    {
        ClaimsPrincipal anonymous = new(new ClaimsIdentity());
        PromptModel created = CreateQuestion();

        Assert.IsType<UnauthorizedHttpResult>(GetPrompts(anonymous, _prompts, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(GetSettings(anonymous));
        Assert.IsType<UnauthorizedHttpResult>(GetPrompt(created.id, anonymous, _prompts, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(CreatePrompt(
            new CreatePromptRequest { accountId = Player, text = Question }, anonymous, _prompts, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(CancelPrompt(created.id, anonymous, _prompts, _accounts));

        Assert.Equal(ConfirmationPromptState.Pending, Assert.Single(List().prompts).state);
    }
}
