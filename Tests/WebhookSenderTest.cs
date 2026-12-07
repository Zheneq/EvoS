using System.Security.Cryptography;
using System.Text;
using CentralServer.ApiServer;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using log4net.Core;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="WebhookSender"/>, each on an instance of its own over in-memory tokens, a fake clock and a fake
/// transport that records what it is asked to send. The tests play the delivery service's ticks.
/// </summary>
public class WebhookSenderTest : EvosTest
{
    private const long AdminId = 7;
    private const string ServiceApiKey = "the service API key of these tests, as long as a real one";
    // Its path and query stand for a receiver's secrets, which no log may carry
    private const string Url = "https://hooks.example.com:8443/evos/secret-path?key=query-secret";

    private readonly ServiceTokenDao _dao = DB.CreateInMemory().ServiceTokenDao;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly ServiceTokenManager _tokens;
    private readonly FakeTransport _transport = new();
    private readonly WebhookSender _sender;

    public WebhookSenderTest(ITestOutputHelper output) : base(output)
    {
        _tokens = new ServiceTokenManager(_dao, _time, ServiceApiKey);
        _sender = new WebhookSender(_tokens, _transport, _time);
    }

    // A token and the key its webhook secret stands for
    private (string Id, byte[] Key) NewToken(string? webhookUrl = Url, int lifetimeDays = 7)
    {
        ServiceTokenResult created = _tokens.Create(
            "site", null, [ServiceScope.Players], false, lifetimeDays, webhookUrl, AdminId);
        return (created.Token!.Id, KeyOf(created.WebhookSecret));
    }

    private static byte[] KeyOf(string? secret) =>
        secret is null ? [] : Convert.FromBase64String(secret[ServiceWebhooks.SecretPrefix.Length..]);

    private string Enqueue(string tokenId, object? data = null) =>
        _sender.Enqueue(tokenId, "test.thing", data ?? new { })!;

    // As a receiver checks it, by the spec, without ServiceWebhooks
    private static string Signature(byte[] key, WebhookRequest request)
    {
        byte[] content = [..Encoding.UTF8.GetBytes($"{request.Id}.{request.Timestamp}."), ..request.Body];
        return "v1," + Convert.ToBase64String(HMACSHA256.HashData(key, content));
    }

    private static WebhookAttemptResult Result(string answer) =>
        int.TryParse(answer, out int status) ? WebhookAttemptResult.Answered(status) : WebhookAttemptResult.Failed(answer);

    [Fact]
    public async Task Enqueue_WithoutAWebhook_IsNull()
    {
        (string noWebhook, _) = NewToken(webhookUrl: null);
        (string revoked, _) = NewToken();
        _tokens.Revoke(revoked, AdminId);
        (string active, _) = NewToken();
        WebhookSender serviceApiOff = new(
            new ServiceTokenManager(_dao, _time, ""), _transport, _time);

        Assert.Null(_sender.Enqueue(noWebhook, "test.thing", new { }));
        Assert.Null(_sender.Enqueue(revoked, "test.thing", new { }));
        Assert.Null(_sender.Enqueue("no such token", "test.thing", new { }));
        Assert.Null(_sender.Ping(noWebhook, "site"));
        Assert.Null(serviceApiOff.Enqueue(active, "test.thing", new { }));

        await _sender.DeliverDueAsync();
        Assert.Empty(_transport.Requests);
    }

    [Fact]
    public async Task Deliver_PostsTheEnvelopeSignedWithTheTokensKey()
    {
        (string tokenId, byte[] key) = NewToken();
        string id = Enqueue(tokenId, new { MatchName = "final", Scope = ServiceScope.Players });
        _time.Advance(TimeSpan.FromMilliseconds(900));

        await _sender.DeliverDueAsync();

        WebhookRequest request = Assert.Single(_transport.Requests);
        Assert.Equal(Url, request.Url.AbsoluteUri);
        Assert.Equal(id, request.Id);
        Assert.Matches("^msg_[0-9a-f]{32}$", request.Id);
        Assert.Equal(_time.GetUtcNow().ToUnixTimeSeconds(), request.Timestamp);
        Assert.Equal(
            """{"type":"test.thing","timestamp":"2026-01-01T12:00:00Z","data":{"matchName":"final","scope":"Players"}}""",
            Encoding.UTF8.GetString(request.Body));
        Assert.Equal(Signature(key, request), request.Signature);
    }

    // What a manager that enqueues after releasing its lock passes: the envelope tells when it happened, the attempt's
    // header when it was sent
    [Fact]
    public async Task Enqueue_HappenedEarlier_TheEnvelopesTimestamp()
    {
        (string tokenId, _) = NewToken();
        DateTime happenedAt = _time.GetUtcNow().UtcDateTime.AddSeconds(-3);

        _sender.Enqueue(tokenId, "test.thing", new { }, happenedAt);
        await _sender.DeliverDueAsync();

        WebhookRequest request = Assert.Single(_transport.Requests);
        Assert.Equal(
            """{"type":"test.thing","timestamp":"2026-01-01T11:59:57Z","data":{}}""",
            Encoding.UTF8.GetString(request.Body));
        Assert.Equal(_time.GetUtcNow().ToUnixTimeSeconds(), request.Timestamp);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(202)]
    [InlineData(204)]
    [InlineData(299)]
    public async Task Deliver_2xx_IsDelivered(int status)
    {
        (string tokenId, _) = NewToken();
        Enqueue(tokenId);
        _transport.Answer = _ => Task.FromResult(WebhookAttemptResult.Answered(status));

        await _sender.DeliverDueAsync();
        _time.Advance(TimeSpan.FromDays(1));
        await _sender.DeliverDueAsync();

        Assert.Single(_transport.Requests);
    }

    [Fact]
    public async Task Deliver_Failing_IsRetriedOnScheduleWithTheSameBytes_ThenDropped()
    {
        using LogCapture logs = new();
        (string tokenId, byte[] key) = NewToken();
        string id = Enqueue(tokenId);
        _transport.Answer = _ => Task.FromResult(WebhookAttemptResult.Answered(500));

        await _sender.DeliverDueAsync();
        foreach (TimeSpan delay in WebhookSender.AttemptDelays.Skip(1))
        {
            int attempts = _transport.Requests.Count;
            _time.Advance(delay - TimeSpan.FromSeconds(1));
            await _sender.DeliverDueAsync();
            Assert.Equal(attempts, _transport.Requests.Count);

            _time.Advance(TimeSpan.FromSeconds(1));
            await _sender.DeliverDueAsync();
            Assert.Equal(attempts + 1, _transport.Requests.Count);
        }
        _time.Advance(TimeSpan.FromDays(1));
        await _sender.DeliverDueAsync();

        Assert.Equal(6, _transport.Requests.Count);
        Assert.All(_transport.Requests, request =>
        {
            Assert.Equal(id, request.Id);
            Assert.Same(_transport.Requests[0].Body, request.Body);
            Assert.Equal(Signature(key, request), request.Signature);
        });
        Assert.Equal(6, _transport.Requests.Select(request => request.Timestamp).Distinct().Count());
        Assert.Contains(logs.Mentioning(id), e => e.Level == Level.Warn && e.RenderedMessage.Contains("dropped"));
    }

    [Theory]
    [InlineData("500")]
    [InlineData("404")]
    [InlineData("410")]
    [InlineData("301")]
    [InlineData("302")]
    [InlineData("Timeout")]
    [InlineData("ConnectionError")]
    [InlineData("NameResolutionError")]
    public async Task Deliver_NotA2xx_IsRetried(string answer)
    {
        (string tokenId, _) = NewToken();
        Enqueue(tokenId);
        _transport.Answer = _ => Task.FromResult(Result(answer));

        await _sender.DeliverDueAsync();
        _time.Advance(WebhookSender.AttemptDelays[1]);
        await _sender.DeliverDueAsync();

        Assert.Equal(2, _transport.Requests.Count);
    }

    [Fact]
    public async Task Deliver_TransportThrows_IsRetried()
    {
        (string tokenId, _) = NewToken();
        Enqueue(tokenId);
        _transport.Answer = _ => throw new InvalidOperationException("no answer");

        await _sender.DeliverDueAsync();
        _time.Advance(WebhookSender.AttemptDelays[1]);
        await _sender.DeliverDueAsync();

        Assert.Equal(2, _transport.Requests.Count);
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("expired")]
    [InlineData("cleared")]
    public async Task Deliver_TokenWithoutAWebhookNow_GetsNothingMore(string what)
    {
        (string tokenId, _) = NewToken(lifetimeDays: 1);
        Enqueue(tokenId);
        Enqueue(tokenId);
        Enqueue(tokenId);
        _transport.Answer = _ => Task.FromResult(WebhookAttemptResult.Answered(500));
        await _sender.DeliverDueAsync();
        Assert.Equal(2, _transport.Requests.Count);

        switch (what)
        {
            case "revoked":
                _tokens.Revoke(tokenId, AdminId);
                break;
            case "expired":
                _time.Advance(TimeSpan.FromDays(1));
                break;
            case "cleared":
                _tokens.SetWebhook(tokenId, null, AdminId);
                break;
        }
        _time.Advance(TimeSpan.FromHours(1));
        await _sender.DeliverDueAsync();
        await _sender.DeliverDueAsync();

        Assert.Equal(2, _transport.Requests.Count);
        if (what == "cleared")
        {
            // Dropped, not held back
            _tokens.SetWebhook(tokenId, Url, AdminId);
            _time.Advance(TimeSpan.FromHours(3));
            await _sender.DeliverDueAsync();
            Assert.Equal(2, _transport.Requests.Count);
        }
    }

    [Fact]
    public async Task Deliver_UrlChanged_SendsTheRestThereWithTheNewSecret()
    {
        (string tokenId, byte[] oldKey) = NewToken();
        Enqueue(tokenId);
        _transport.Answer = _ => Task.FromResult(WebhookAttemptResult.Answered(500));
        await _sender.DeliverDueAsync();

        ServiceTokenResult changed = _tokens.SetWebhook(tokenId, "https://other.example.com/evos", AdminId);
        _time.Advance(WebhookSender.AttemptDelays[1]);
        await _sender.DeliverDueAsync();

        WebhookRequest retried = _transport.Requests[1];
        Assert.Equal("https://other.example.com/evos", retried.Url.AbsoluteUri);
        Assert.Equal(Signature(KeyOf(changed.WebhookSecret), retried), retried.Signature);
        Assert.NotEqual(Signature(oldKey, retried), retried.Signature);
    }

    [Fact]
    public async Task Enqueue_MoreThanATokenMayHavePending_DropsTheOldest()
    {
        using LogCapture logs = new();
        (string tokenId, _) = NewToken();
        string[] ids = Enumerable.Range(0, WebhookSender.MaxPendingPerToken + 1).Select(_ => Enqueue(tokenId)).ToArray();

        int sent;
        do
        {
            sent = _transport.Requests.Count;
            await _sender.DeliverDueAsync();
        } while (_transport.Requests.Count > sent);

        Assert.Equal(ids.Skip(1), _transport.Requests.Select(request => request.Id));
        Assert.Contains(logs.Mentioning(ids[0]), e => e.Level == Level.Warn);
    }

    [Fact]
    public void Deliver_AtMostTwoAttemptsPerTokenAndEightInAll()
    {
        string[] tokenIds = Enumerable.Range(0, 5)
            .Select(i => NewToken($"https://hooks{i}.example.com/evos").Id)
            .ToArray();
        foreach (string tokenId in tokenIds)
        {
            Enqueue(tokenId);
            Enqueue(tokenId);
            Enqueue(tokenId);
        }
        List<(WebhookRequest Request, TaskCompletionSource<WebhookAttemptResult> Answer)> attempts = [];
        _transport.Answer = request =>
        {
            TaskCompletionSource<WebhookAttemptResult> answer = new();
            attempts.Add((request, answer));
            return answer.Task;
        };
        int InFlight(string host) =>
            attempts.Count(attempt => attempt.Request.Url.Host == host && !attempt.Answer.Task.IsCompleted);

        _ = _sender.DeliverDueAsync();
        _ = _sender.DeliverDueAsync();

        Assert.Equal(WebhookSender.MaxInFlight, attempts.Count);
        Assert.All(attempts, attempt => Assert.True(InFlight(attempt.Request.Url.Host) <= 2));

        attempts[0].Answer.SetResult(WebhookAttemptResult.Answered(200));
        _ = _sender.DeliverDueAsync();

        Assert.Equal(WebhookSender.MaxInFlight + 1, attempts.Count);
        Assert.Equal(WebhookSender.MaxInFlight, attempts.Count(attempt => !attempt.Answer.Task.IsCompleted));
        Assert.All(attempts, attempt => Assert.True(InFlight(attempt.Request.Url.Host) <= 2));

        foreach (var attempt in attempts.Where(attempt => !attempt.Answer.Task.IsCompleted))
        {
            attempt.Answer.SetResult(WebhookAttemptResult.Answered(200));
        }
    }

    [Fact]
    public async Task Deliver_InFlight_IsNotStartedAgain()
    {
        (string tokenId, _) = NewToken();
        Enqueue(tokenId);
        TaskCompletionSource<WebhookAttemptResult> answer = new();
        _transport.Answer = _ => answer.Task;

        Task first = _sender.DeliverDueAsync();
        _time.Advance(TimeSpan.FromHours(1));
        await _sender.DeliverDueAsync();
        Assert.Single(_transport.Requests);

        // The next attempt counts from the end of this one
        answer.SetResult(WebhookAttemptResult.Answered(500));
        await first;
        _transport.Answer = _ => Task.FromResult(WebhookAttemptResult.Answered(200));
        _time.Advance(WebhookSender.AttemptDelays[1] - TimeSpan.FromSeconds(1));
        await _sender.DeliverDueAsync();
        Assert.Single(_transport.Requests);
        _time.Advance(TimeSpan.FromSeconds(1));
        await _sender.DeliverDueAsync();
        Assert.Equal(2, _transport.Requests.Count);
    }

    [Fact]
    public async Task Ping_AnswersThePendingOne()
    {
        (string tokenId, _) = NewToken();
        TaskCompletionSource<WebhookAttemptResult> answer = new();
        _transport.Answer = _ => answer.Task;

        string first = _sender.Ping(tokenId, "site")!;
        Assert.Equal(first, _sender.Ping(tokenId, "site"));
        Task attempt = _sender.DeliverDueAsync();
        Assert.Equal(first, _sender.Ping(tokenId, "site"));
        answer.SetResult(WebhookAttemptResult.Answered(200));
        await attempt;

        string second = _sender.Ping(tokenId, "site")!;
        Assert.NotEqual(first, second);
        WebhookRequest request = Assert.Single(_transport.Requests);
        Assert.Equal(
            $$$"""{"type":"ping","timestamp":"2026-01-01T12:00:00Z","data":{"tokenId":"{{{tokenId}}}","tokenName":"site"}}""",
            Encoding.UTF8.GetString(request.Body));
        // Other webhooks are each their own
        Assert.NotEqual(Enqueue(tokenId), Enqueue(tokenId));
    }

    [Fact]
    public async Task Logs_TheReceiversHostOnly()
    {
        using LogCapture logs = new();
        (string tokenId, _) = NewToken();
        string id = Enqueue(tokenId, new { Value = "payload-secret" });
        Queue<Func<Task<WebhookAttemptResult>>> answers = new(
        [
            () => Task.FromResult(WebhookAttemptResult.Answered(500)),
            () => throw new InvalidOperationException("exception-secret at " + Url),
            () => Task.FromResult(WebhookAttemptResult.Answered(200)),
        ]);
        _transport.Answer = _ => answers.Dequeue()();

        await _sender.DeliverDueAsync();
        _time.Advance(WebhookSender.AttemptDelays[1]);
        await _sender.DeliverDueAsync();
        _time.Advance(WebhookSender.AttemptDelays[2]);
        await _sender.DeliverDueAsync();

        List<string> messages = logs.Mentioning(id).Select(e => e.RenderedMessage).ToList();
        Assert.Equal(4, messages.Count);
        Assert.Contains("HTTP 500", messages[1]);
        Assert.Contains(nameof(InvalidOperationException), messages[2]);
        Assert.Contains("HTTP 200", messages[3]);
        Assert.All(messages, message =>
        {
            Assert.Contains("hooks.example.com:8443", message);
            Assert.DoesNotContain("evos", message);
            Assert.DoesNotContain("secret", message);
            Assert.DoesNotContain("v1,", message);
            Assert.DoesNotContain(ServiceWebhooks.SecretPrefix, message);
        });
    }

    private sealed class FakeTransport : IWebhookTransport
    {
        public readonly List<WebhookRequest> Requests = [];
        // What an attempt gets: 200 unless a test says otherwise
        public Func<WebhookRequest, Task<WebhookAttemptResult>> Answer =
            _ => Task.FromResult(WebhookAttemptResult.Answered(200));

        public Task<WebhookAttemptResult> SendAsync(WebhookRequest request)
        {
            Requests.Add(request);
            return Answer(request);
        }
    }
}
