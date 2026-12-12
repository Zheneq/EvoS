using System.Text;
using CentralServer.ApiServer;
using CentralServer.LobbyServer.Chat;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="TournamentCalls"/>: what each command sends to the tournament's service, through a
/// <see cref="WebhookSender"/> of the test's own over in-memory tokens and a transport that records each request and
/// answers as the test says. What the answers mean is <see cref="WebhookSenderTest"/>'s.
/// </summary>
public class TournamentCallsTest : EvosTest
{
    private const string ServiceApiKey = "the service API key of these tests, as long as a real one";

    private static readonly Guid TournamentId = Guid.Parse("6f1c2a5e-0d3b-4c1e-9a7b-2f4d8e6c1a3b");

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 20, 18, 3, 12, TimeSpan.Zero));
    private readonly RecordingTransport _transport = new();
    private readonly TournamentCalls _calls;
    private readonly Tournament _tournament;

    private readonly TournamentPlayer _ann = new(101, "Ann#1234");
    private readonly TournamentPlayer _bob = new(102, "Bob#2345");
    private readonly TournamentPlayer _cid = new(103, "Cid#3456");

    public TournamentCallsTest(ITestOutputHelper output) : base(output)
    {
        ServiceTokenManager tokens = new(DB.CreateInMemory().ServiceTokenDao, _time, ServiceApiKey);
        ServiceTokenResult token = tokens.Create(
            "Bracket", null, [ServiceScope.Players], false, 7, "https://bracket.example/webhook", 7);
        _tournament = new Tournament(
            TournamentId,
            "Spring Cup",
            _time.GetUtcNow().UtcDateTime,
            new ServiceTokenOwner(token.Token!.Id, "Bracket"),
            null);
        _calls = new TournamentCalls(new WebhookSender(tokens, _transport, _time));
    }

    private sealed class RecordingTransport : IWebhookTransport
    {
        public readonly List<WebhookRequest> Requests = [];
        public WebhookAttemptResult Answer = WebhookAttemptResult.Answered(200, "{}"u8.ToArray());

        public Task<WebhookAttemptResult> SendAsync(WebhookRequest request)
        {
            Requests.Add(request);
            return Task.FromResult(Answer);
        }
    }

    // The body sent, as the service reads it
    private string Sent() => Encoding.UTF8.GetString(Assert.Single(_transport.Requests).Body);

    // The envelope, the tournament and Ann, with more data after them
    private static string Expected(string type, string more = "") =>
        $$"""{"type":"{{type}}","timestamp":"2026-12-20T18:03:12Z","data":{"""
        + $$"""
            "tournament":{"id":"{{TournamentId}}","name":"Spring Cup"},"player":{"accountId":101,"handle":"Ann#1234"}
            """
        + more + "}}";

    [Fact]
    public async Task Register_TheTeamName()
    {
        await _calls.CallAsync(_tournament, _ann, new TournamentCommand(TournamentCommandKind.Register, "Night Owls"));

        Assert.Equal(Expected("tournament.register", ",\"teamName\":\"Night Owls\""), Sent());
    }

    [Theory]
    [InlineData(TournamentCommandKind.AddPlayers, "tournament.addPlayers")]
    [InlineData(TournamentCommandKind.RemovePlayers, "tournament.removePlayers")]
    public async Task Players_EachWithTheirHandle(TournamentCommandKind kind, string type)
    {
        await _calls.CallAsync(_tournament, _ann, new TournamentCommand(kind, Players: [_bob, _cid]));

        Assert.Equal(
            Expected(type,
                ""","players":[{"accountId":102,"handle":"Bob#2345"},{"accountId":103,"handle":"Cid#3456"}]"""),
            Sent());
    }

    [Theory]
    [InlineData(TournamentCommandKind.Status, "tournament.status")]
    [InlineData(TournamentCommandKind.Withdraw, "tournament.withdraw")]
    public async Task StatusAndWithdraw_TheTournamentAndThePlayer(TournamentCommandKind kind, string type)
    {
        await _calls.CallAsync(_tournament, _ann, new TournamentCommand(kind));

        Assert.Equal(Expected(type), Sent());
    }

    // A call: the start of the answer is read
    [Fact]
    public async Task SentAsACall()
    {
        await _calls.CallAsync(_tournament, _ann, new TournamentCommand(TournamentCommandKind.Status));

        Assert.Equal(WebhookSender.MaxCallAnswerBytes, Assert.Single(_transport.Requests).MaxAnswerBytes);
    }

    [Theory]
    [InlineData(200, """{"message":"See you at 18:00."}""", TournamentCallOutcome.Done, "See you at 18:00.")]
    [InlineData(200, "{}", TournamentCallOutcome.Done, null)]
    [InlineData(409, """{"message":"The name is taken."}""", TournamentCallOutcome.Refused, "The name is taken.")]
    [InlineData(500, """{"message":"Oops."}""", TournamentCallOutcome.NotReached, null)]
    [InlineData(200, "OK", TournamentCallOutcome.NotReached, null)]
    public async Task TheAnswer(int status, string body, TournamentCallOutcome outcome, string? message)
    {
        _transport.Answer = WebhookAttemptResult.Answered(status, Encoding.UTF8.GetBytes(body));

        TournamentCallResult result =
            await _calls.CallAsync(_tournament, _ann, new TournamentCommand(TournamentCommandKind.Status));

        Assert.Equal(new TournamentCallResult(outcome, message), result);
    }

    [Fact]
    public async Task NoAnswer_NotReached()
    {
        _transport.Answer = WebhookAttemptResult.Failed("Timeout");

        TournamentCallResult result =
            await _calls.CallAsync(_tournament, _ann, new TournamentCommand(TournamentCommandKind.Status));

        Assert.Equal(new TournamentCallResult(TournamentCallOutcome.NotReached, null), result);
    }

    // The bot calls no one for an admin's tournament: the lobby takes its commands
    [Fact]
    public async Task AnAdminsTournament_Thrown()
    {
        Tournament admins = _tournament with { Owner = null, CreatedByAccountId = 7 };

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _calls.CallAsync(admins, _ann, new TournamentCommand(TournamentCommandKind.Status)));
        Assert.Empty(_transport.Requests);
    }
}
