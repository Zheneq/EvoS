#nullable enable
using System;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;

namespace CentralServer.ApiServer;

/// <summary>
/// Sends webhooks over HTTP with one client for every receiver. It never follows a redirect, sends no cookies and no
/// credentials, gives up on connecting after 5 s and on an attempt after 10 s, and never reads an answer's body: the
/// status is the answer. Its connections are replaced every few minutes, so that a receiver's new address is seen.
/// </summary>
/// <param name="timeout">How long an attempt may take until the answer's headers: 10 s unless a test says otherwise</param>
public sealed class HttpWebhookTransport(TimeSpan? timeout = null) : IWebhookTransport, IDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        Credentials = null,
        PreAuthenticate = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        // Not even to reuse the connection: an answer with a body closes it
        MaxResponseDrainSize = 0,
    })
    {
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
        try
        {
            using HttpResponseMessage response =
                await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead);
            return WebhookAttemptResult.Answered((int)response.StatusCode);
        }
        catch (HttpRequestException e)
        {
            return WebhookAttemptResult.Failed(e.HttpRequestError.ToString());
        }
        catch (OperationCanceledException e) when (e.InnerException is TimeoutException)
        {
            return WebhookAttemptResult.Failed("Timeout");
        }
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}
