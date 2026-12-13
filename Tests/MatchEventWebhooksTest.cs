using System.Globalization;
using System.Text.Json;
using CentralServer.ApiServer;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Event;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="MatchEventWebhooks"/>: what a <see cref="MatchEventManager"/> of the test's own sends through a
/// <see cref="WebhookSender"/> over in-memory tokens, to a transport that records what it is asked to send. The tests
/// play the delivery service's ticks. A match starts as an <see cref="EventGame"/>, whose end the test plays.
/// </summary>
public class MatchEventWebhooksTest : EvosTest
{
    private const string Deathmatch = "Deathmatch@SubTypes";
    private const string AllFourCharacters = "AllFourCharacters@SubTypes"; // one player a team
    private const string ServiceApiKey = "the service API key of these tests, as long as a real one";
    private const string Url = "https://hooks.example.com/evos";
    private const long AdminId = 7;

    private readonly long[] A = [TestIds.Next(), TestIds.Next(), TestIds.Next(), TestIds.Next()];
    private readonly long[] B = [TestIds.Next(), TestIds.Next(), TestIds.Next(), TestIds.Next()];

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeSessionRegistry _sessions = new();
    private readonly MatchEventManager _events;
    private readonly ServiceTokenManager _tokens;
    private readonly WebhookSender _sender;

    // The games the matchmaking fake started, oldest first
    private readonly List<EventGame> _games = [];
    // What the transport was asked to send, oldest first
    private readonly List<WebhookRequest> _requests = [];

    public MatchEventWebhooksTest(ITestOutputHelper output) : base(output)
    {
        DB db = DB.CreateInMemory();
        AccountDao accounts = db.AccountDao;
        foreach (long accountId in A.Concat(B))
        {
            accounts.CreateAccount(TestAccountHelper.MakeAccount(accountId, $"hook{accountId}", 1500, 0, ""));
        }

        RecordingClientNotifier notifier = new();
        IGroupRegistry groups = new GroupManager(_sessions, notifier, accounts, _time);
        MatchmakingQueue queue = new(GameType.PvP, true, new SubTypeCatalog(TestSubTypeFiles.Repository()),
            new IdleQueueHost(), groups,
            new FakeServerPool { Available = true }, new QueuePriorityManager(_time), notifier, accounts,
            Mock.Of<MatchHistoryDao>(), _time);
        var matchmaking = new Mock<IMatchmakingManager>();
        matchmaking.Setup(m => m.GetQueue(GameType.PvP)).Returns(queue);
        matchmaking
            .Setup(m => m.StartGame(
                It.IsAny<List<MatchPlayerData>>(),
                It.IsAny<List<MatchPlayerData>>(),
                It.IsAny<GameType>(),
                It.IsAny<List<GameSubType>>(),
                It.IsAny<int>(),
                It.IsAny<MatchParameters>()))
            .Returns(() =>
            {
                EventGame game = new();
                _games.Add(game);
                return game;
            });
        _events = new MatchEventManager(_sessions, groups, Mock.Of<IGameRegistry>(), matchmaking.Object,
            new GameTypeAvailabilityManager(notifier), notifier, accounts, _time);

        var transport = new Mock<IWebhookTransport>();
        transport
            .Setup(t => t.SendAsync(It.IsAny<WebhookRequest>()))
            .Callback<WebhookRequest>(_requests.Add)
            .ReturnsAsync(WebhookAttemptResult.Answered(200));
        _tokens = new ServiceTokenManager(db.ServiceTokenDao, _time, ServiceApiKey);
        _sender = new WebhookSender(_tokens, transport.Object, _time);
        _ = new MatchEventWebhooks(_events, _sender);
    }

    private ServiceTokenOwner NewToken(string? webhookUrl = Url)
    {
        ServiceTokenResult created = _tokens.Create("site", null, [ServiceScope.Events], false, 7, webhookUrl, AdminId);
        return new ServiceTokenOwner(created.Token!.Id, created.Token.Name);
    }

    private static List<EventPlayerRequest> Team(params long[] accountIds) =>
        accountIds.Select(id => new EventPlayerRequest(id, [])).ToList();

    private MatchEventStatus CreateActive(ServiceTokenOwner? owner)
    {
        MatchEventStatus ev = _events.CreateEvent("hooked", Deathmatch, Team(A), Team(B), owner).Status!;
        Assert.True(_events.ActivateEvent(ev.Id).Succeeded);
        return ev;
    }

    // The event's match being played, every player online
    private (MatchEventStatus Event, EventGame Game) StartMatch(ServiceTokenOwner? owner)
    {
        foreach (long accountId in A.Concat(B))
        {
            _sessions.StartSession(accountId);
        }
        MatchEventStatus ev = CreateActive(owner);
        Assert.True(_events.StartMatch(ev.Id).Succeeded);
        return (ev, _games[^1]);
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
    public async Task MatchEnded_ToTheOwner_WithTheEventAndWhichMatch()
    {
        ServiceTokenOwner owner = NewToken();
        (MatchEventStatus ev, EventGame game) = StartMatch(owner);
        _time.Advance(TimeSpan.FromMinutes(20));

        game.End(GameResult.TeamAWon, teamAPoints: 5, teamBPoints: 2, turns: 12);

        JsonElement webhook = Assert.Single(await Delivered());
        Assert.Equal(Url, _requests[0].Url.AbsoluteUri);
        Assert.Equal(MatchEventWebhooks.MatchEndedType, webhook.GetProperty("type").GetString());
        Assert.Equal(Iso(_time.GetUtcNow().UtcDateTime), webhook.GetProperty("timestamp").GetString());
        JsonElement data = webhook.GetProperty("data");
        Assert.Equal(0, data.GetProperty("matchIndex").GetInt32());
        JsonElement sent = data.GetProperty("event");
        Assert.Equal(ev.Id.ToString(), sent.GetProperty("id").GetString());
        Assert.Equal("Active", sent.GetProperty("state").GetString());
        Assert.Equal(owner.Id, sent.GetProperty("owner").GetProperty("id").GetString());
        JsonElement match = sent.GetProperty("matches")[0];
        Assert.Equal("TeamAWon", match.GetProperty("outcome").GetString());
        Assert.Equal((5, 2), (match.GetProperty("teamAPoints").GetInt32(), match.GetProperty("teamBPoints").GetInt32()));
    }

    [Fact]
    public async Task MatchCalledOff_MatchEndedCancelled()
    {
        (_, EventGame game) = StartMatch(NewToken());

        game.Cancel();

        JsonElement data = Assert.Single(await Delivered()).GetProperty("data");
        Assert.Equal("Cancelled", data.GetProperty("event").GetProperty("matches")[0].GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Cancel_InProgress_MatchEndedAndFinished()
    {
        (MatchEventStatus ev, _) = StartMatch(NewToken());
        _time.Advance(TimeSpan.FromMinutes(3));

        _events.CancelEvent(ev.Id);

        List<JsonElement> delivered = await Delivered();
        // In no set order
        Assert.Equal(
            new[] { MatchEventWebhooks.MatchEndedType, MatchEventWebhooks.FinishedType }.Order(),
            delivered.Select(webhook => webhook.GetProperty("type").GetString()).Order());
        Assert.All(delivered, webhook =>
        {
            Assert.Equal(Iso(_time.GetUtcNow().UtcDateTime), webhook.GetProperty("timestamp").GetString());
            JsonElement sent = webhook.GetProperty("data").GetProperty("event");
            Assert.Equal("Cancelled", sent.GetProperty("state").GetString());
            Assert.Equal("NoResult", sent.GetProperty("matches")[0].GetProperty("outcome").GetString());
        });
    }

    [Fact]
    public async Task Completed_Finished()
    {
        MatchEventStatus ev = CreateActive(NewToken());
        _time.Advance(TimeSpan.FromMinutes(1));

        _events.CompleteEvent(ev.Id);

        JsonElement webhook = Assert.Single(await Delivered());
        Assert.Equal(MatchEventWebhooks.FinishedType, webhook.GetProperty("type").GetString());
        Assert.Equal(Iso(_time.GetUtcNow().UtcDateTime), webhook.GetProperty("timestamp").GetString());
        JsonElement data = webhook.GetProperty("data");
        Assert.False(data.TryGetProperty("matchIndex", out _));
        Assert.Equal("Completed", data.GetProperty("event").GetProperty("state").GetString());
    }

    // Each to its own: another token with a webhook gets none of them
    [Fact]
    public async Task OnlyTheOwner()
    {
        NewToken("https://other.example.com/hook");
        ServiceTokenOwner owner = NewToken();
        MatchEventStatus ev = _events.CreateEvent("hooked", AllFourCharacters, Team(A[0]), Team(B[0]), owner).Status!;

        _events.CancelEvent(ev.Id);

        Assert.Single(await Delivered());
        Assert.Equal(Url, Assert.Single(_requests).Url.AbsoluteUri);
    }

    [Fact]
    public async Task AdminsEvent_NoWebhooks()
    {
        NewToken();
        (MatchEventStatus ev, EventGame game) = StartMatch(null);

        game.End(GameResult.TeamAWon);
        _events.CompleteEvent(ev.Id);

        Assert.Empty(await Delivered());
    }

    [Fact]
    public async Task OwnerWithoutAWebhookOrRevoked_NothingSent()
    {
        ServiceTokenOwner noWebhook = NewToken(webhookUrl: null);
        ServiceTokenOwner revoked = NewToken();
        _tokens.Revoke(revoked.Id, AdminId);
        MatchEventStatus first = _events.CreateEvent("first", AllFourCharacters, Team(A[0]), Team(B[0]), noWebhook).Status!;
        MatchEventStatus second = _events.CreateEvent("second", AllFourCharacters, Team(A[1]), Team(B[1]), revoked).Status!;

        Assert.True(_events.CancelEvent(first.Id).Succeeded);
        Assert.True(_events.CancelEvent(second.Id).Succeeded);

        Assert.Empty(await Delivered());
    }
}
