using System.Globalization;
using System.Text.Json;
using CentralServer.ApiServer;
using CentralServer.LobbyServer.Chat;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="ConfirmationPromptWebhooks"/>: what a <see cref="ConfirmationPromptManager"/> of the test's own
/// sends through a <see cref="WebhookSender"/> over in-memory tokens, to a transport that records what it is asked to
/// send. The tests play the delivery service's ticks. Which way a prompt finishes, and when it is told of, is
/// <see cref="ConfirmationPromptManagerTest"/>'s.
/// </summary>
public class ConfirmationPromptWebhooksTest : EvosTest
{
    private const string Bot = "Confirm";
    private const string Question = "Play for team A?";
    private const string ServiceApiKey = "the service API key of these tests, as long as a real one";
    private const string Url = "https://hooks.example.com/evos";
    private const long AdminId = 7;

    private readonly long Player = TestIds.Next();

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingChatBotPlatform _chat = new();
    private readonly ConfirmationPromptManager _prompts;
    private readonly ServiceTokenManager _tokens;
    private readonly WebhookSender _sender;

    // What the transport was asked to send, oldest first
    private readonly List<WebhookRequest> _requests = [];

    public ConfirmationPromptWebhooksTest(ITestOutputHelper output) : base(output)
    {
        DB db = DB.CreateInMemory();
        db.AccountDao.CreateAccount(TestAccountHelper.MakeAccount(Player, "player", 1500, 0, ""));
        _prompts = new ConfirmationPromptManager(
            db.ConfirmationPromptDao, db.AccountDao, _sessions, _chat, _time, TimeSpan.FromSeconds(5));

        var transport = new Mock<IWebhookTransport>();
        transport
            .Setup(t => t.SendAsync(It.IsAny<WebhookRequest>()))
            .Callback<WebhookRequest>(_requests.Add)
            .ReturnsAsync(WebhookAttemptResult.Answered(200));
        _tokens = new ServiceTokenManager(db.ServiceTokenDao, _time, ServiceApiKey);
        _sender = new WebhookSender(_tokens, transport.Object, _time);
        _ = new ConfirmationPromptWebhooks(_prompts, db.AccountDao, _sender);
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private ConfirmationPromptDao.PromptOwner NewToken(string? webhookUrl = Url)
    {
        ServiceTokenResult created =
            _tokens.Create("site", null, [ServiceScope.Prompts], false, 7, webhookUrl, AdminId);
        return new ConfirmationPromptDao.PromptOwner { Id = created.Token!.Id, Name = created.Token.Name };
    }

    private Guid Create(ConfirmationPromptDao.PromptOwner owner, TimeSpan? lifetime = null)
    {
        ConfirmationPromptResult result = _prompts.Create(Player, Question, lifetime, owner);
        Assert.True(result.Succeeded, result.Message);
        return result.Prompt!.Id;
    }

    // The webhooks sent, as their receiver parses their bodies
    private async Task<List<JsonElement>> Delivered()
    {
        await _sender.DeliverDueAsync();
        return _requests.Select(request => JsonDocument.Parse(request.Body).RootElement).ToList();
    }

    // As the envelope has it
    private static string Iso(DateTime time) => time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    [Fact]
    public async Task Answered_ToTheOwner_WithThePrompt()
    {
        _sessions.OnPlayerReady(_sessions.StartSession(Player));
        ConfirmationPromptDao.PromptOwner owner = NewToken();
        Guid id = Create(owner);
        _time.Advance(TimeSpan.FromMinutes(3));

        _chat.WhisperToBot(Player, Bot, "yes");

        JsonElement webhook = Assert.Single(await Delivered());
        Assert.Equal(Url, _requests[0].Url.AbsoluteUri);
        Assert.Equal(ConfirmationPromptWebhooks.FinishedType, webhook.GetProperty("type").GetString());
        Assert.Equal(Iso(Now), webhook.GetProperty("timestamp").GetString());
        JsonElement sent = webhook.GetProperty("data").GetProperty("prompt");
        Assert.Equal(id.ToString(), sent.GetProperty("id").GetString());
        Assert.Equal(Player, sent.GetProperty("accountId").GetInt64());
        Assert.Equal($"player#{Player}", sent.GetProperty("handle").GetString());
        Assert.Equal(Question, sent.GetProperty("text").GetString());
        Assert.Equal("Confirmed", sent.GetProperty("state").GetString());
        Assert.Equal(owner.Id, sent.GetProperty("owner").GetProperty("id").GetString());
        Assert.Equal(Now, sent.GetProperty("finishedAt").GetDateTime());
    }

    public enum Finish { Declined, Cancelled, Expired }

    // Whichever way it finishes
    [Theory]
    [InlineData(Finish.Declined)]
    [InlineData(Finish.Cancelled)]
    [InlineData(Finish.Expired)]
    public async Task EveryFinish_AWebhook(Finish finish)
    {
        _sessions.OnPlayerReady(_sessions.StartSession(Player));
        Guid id = Create(NewToken(), TimeSpan.FromMinutes(1));

        switch (finish)
        {
            case Finish.Declined:
                _chat.WhisperToBot(Player, Bot, "no");
                break;
            case Finish.Cancelled:
                _prompts.Cancel(id);
                break;
            case Finish.Expired:
                _time.Advance(TimeSpan.FromMinutes(1));
                _prompts.ProcessDue();
                break;
        }

        JsonElement sent = Assert.Single(await Delivered()).GetProperty("data").GetProperty("prompt");
        Assert.Equal(id.ToString(), sent.GetProperty("id").GetString());
        Assert.Equal(finish.ToString(), sent.GetProperty("state").GetString());
    }

    // Each to its own: another token with a webhook gets none of them
    [Fact]
    public async Task OnlyTheOwner()
    {
        NewToken("https://other.example.com/hook");
        Guid id = Create(NewToken());

        _prompts.Cancel(id);

        Assert.Single(await Delivered());
        Assert.Equal(Url, Assert.Single(_requests).Url.AbsoluteUri);
    }

    [Fact]
    public async Task AdminsPrompt_NoWebhook()
    {
        NewToken();
        Guid id = _prompts.Create(Player, Question, null, AdminId).Prompt!.Id;

        _prompts.Cancel(id);

        Assert.Empty(await Delivered());
    }

    [Fact]
    public async Task OwnerWithoutAWebhookOrRevoked_NothingSent()
    {
        Guid noWebhook = Create(NewToken(webhookUrl: null));
        ConfirmationPromptDao.PromptOwner revoked = NewToken();
        Guid revokedOwners = Create(revoked);
        _tokens.Revoke(revoked.Id, AdminId);

        Assert.True(_prompts.Cancel(noWebhook).Succeeded);
        Assert.True(_prompts.Cancel(revokedOwners).Succeeded);

        Assert.Empty(await Delivered());
    }
}
