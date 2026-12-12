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
/// Tests for <see cref="TournamentWebhooks"/>: what a <see cref="TournamentManager"/> of the test's own sends through a
/// <see cref="WebhookSender"/> over in-memory tokens, to a transport that records what it is asked to send. The tests
/// play the delivery service's ticks. When an end is told of is <see cref="TournamentManagerTest"/>'s.
/// </summary>
public class TournamentWebhooksTest : EvosTest
{
    private const string ServiceApiKey = "the service API key of these tests, as long as a real one";
    private const string Url = "https://hooks.example.com/evos";
    private const long AdminId = 7;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly TournamentManager _tournaments;
    private readonly ServiceTokenManager _tokens;
    private readonly WebhookSender _sender;

    // What the transport was asked to send, oldest first
    private readonly List<WebhookRequest> _requests = [];

    public TournamentWebhooksTest(ITestOutputHelper output) : base(output)
    {
        DB db = DB.CreateInMemory();
        var transport = new Mock<IWebhookTransport>();
        transport
            .Setup(t => t.SendAsync(It.IsAny<WebhookRequest>()))
            .Callback<WebhookRequest>(_requests.Add)
            .ReturnsAsync(WebhookAttemptResult.Answered(200));
        _tokens = new ServiceTokenManager(db.ServiceTokenDao, _time, ServiceApiKey);
        _sender = new WebhookSender(_tokens, transport.Object, _time);
        _tournaments = new TournamentManager(db.MiscDao, db.ServiceTokenDao, _time);
        _ = new TournamentWebhooks(_tournaments, db.AccountDao, _sender);
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private ServiceTokenOwner NewToken()
    {
        ServiceTokenResult created =
            _tokens.Create("Bracket", null, [ServiceScope.Tournament], false, 7, Url, AdminId);
        return new ServiceTokenOwner(created.Token!.Id, created.Token.Name);
    }

    private Tournament Create(ServiceTokenOwner owner)
    {
        TournamentResult result = _tournaments.Create("Spring Cup", owner);
        Assert.True(result.Succeeded, result.Message);
        return result.Tournament!;
    }

    // The webhooks sent, oldest first, as their receiver parses their bodies
    private async Task<List<JsonElement>> Delivered()
    {
        await _sender.DeliverDueAsync();
        return _requests.Select(request => JsonDocument.Parse(request.Body).RootElement).ToList();
    }

    // As the envelope has it
    private static string Iso(DateTime time) => time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    [Fact]
    public async Task Ended_ToTheOwner_WithTheTournamentAsItWas()
    {
        ServiceTokenOwner owner = NewToken();
        Tournament tournament = Create(owner);
        _time.Advance(TimeSpan.FromMinutes(1));
        _tournaments.Rename(tournament.Id, "Spring Cup 2026");
        _time.Advance(TimeSpan.FromHours(1));

        _tournaments.End(tournament.Id);
        DateTime ended = Now;
        _time.Advance(TimeSpan.FromSeconds(3));

        JsonElement webhook = Assert.Single(await Delivered());
        Assert.Equal(Url, _requests[0].Url.AbsoluteUri);
        Assert.Equal(TournamentWebhooks.EndedType, webhook.GetProperty("type").GetString());
        Assert.Equal(Iso(ended), webhook.GetProperty("timestamp").GetString());
        JsonElement sent = webhook.GetProperty("data").GetProperty("tournament");
        Assert.Equal(tournament.Id.ToString(), sent.GetProperty("id").GetString());
        Assert.Equal("Spring Cup 2026", sent.GetProperty("name").GetString());
        Assert.Equal(tournament.CreatedAt, sent.GetProperty("createdAt").GetDateTime());
        Assert.Equal(owner.Id, sent.GetProperty("owner").GetProperty("id").GetString());
        Assert.Equal("Bracket", sent.GetProperty("owner").GetProperty("name").GetString());
    }

    // Only the end tells
    [Fact]
    public async Task CreatedOrRenamed_Nothing()
    {
        Tournament tournament = Create(NewToken());
        _tournaments.Rename(tournament.Id, "Spring Cup 2026");

        Assert.Empty(await Delivered());
    }

    [Fact]
    public async Task AnAdminsTournament_Nothing()
    {
        Tournament tournament = _tournaments.Create("Spring Cup", AdminId).Tournament!;

        _tournaments.End(tournament.Id);

        Assert.Empty(await Delivered());
    }

    [Fact]
    public async Task TheTokensWebhookCleared_Nothing()
    {
        ServiceTokenOwner owner = NewToken();
        Tournament tournament = Create(owner);
        _tokens.SetWebhook(owner.Id, null, AdminId);

        _tournaments.End(tournament.Id);

        Assert.Empty(await Delivered());
    }
}
