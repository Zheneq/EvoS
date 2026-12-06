#nullable enable
using System;
using System.Threading.Tasks;

namespace CentralServer.ApiServer;

/// <summary>Sends one attempt of a webhook (<see cref="WebhookSender"/>). Thin, so that the sender's tests need no HTTP.</summary>
public interface IWebhookTransport
{
    /// <summary>
    /// POSTs the body to the URL with the Standard Webhooks headers. Answers the receiver's status, or why there was
    /// none. May throw for anything else, which the sender counts as a failed attempt.
    /// </summary>
    Task<WebhookAttemptResult> SendAsync(WebhookRequest request);
}

/// <summary>One attempt of a webhook: where it goes, its <c>webhook-*</c> headers, and the bytes sent.</summary>
/// <param name="Timestamp">The attempt's time, in Unix seconds</param>
public sealed record WebhookRequest(Uri Url, string Id, long Timestamp, string Signature, byte[] Body);

/// <summary>How an attempt ended: the receiver's HTTP status, or why there was none (an error's kind, not its message).</summary>
public sealed record WebhookAttemptResult(int? Status, string? Error)
{
    /// <summary>Only a 2xx answer delivers a webhook: a redirect is a failed attempt, as Standard Webhooks has it.</summary>
    public bool Delivered => Status is >= 200 and <= 299;

    public static WebhookAttemptResult Answered(int status) => new(status, null);

    public static WebhookAttemptResult Failed(string error) => new(null, error);

    public override string ToString() => Status is { } status ? $"HTTP {status}" : Error ?? "no answer";
}
