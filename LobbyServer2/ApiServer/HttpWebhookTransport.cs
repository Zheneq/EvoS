#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace CentralServer.ApiServer;

/// <summary>
/// Sends webhooks and calls over HTTP with one client for every receiver. It never follows a redirect, sends no cookies
/// and no credentials, and gives up on connecting after 5 s and on an attempt after 10 s. It reads no more of an
/// answer's body than the request asks for: none of a webhook's, whose status is the answer, and the start of a call's.
/// Its connections are replaced every few minutes, so that a receiver's new address is seen.
/// </summary>
/// <param name="timeout">How long an attempt may take, until the answer's headers and the part of its body asked for:
/// 10 s unless a test says otherwise</param>
public sealed class HttpWebhookTransport(TimeSpan? timeout = null) : IWebhookTransport, IDisposable
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(10);

    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        Credentials = null,
        PreAuthenticate = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        // Not even to reuse the connection: an answer with a body left unread closes it
        MaxResponseDrainSize = 0,
    })
    {
        // Until the answer's headers; the deadline of SendAsync covers the body too
        Timeout = timeout ?? TimeSpan.FromSeconds(10),
        DefaultRequestHeaders = { UserAgent = { new ProductInfoHeaderValue("EvoS-Webhooks", "1") } },
    };

    public async Task<WebhookAttemptResult> SendAsync(WebhookRequest request)
    {
        using HttpRequestMessage message = new(HttpMethod.Post, request.Url);
        message.Content = new ByteArrayContent(request.Body);
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        message.Headers.Add("webhook-id", request.Id);
        message.Headers.Add("webhook-timestamp", request.Timestamp.ToString(CultureInfo.InvariantCulture));
        message.Headers.Add("webhook-signature", request.Signature);
        using CancellationTokenSource deadline = new(_timeout);
        try
        {
            using HttpResponseMessage response =
                await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            byte[]? body = request.MaxAnswerBytes > 0
                ? await ReadAsync(response.Content, request.MaxAnswerBytes, deadline.Token)
                : null;
            return WebhookAttemptResult.Answered((int)response.StatusCode, body);
        }
        catch (HttpRequestException e)
        {
            return WebhookAttemptResult.Failed(e.HttpRequestError.ToString());
        }
        // The client's timeout or the deadline, whichever comes first
        catch (OperationCanceledException e)
            when (e.InnerException is TimeoutException || deadline.IsCancellationRequested)
        {
            return WebhookAttemptResult.Failed("Timeout");
        }
    }

    // Up to max bytes; the rest is left unread
    private static async Task<byte[]> ReadAsync(HttpContent content, int max, CancellationToken token)
    {
        await using Stream stream = await content.ReadAsStreamAsync(token);
        byte[] buffer = new byte[max];
        int read = 0;
        while (read < max)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(read), token);
            if (count == 0)
            {
                break;
            }
            read += count;
        }
        return buffer[..read];
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}
