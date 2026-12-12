#nullable enable
using System;
using System.Threading.Tasks;

namespace CentralServer.ApiServer;

/// <summary>
/// Sends one attempt of a webhook or a call (<see cref="WebhookSender"/>). Thin, so that the sender's tests need no
/// HTTP.
/// </summary>
public interface IWebhookTransport
{
    /// <summary>
    /// POSTs the body to the URL with the Standard Webhooks headers. Answers the receiver's status, with as much of the
    /// answer's body as the request asks for, or why there was no answer. May throw for anything else, which the sender
    /// counts as a failed attempt.
    /// </summary>
    Task<WebhookAttemptResult> SendAsync(WebhookRequest request);
}

/// <summary>
/// One attempt of a webhook or a call: where it goes, its <c>webhook-*</c> headers, and the bytes sent.
/// </summary>
/// <param name="Timestamp">The attempt's time, in Unix seconds</param>
/// <param name="MaxAnswerBytes">How much of the answer's body to read: none for a webhook, whose status is the
/// answer; the start of a call's, which says what the receiver made of it</param>
public sealed record WebhookRequest(
    Uri Url,
    string Id,
    long Timestamp,
    string Signature,
    byte[] Body,
    int MaxAnswerBytes = 0);

/// <summary>
/// How an attempt ended: the receiver's HTTP status, with the start of the answer's body if the request asked for it,
/// or why there was no answer (an error's kind, not its message).
/// </summary>
/// <param name="Body">Up to <see cref="WebhookRequest.MaxAnswerBytes"/> of the answer's body; null if the request
/// asked for none</param>
public sealed record WebhookAttemptResult(int? Status, string? Error, byte[]? Body = null)
{
    /// <summary>Only a 2xx answer delivers a webhook: a redirect is a failed attempt, as Standard Webhooks has it.</summary>
    public bool Delivered => Status is >= 200 and <= 299;

    public static WebhookAttemptResult Answered(int status, byte[]? body = null) => new(status, null, body);

    public static WebhookAttemptResult Failed(string error) => new(null, error);

    public override string ToString() => Status is { } status ? $"HTTP {status}" : Error ?? "no answer";
}
