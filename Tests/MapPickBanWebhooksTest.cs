using System.Globalization;
using System.Text.Json;
using CentralServer.ApiServer;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Chat;
using CentralServer.LobbyServer.Group;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="MapPickBanWebhooks"/>: what a <see cref="MapPickBanManager"/> of the test's own sends through a
/// <see cref="WebhookSender"/> over in-memory tokens, to a transport that records what it is asked to send. The tests
/// play the delivery service's ticks. When a choice or an end is told of is <see cref="MapPickBanManagerTest"/>'s.
/// </summary>
public class MapPickBanWebhooksTest : EvosTest
{
    private const string Bot = "Maps";
    private const string ServiceApiKey = "the service API key of these tests, as long as a real one";
    private const string Url = "https://hooks.example.com/evos";
    private const long AdminId = 7;

    private readonly long A = TestIds.Next();
    private readonly long B = TestIds.Next();

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingChatBotPlatform _chat = new();
    private readonly MapPickBanManager _pickBans;
    private readonly ServiceTokenManager _tokens;
    private readonly WebhookSender _sender;

    // What the transport was asked to send, oldest first
    private readonly List<WebhookRequest> _requests = [];

    public MapPickBanWebhooksTest(ITestOutputHelper output) : base(output)
    {
        DB db = DB.CreateInMemory();
        foreach (long accountId in new[] { A, B })
        {
            db.AccountDao.CreateAccount(TestAccountHelper.MakeAccount(accountId, $"captain{accountId}", 1500, 0, ""));
            _sessions.StartSession(accountId);
        }
        RecordingClientNotifier notifier = new();
        _pickBans = new MapPickBanManager(
            db.AccountDao, _sessions, new GroupManager(_sessions, notifier, db.AccountDao, _time), notifier, _chat, _time);

        var transport = new Mock<IWebhookTransport>();
        transport
            .Setup(t => t.SendAsync(It.IsAny<WebhookRequest>()))
            .Callback<WebhookRequest>(_requests.Add)
            .ReturnsAsync(WebhookAttemptResult.Answered(200));
        _tokens = new ServiceTokenManager(db.ServiceTokenDao, _time, ServiceApiKey);
        _sender = new WebhookSender(_tokens, transport.Object, _time);
        _ = new MapPickBanWebhooks(_pickBans, db.AccountDao, _sender);
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private ServiceTokenOwner NewToken(string? webhookUrl = Url)
    {
        ServiceTokenResult created =
            _tokens.Create("site", null, [ServiceScope.MapPickBan], false, 7, webhookUrl, AdminId);
        return new ServiceTokenOwner(created.Token!.Id, created.Token.Name);
    }

    // A session of A and B, the token's
    private Guid Start(ServiceTokenOwner owner, int pickCount = 3)
    {
        MapPickBanResult result = _pickBans.Start(A, B, pickCount, null, null, owner);
        Assert.True(result.Succeeded, result.Message);
        return result.Session!.Id;
    }

    private void Say(long captain, string text) => _chat.WhisperToBot(captain, Bot, text);

    // The webhooks sent, oldest first, as their receiver parses their bodies; as many ticks as it takes, as a tick
    // sends a token's webhooks a few at a time
    private async Task<List<JsonElement>> Delivered()
    {
        int sent;
        do
        {
            sent = _requests.Count;
            await _sender.DeliverDueAsync();
        } while (_requests.Count > sent);
        return _requests.Select(request => JsonDocument.Parse(request.Body).RootElement).ToList();
    }

    // As the envelope has it
    private static string Iso(DateTime time) => time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    [Fact]
    public async Task Choice_ToTheOwner_WithTheSessionAndWhichChoice()
    {
        ServiceTokenOwner owner = NewToken();
        Guid id = Start(owner);
        _time.Advance(TimeSpan.FromSeconds(30));

        Say(A, "1");

        JsonElement webhook = Assert.Single(await Delivered());
        Assert.Equal(Url, _requests[0].Url.AbsoluteUri);
        Assert.Equal(MapPickBanWebhooks.ChoiceType, webhook.GetProperty("type").GetString());
        Assert.Equal(Iso(Now), webhook.GetProperty("timestamp").GetString());
        JsonElement data = webhook.GetProperty("data");
        Assert.Equal(0, data.GetProperty("choiceIndex").GetInt32());
        JsonElement sent = data.GetProperty("session");
        Assert.Equal(id.ToString(), sent.GetProperty("id").GetString());
        Assert.Equal("InProgress", sent.GetProperty("state").GetString());
        Assert.Equal(owner.Id, sent.GetProperty("owner").GetProperty("id").GetString());
        Assert.Equal($"captain{A}#{A}", sent.GetProperty("captainAHandle").GetString());
        Assert.Equal(B, sent.GetProperty("currentCaptainAccountId").GetInt64());
        JsonElement choice = sent.GetProperty("choices")[0];
        Assert.Equal("Ban", choice.GetProperty("action").GetString());
        Assert.Equal(A, choice.GetProperty("captainAccountId").GetInt64());
        Assert.Equal("Flyway Freighter", choice.GetProperty("map").GetProperty("displayName").GetString());
        Assert.False(choice.GetProperty("random").GetBoolean());
    }

    // Timestamped when the time ran out and the sweep chose, not when the webhook went
    [Fact]
    public async Task TimeUp_ChoiceAtRandom()
    {
        Start(NewToken());
        _time.Advance(TimeSpan.FromMinutes(2));
        _pickBans.ProcessDue();
        DateTime chosen = Now;
        _time.Advance(TimeSpan.FromSeconds(3));

        JsonElement webhook = Assert.Single(await Delivered());
        Assert.Equal(MapPickBanWebhooks.ChoiceType, webhook.GetProperty("type").GetString());
        Assert.Equal(Iso(chosen), webhook.GetProperty("timestamp").GetString());
        Assert.True(webhook.GetProperty("data").GetProperty("session").GetProperty("choices")[0]
            .GetProperty("random").GetBoolean());
    }

    // Every turn sends a choice, and the last one a finish too, both with the session completed
    [Fact]
    public async Task Completed_AChoiceForEachTurn_ThenFinished()
    {
        Guid id = Start(NewToken(), pickCount: 1);
        for (int i = 0; i < 6; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            Say(i % 2 == 0 ? A : B, "1");
        }

        List<JsonElement> delivered = await Delivered();

        // As they were queued
        Assert.Equal(
            [..Enumerable.Repeat(MapPickBanWebhooks.ChoiceType, 6), MapPickBanWebhooks.FinishedType],
            delivered.Select(webhook => webhook.GetProperty("type").GetString()));
        Assert.Equal([0, 1, 2, 3, 4, 5],
            delivered[..6].Select(webhook => webhook.GetProperty("data").GetProperty("choiceIndex").GetInt32()));
        Assert.Equal(Iso(Now), delivered[^1].GetProperty("timestamp").GetString());
        Assert.Equal(Iso(Now), delivered[^2].GetProperty("timestamp").GetString());
        Assert.All(delivered[^2..], webhook =>
        {
            JsonElement sent = webhook.GetProperty("data").GetProperty("session");
            Assert.Equal(id.ToString(), sent.GetProperty("id").GetString());
            Assert.Equal("Completed", sent.GetProperty("state").GetString());
            Assert.Equal("Cloudspire", sent.GetProperty("result")[0].GetProperty("displayName").GetString());
        });
    }

    [Fact]
    public async Task Aborted_Finished()
    {
        Guid id = Start(NewToken());
        _time.Advance(TimeSpan.FromSeconds(30));

        _pickBans.Abort(id);

        JsonElement webhook = Assert.Single(await Delivered());
        Assert.Equal(MapPickBanWebhooks.FinishedType, webhook.GetProperty("type").GetString());
        Assert.Equal(Iso(Now), webhook.GetProperty("timestamp").GetString());
        JsonElement sent = webhook.GetProperty("data").GetProperty("session");
        Assert.Equal(id.ToString(), sent.GetProperty("id").GetString());
        Assert.Equal("Aborted", sent.GetProperty("state").GetString());
        Assert.Equal(0, sent.GetProperty("result").GetArrayLength());
    }

    // Each to its own: another token with a webhook gets none of them
    [Fact]
    public async Task OnlyTheOwner()
    {
        NewToken("https://other.example.com/hook");
        Guid id = Start(NewToken());

        Say(A, "1");
        _pickBans.Abort(id);

        Assert.Equal(2, (await Delivered()).Count);
        Assert.All(_requests, request => Assert.Equal(Url, request.Url.AbsoluteUri));
    }

    [Fact]
    public async Task AdminsSession_NoWebhooks()
    {
        NewToken();
        Guid id = _pickBans.Start(A, B, 3, null, null, AdminId).Session!.Id;

        Say(A, "1");
        _pickBans.Abort(id);

        Assert.Empty(await Delivered());
    }

    [Fact]
    public async Task OwnerWithoutAWebhookOrRevoked_NothingSent()
    {
        Guid noWebhook = Start(NewToken(webhookUrl: null));
        Say(A, "1");
        Assert.True(_pickBans.Abort(noWebhook).Succeeded);
        ServiceTokenOwner revoked = NewToken();
        Guid revokedOwners = Start(revoked);
        _tokens.Revoke(revoked.Id, AdminId);

        Say(A, "1");
        Assert.True(_pickBans.Abort(revokedOwners).Succeeded);

        Assert.Empty(await Delivered());
    }
}
