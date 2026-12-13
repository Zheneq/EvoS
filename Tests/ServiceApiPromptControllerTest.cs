using System.Security.Claims;
using CentralServer.ApiServer;
using CentralServer.LobbyServer.Chat;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;
using static CentralServer.ApiServer.ServiceApiPromptController;
// The admin API's models, which the service API shares; its handlers have the same names as the service API's
using CreatePromptRequest = CentralServer.ApiServer.ConfirmationPromptController.CreatePromptRequest;
using PromptModel = CentralServer.ApiServer.ConfirmationPromptController.PromptModel;
using PromptsResponse = CentralServer.ApiServer.ConfirmationPromptController.PromptsResponse;

namespace Tests;

/// <summary>
/// Tests for the service API's confirmation prompt handlers, called directly with a
/// <see cref="ConfirmationPromptManager"/> of the test's own, as <see cref="ConfirmationPromptControllerTest"/> calls
/// the admin's: whose prompts a token sees and cancels, and what it is answered. That the routes take the Prompts scope
/// is <see cref="ServiceApiServerTest"/>'s.
/// </summary>
public class ServiceApiPromptControllerTest : EvosTest
{
    private const string Question = "Play for team A?";

    private static readonly ClaimsPrincipal Site = Token("site id", "site");
    private static readonly ClaimsPrincipal Other = Token("other id", "other");
    private static readonly long AdminId = TestIds.Next();

    private readonly long Player = TestIds.Next();
    private readonly long SecondPlayer = TestIds.Next();

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly AccountDao _accounts;
    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingChatBotPlatform _chat = new();
    private readonly ConfirmationPromptManager _prompts;

    // With caps of a token's pending prompts low enough to reach
    public ServiceApiPromptControllerTest(ITestOutputHelper output) : base(output)
    {
        DB db = DB.CreateInMemory();
        _accounts = db.AccountDao;
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(Player, "player", 1500, 0, ""));
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(SecondPlayer, "second", 1500, 0, ""));
        _prompts = new ConfirmationPromptManager(
            db.ConfirmationPromptDao, _accounts, _sessions, _chat, _time, TimeSpan.FromSeconds(5),
            serviceMaxPendingPerPlayer: 2, serviceMaxPending: 3);
    }

    // A request as a token with the Prompts scope makes it
    private static ClaimsPrincipal Token(string id, string name) => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.NameIdentifier, id),
        new Claim(ClaimTypes.Name, name),
        new Claim(ServiceApiAuthorization.ScopeClaim, nameof(ServiceScope.Prompts)),
    ], ServiceApiAuthenticationHandler.SchemeName));

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private IResult Create(ClaimsPrincipal token, CreatePromptRequest request) =>
        CreatePrompt(request, token, _prompts, _accounts);

    private PromptModel CreateQuestion(ClaimsPrincipal token, string text = Question) =>
        Answered<PromptModel>(Create(token, new CreatePromptRequest { accountId = Player, text = text }));

    private Guid CreateAdminsQuestion() =>
        _prompts.Create(Player, "Admin's question?", null, AdminId).Prompt!.Id;

    private List<Guid> List(ClaimsPrincipal token) =>
        Answered<PromptsResponse>(ListPrompts(token, _prompts, _accounts)).prompts.Select(p => p.id).ToList();

    private IResult Get(Guid id, ClaimsPrincipal token) => GetPrompt(id, token, _prompts, _accounts);

    private IResult Cancel(Guid id, ClaimsPrincipal token) => CancelPrompt(id, token, _prompts, _accounts);

    private static T Answered<T>(IResult result) => Assert.IsType<Ok<T>>(result).Value!;

    // The refusal and its kind
    private static ServiceApiErrorModel Refusal<TResult>(IResult result, ConfirmationPromptError kind)
        where TResult : IValueHttpResult<ServiceApiErrorModel>
    {
        ServiceApiErrorModel body = Assert.IsType<TResult>(result).Value!;
        Assert.Equal(kind.ToString(), body.error);
        return body;
    }

    // ---- Whose prompts ----

    [Fact]
    public void CreatePrompt_TheCallingTokensPrompt()
    {
        _sessions.OnPlayerReady(_sessions.StartSession(Player));

        PromptModel prompt = Answered<PromptModel>(Create(Site,
            new CreatePromptRequest { accountId = Player, text = Question, lifetimeMinutes = 10 }));

        Assert.Equal(Player, prompt.accountId);
        Assert.Equal($"player#{Player}", prompt.handle);
        Assert.Equal(Question, prompt.text);
        Assert.Equal(ConfirmationPromptState.Pending, prompt.state);
        Assert.Equal(Now, prompt.createdAt);
        Assert.Null(prompt.createdByAccountId);
        Assert.Null(prompt.createdByHandle);
        Assert.Equal(("site id", "site"), (prompt.owner!.id, prompt.owner.name));
        Assert.Equal(Now.AddMinutes(10), prompt.expiresAt);
        Assert.Null(prompt.finishedAt);
        Assert.Equal([prompt.id], List(Site));
        Assert.Equivalent(prompt, Answered<PromptModel>(Get(prompt.id, Site)), strict: true);
        // Put to the player as an admin's is
        Assert.Contains(Question, Assert.Single(_chat.Whispers).Text);
    }

    [Fact]
    public void ListPrompts_OnlyTheTokensOwn_NewestFirst()
    {
        PromptModel first = CreateQuestion(Site, "First?");
        _time.Advance(TimeSpan.FromSeconds(1));
        CreateQuestion(Other, "Other's?");
        CreateAdminsQuestion();
        _time.Advance(TimeSpan.FromSeconds(1));
        PromptModel second = CreateQuestion(Site, "Second?");

        Assert.Equal([second.id, first.id], List(Site));
        Assert.Equal(4, _prompts.GetPrompts().Count);
    }

    // As if it did not exist: the token learns nothing of the others' prompts, and cancels none
    [Fact]
    public void OthersPrompts_NotFound_AndLeftAlone()
    {
        Guid others = CreateQuestion(Other).id;
        Guid admins = CreateAdminsQuestion();

        foreach (Guid id in new[] { others, admins })
        {
            Refusal<NotFound<ServiceApiErrorModel>>(Get(id, Site), ConfirmationPromptError.NotFound);
            Refusal<NotFound<ServiceApiErrorModel>>(Cancel(id, Site), ConfirmationPromptError.NotFound);
            Assert.Equal(ConfirmationPromptState.Pending, _prompts.GetPrompt(id)!.State);
        }
        Assert.Empty(List(Site));
    }

    [Fact]
    public void NoSuchPrompt_NotFound()
    {
        Guid unknown = Guid.NewGuid();

        Assert.Equal($"No prompt {unknown}",
            Refusal<NotFound<ServiceApiErrorModel>>(Get(unknown, Site), ConfirmationPromptError.NotFound).message);
        Refusal<NotFound<ServiceApiErrorModel>>(Cancel(unknown, Site), ConfirmationPromptError.NotFound);
    }

    // The scope's policy lets only a token through; without one, nothing is answered
    [Fact]
    public void NoToken_Unauthorized()
    {
        ClaimsPrincipal anonymous = new(new ClaimsIdentity());
        Guid id = CreateQuestion(Site).id;

        Assert.IsType<UnauthorizedHttpResult>(ListPrompts(anonymous, _prompts, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(Get(id, anonymous));
        Assert.IsType<UnauthorizedHttpResult>(
            Create(anonymous, new CreatePromptRequest { accountId = Player, text = Question }));
        Assert.IsType<UnauthorizedHttpResult>(Cancel(id, anonymous));
        Assert.Single(_prompts.GetPrompts());
        Assert.Equal(ConfirmationPromptState.Pending, _prompts.GetPrompt(id)!.State);
    }

    // ---- Its own ----

    [Fact]
    public void OwnPrompt_Cancelled()
    {
        Guid id = CreateQuestion(Site).id;
        _time.Advance(TimeSpan.FromMinutes(1));

        PromptModel cancelled = Answered<PromptModel>(Cancel(id, Site));

        Assert.Equal(id, cancelled.id);
        Assert.Equal(ConfirmationPromptState.Cancelled, cancelled.state);
        Assert.Equal(Now, cancelled.finishedAt);
        Assert.Equal("site id", cancelled.owner!.id);
        Assert.Equivalent(cancelled, Answered<PromptModel>(Get(id, Site)), strict: true);
    }

    // The player's answer is the prompt's state
    [Fact]
    public void OwnPrompt_Answered()
    {
        _sessions.OnPlayerReady(_sessions.StartSession(Player));
        Guid id = CreateQuestion(Site).id;
        _time.Advance(TimeSpan.FromMinutes(1));

        _chat.WhisperToBot(Player, "Confirm", "no");

        PromptModel prompt = Answered<PromptModel>(Get(id, Site));
        Assert.Equal(ConfirmationPromptState.Declined, prompt.state);
        Assert.Equal(Now, prompt.finishedAt);
    }

    // A day after it finished, a prompt is gone
    [Fact]
    public void OwnPrompt_GoneADayAfterItFinished()
    {
        Guid id = CreateQuestion(Site).id;
        Cancel(id, Site);

        _time.Advance(ConfirmationPromptDao.FinishedLifetime + TimeSpan.FromSeconds(1));

        Assert.Empty(List(Site));
        Refusal<NotFound<ServiceApiErrorModel>>(Get(id, Site), ConfirmationPromptError.NotFound);
    }

    // ---- Answers ----

    // The admin API's answers, with the service API's body
    [Fact]
    public void Refusals_AsTheAdminApisWithTheServiceApisBody()
    {
        Refusal<BadRequest<ServiceApiErrorModel>>(
            Create(Site, new CreatePromptRequest { accountId = Player }), ConfirmationPromptError.InvalidRequest);
        Refusal<BadRequest<ServiceApiErrorModel>>(
            Create(Site, new CreatePromptRequest { accountId = Player, text = Question, lifetimeMinutes = 0 }),
            ConfirmationPromptError.InvalidRequest);
        Assert.StartsWith("No player",
            Refusal<BadRequest<ServiceApiErrorModel>>(
                Create(Site, new CreatePromptRequest { accountId = TestIds.Next(), text = Question }),
                ConfirmationPromptError.UnknownPlayer).message);
        Assert.Empty(_prompts.GetPrompts());

        Guid id = CreateQuestion(Site).id;
        Cancel(id, Site);
        Assert.Equal("The prompt is cancelled already",
            Refusal<Conflict<ServiceApiErrorModel>>(Cancel(id, Site), ConfirmationPromptError.NotPending).message);

        // The cancelled one does not count: 2 pending for the player, then 3 in all
        CreateQuestion(Site);
        CreateQuestion(Site);
        Assert.Equal($"The token has 2 prompts pending for player {Player} already, the most it may",
            Refusal<Conflict<ServiceApiErrorModel>>(
                Create(Site, new CreatePromptRequest { accountId = Player, text = Question }),
                ConfirmationPromptError.TooManyPendingForPlayer).message);
        Answered<PromptModel>(Create(Site, new CreatePromptRequest { accountId = SecondPlayer, text = Question }));
        Assert.Equal("The token has 3 prompts pending already, the most it may",
            Refusal<Conflict<ServiceApiErrorModel>>(
                Create(Site, new CreatePromptRequest { accountId = SecondPlayer, text = Question }),
                ConfirmationPromptError.TooManyPending).message);
    }
}
