using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CentralServer.ApiServer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// <see cref="HttpWebhookTransport"/> against a receiver of the test's own, on a port of its own on the loopback: what
/// it sends, and what it does not do with the answer.
/// </summary>
public class HttpWebhookTransportTest : IAsyncLifetime
{
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("""{"type":"ping"}""");

    private readonly WebApplication _receiver;
    private readonly HttpWebhookTransport _transport = new(TimeSpan.FromSeconds(3));
    private readonly ConcurrentQueue<HttpRequestSnapshot> _received = new();
    private readonly TaskCompletionSource _endlessAborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _redirectTargetHits;

    public HttpWebhookTransportTest()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        _receiver = builder.Build();
        _receiver.Urls.Add("http://127.0.0.1:0");

        _receiver.MapPost("/hook", async context =>
        {
            using MemoryStream body = new();
            await context.Request.Body.CopyToAsync(body);
            _received.Enqueue(new HttpRequestSnapshot(
                context.Request.Method,
                context.Request.Headers.ToDictionary(header => header.Key.ToLowerInvariant(), header => header.Value.ToString()),
                body.ToArray()));
        });
        _receiver.MapPost("/status/{code:int}", (int code) => Results.StatusCode(code));
        _receiver.MapPost("/redirect", () => Results.Redirect("/target"));
        _receiver.Map("/target", () =>
        {
            Interlocked.Increment(ref _redirectTargetHits);
            return Results.Ok();
        });
        _receiver.MapPost("/slow", async context =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted);
            }
            catch (OperationCanceledException)
            {
            }
        });
        // Answers 200 at once, then sends a body that never ends, until the lobby hangs up
        _receiver.MapPost("/endless", async context =>
        {
            byte[] chunk = new byte[64 * 1024];
            try
            {
                await context.Response.StartAsync(context.RequestAborted);
                while (true)
                {
                    await context.Response.Body.WriteAsync(chunk, context.RequestAborted);
                }
            }
            catch (Exception e) when (e is OperationCanceledException or IOException)
            {
            }
            _endlessAborted.TrySetResult();
        });
        // A call's answer: the status, with a body
        _receiver.MapPost("/answer/{code:int}", (int code) =>
            Results.Text("""{"message":"Registration closed."}""", "application/json", null, code));
        _receiver.MapPost("/empty", () => Results.Ok());
        // Answers 200 at once with the start of a body, and the rest never comes
        _receiver.MapPost("/slowBody", async context =>
        {
            try
            {
                await context.Response.StartAsync(context.RequestAborted);
                await context.Response.Body.WriteAsync("""{"message":"""u8.ToArray(), context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    public async Task InitializeAsync()
    {
        await _receiver.StartAsync();
    }

    public async Task DisposeAsync()
    {
        _transport.Dispose();
        await _receiver.DisposeAsync();
    }

    private Uri Url(string path) => new(new Uri(_receiver.Urls.Single()), path);

    private Task<WebhookAttemptResult> Send(Uri url) =>
        _transport.SendAsync(new WebhookRequest(url, "msg_1", 1700000000, "v1,c2lnbmF0dXJl", Body));

    // As a call is sent: reading up to that much of the answer
    private Task<WebhookAttemptResult> Call(
        Uri url,
        int maxAnswerBytes = 4096,
        HttpWebhookTransport? transport = null) =>
        (transport ?? _transport).SendAsync(
            new WebhookRequest(url, "msg_1", 1700000000, "v1,c2lnbmF0dXJl", Body, maxAnswerBytes));

    [Theory]
    [InlineData(200)]
    [InlineData(409)]
    [InlineData(500)]
    public async Task Call_ReadsTheAnswersBody(int status)
    {
        WebhookAttemptResult result = await Call(Url($"/answer/{status}"));

        Assert.Equal(status, result.Status);
        Assert.Equal("""{"message":"Registration closed."}""", Encoding.UTF8.GetString(result.Body!));
    }

    [Fact]
    public async Task Call_NoBody_ReadsNone()
    {
        WebhookAttemptResult result = await Call(Url("/empty"));

        Assert.Equal(200, result.Status);
        Assert.Empty(result.Body!);
    }

    // The rest is left unread: the connection is closed
    [Fact]
    public async Task Call_ReadsTheAnswersBodyUpToTheBound()
    {
        WebhookAttemptResult result = await Call(Url("/endless"), maxAnswerBytes: 4096);

        Assert.Equal(200, result.Status);
        Assert.Equal(4096, result.Body!.Length);
        await _endlessAborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // The deadline covers the body too, which the client's timeout does not
    [Fact]
    public async Task Call_ABodyThatNeverComes_TimesOut()
    {
        using HttpWebhookTransport transport = new(TimeSpan.FromMilliseconds(300));

        WebhookAttemptResult result = await Call(Url("/slowBody"), transport: transport);

        Assert.Equal(WebhookAttemptResult.Failed("Timeout"), result);
    }

    [Fact]
    public async Task Send_PostsTheBodyWithTheStandardWebhooksHeaders()
    {
        WebhookAttemptResult result = await Send(Url("/hook"));

        Assert.Equal(WebhookAttemptResult.Answered(200), result);
        HttpRequestSnapshot received = Assert.Single(_received);
        Assert.Equal("POST", received.Method);
        Assert.Equal(Body, received.Body);
        Assert.Equal("msg_1", received.Headers["webhook-id"]);
        Assert.Equal("1700000000", received.Headers["webhook-timestamp"]);
        Assert.Equal("v1,c2lnbmF0dXJl", received.Headers["webhook-signature"]);
        Assert.Equal("application/json", received.Headers["content-type"]);
        Assert.Equal("EvoS-Webhooks/1", received.Headers["user-agent"]);
        Assert.DoesNotContain("authorization", received.Headers.Keys);
        Assert.DoesNotContain("cookie", received.Headers.Keys);
    }

    [Theory]
    [InlineData(204)]
    [InlineData(404)]
    [InlineData(500)]
    public async Task Send_AnswersTheStatus(int status)
    {
        Assert.Equal(WebhookAttemptResult.Answered(status), await Send(Url($"/status/{status}")));
    }

    [Fact]
    public async Task Send_Redirect_IsNotFollowed()
    {
        Assert.Equal(WebhookAttemptResult.Answered(302), await Send(Url("/redirect")));
        Assert.Equal(0, _redirectTargetHits);
    }

    [Fact]
    public async Task Send_SlowReceiver_TimesOut()
    {
        using HttpWebhookTransport transport = new(TimeSpan.FromMilliseconds(300));

        WebhookAttemptResult result =
            await transport.SendAsync(new WebhookRequest(Url("/slow"), "msg_1", 1700000000, "v1,c2lnbmF0dXJl", Body));

        Assert.Equal(WebhookAttemptResult.Failed("Timeout"), result);
    }

    // Were the body read, the attempt would last until the timeout and fail
    [Fact]
    public async Task Send_TheAnswersBody_IsNotRead()
    {
        Assert.Equal(WebhookAttemptResult.Answered(200), await Send(Url("/endless")));

        await _endlessAborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Send_NoReceiver_IsAConnectionError()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        Assert.Equal(
            WebhookAttemptResult.Failed(nameof(HttpRequestError.ConnectionError)),
            await Send(new Uri($"http://127.0.0.1:{port}/hook")));
    }

    private sealed record HttpRequestSnapshot(string Method, Dictionary<string, string> Headers, byte[] Body);
}
