#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using log4net;

namespace CentralServer.ApiServer;

/// <summary>What a call's receiver made of it (<see cref="WebhookSender.CallAsync"/>).</summary>
public enum WebhookCallOutcome
{
    Done,       // a 2xx with a JSON object body
    Refused,    // a 4xx with a message
    NotReached, // any other answer, none, or no webhook
}

/// <summary>What a call's receiver answered.</summary>
/// <param name="Message">The receiver's message, trimmed and cut: maybe one when it is done, always one when it
/// refused, none when it was not reached</param>
/// <param name="Reason">Why it was not reached, for the log: the status and what the body lacked, or the error</param>
public sealed record WebhookCallResult(WebhookCallOutcome Outcome, string? Message, string? Reason)
{
    public static WebhookCallResult Done(string? message) => new(WebhookCallOutcome.Done, message, null);

    public static WebhookCallResult Refused(string message) => new(WebhookCallOutcome.Refused, message, null);

    public static WebhookCallResult NotReached(string reason) => new(WebhookCallOutcome.NotReached, null, reason);
}

/// <summary>
/// Sends service tokens' webhooks, each to the URL an admin set on its token, signed with the token's webhook key, as
/// Standard Webhooks has it (<see cref="ServiceWebhooks"/>). A feature enqueues a webhook and goes on: attempts are made
/// on <see cref="WebhookDeliveryService"/>'s ticks, never on the caller's thread, and a failure stops nothing else.
/// A call (<see cref="CallAsync"/>) is the other kind: sent at once, once, and answered with what the receiver made of
/// it, for a feature that waits for the answer.
/// <para>
/// An attempt without a 2xx answer, a redirect included, is retried after 10 s, 1 min, 5 min, 30 min and 2 h; then the
/// webhook is dropped. Each attempt looks the token up, so a revoked or expired token, or one whose webhook was
/// cleared, gets nothing more, and one whose URL changed gets the rest at its new URL, signed with its new secret.
/// Webhooks are delivered at least once and in no set order, and pending ones are lost on a restart.
/// </para>
/// <para>
/// Bounded: at most <see cref="MaxPendingPerToken"/> pending per token (the oldest dropped), <see cref="MaxInFlight"/>
/// attempts at a time, <see cref="MaxInFlightPerToken"/> per token, so that one dead receiver holds up no other.
/// Logs name the receiver's host and port only, never its path or query, a payload or a signature.
/// </para>
/// </summary>
public sealed class WebhookSender(ServiceTokenManager tokens, IWebhookTransport transport, TimeProvider time)
{
    private static readonly ILog log = LogManager.GetLogger(typeof(WebhookSender));

    /// <summary>A ping, which a service asks for to check its receiver</summary>
    public const string PingType = "ping";

    internal const int MaxPendingPerToken = 1000;
    internal const int MaxInFlight = 8;
    internal const int MaxInFlightPerToken = 2;

    /// <summary>How much of a call's answer is read: a JSON object longer than that counts as none.</summary>
    internal const int MaxCallAnswerBytes = 4 * 1024;
    /// <summary>The longest a receiver's message to a call is taken, in characters: the rest is cut.</summary>
    public const int MaxCallMessageLength = 500;

    /// <summary>How long each attempt waits after the one before: the first none, the last 2.6 hours after it.</summary>
    internal static readonly ImmutableArray<TimeSpan> AttemptDelays =
    [
        TimeSpan.Zero,
        TimeSpan.FromSeconds(10),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(2),
    ];

    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Lock _lock = new();
    // Each token's pending webhooks, oldest first, the ones in flight included
    private readonly Dictionary<string, List<Delivery>> _pending = new();
    private int _inFlight;

    /// <summary>
    /// Queues a webhook to the token's receiver: <c>{"type", "timestamp", "data"}</c>, the envelope Standard Webhooks
    /// suggests, with the time it happened and the data in camelCase with enums by name. Answers the webhook's id,
    /// which each of its attempts carries as <c>webhook-id</c>, or null if the token is not active or has no webhook,
    /// or the service API is off. Calls nothing out under its lock, so a manager may call it after releasing its own.
    /// </summary>
    /// <param name="happenedAt">When it happened, in UTC; null for now. A manager that calls this after releasing its
    /// lock passes the time of the change, so that receivers can order its webhooks by when what they tell of happened,
    /// however the calls were ordered.</param>
    public string? Enqueue(string tokenId, string type, object data, DateTime? happenedAt = null) =>
        EnqueueImpl(tokenId, type, data, happenedAt, coalesce: false);

    /// <summary>Queues a ping to the token's receiver, or answers the one still pending for the token. Null as
    /// <see cref="Enqueue"/>.</summary>
    public string? Ping(string tokenId, string tokenName) =>
        EnqueueImpl(tokenId, PingType, new PingData(tokenId, tokenName), null, coalesce: true);

    private string? EnqueueImpl(string tokenId, string type, object data, DateTime? happenedAt, bool coalesce)
    {
        ServiceTokenWebhook? webhook = tokens.FindWebhook(tokenId);
        if (webhook is null)
        {
            return null;
        }

        DateTimeOffset now = time.GetUtcNow();
        // Once, so that every attempt sends the same bytes
        byte[] body = Serialize(type, happenedAt ?? now.UtcDateTime, data);
        Delivery delivery = new(NewId(), tokenId, type, body) { DueAt = now };
        Delivery? dropped = null;
        lock (_lock)
        {
            if (!_pending.TryGetValue(tokenId, out List<Delivery>? queue))
            {
                queue = [];
                _pending.Add(tokenId, queue);
            }
            if (coalesce && queue.FirstOrDefault(pending => pending.Type == type) is { } queued)
            {
                return queued.Id;
            }
            if (queue.Count >= MaxPendingPerToken)
            {
                // The newer one carries newer state. One in flight stays: its attempt is under way.
                dropped = queue.First(pending => !pending.InFlight);
                queue.Remove(dropped);
            }
            queue.Add(delivery);
        }

        string target = ServiceWebhooks.LogTarget(webhook.Url);
        if (dropped is not null)
        {
            log.Warn($"{Describe(dropped, target)}: dropped after {dropped.Attempts} attempts, "
                     + $"for the token has {MaxPendingPerToken} webhooks pending");
        }
        log.Debug($"{Describe(delivery, target)}: queued");
        return delivery.Id;
    }

    /// <summary>
    /// Starts every webhook that is due and not in flight, oldest first, as many as the caps allow, and answers when
    /// the attempts it started are over. <see cref="WebhookDeliveryService"/> calls it every second without waiting.
    /// </summary>
    internal Task DeliverDueAsync()
    {
        DateTimeOffset now = time.GetUtcNow();
        List<Delivery> starting = [];
        lock (_lock)
        {
            foreach (List<Delivery> queue in _pending.Values)
            {
                int tokenInFlight = queue.Count(pending => pending.InFlight);
                foreach (Delivery delivery in queue)
                {
                    if (_inFlight >= MaxInFlight || tokenInFlight >= MaxInFlightPerToken)
                    {
                        break;
                    }
                    if (!delivery.InFlight && delivery.DueAt <= now)
                    {
                        delivery.InFlight = true;
                        _inFlight++;
                        tokenInFlight++;
                        starting.Add(delivery);
                    }
                }
            }
        }
        return starting.Count == 0 ? Task.CompletedTask : Task.WhenAll(starting.Select(AttemptAsync));
    }

    // Never throws
    private async Task AttemptAsync(Delivery delivery)
    {
        string? target = null;
        WebhookAttemptResult result;
        try
        {
            // As the token is now
            ServiceTokenWebhook? webhook = tokens.FindWebhook(delivery.TokenId);
            if (webhook is null)
            {
                DropToken(delivery);
                return;
            }
            target = ServiceWebhooks.LogTarget(webhook.Url);
            long timestamp = time.GetUtcNow().ToUnixTimeSeconds();
            string signature = ServiceWebhooks.Sign(webhook.Key, delivery.Id, timestamp, delivery.Body);
            result = await transport.SendAsync(
                new WebhookRequest(webhook.Url, delivery.Id, timestamp, signature, delivery.Body));
        }
        catch (Exception e)
        {
            // Its type, not its message, which may say more than the receiver's host
            result = WebhookAttemptResult.Failed(e.GetType().Name);
        }
        Attempted(delivery, target, result);
    }

    private void Attempted(Delivery delivery, string? target, WebhookAttemptResult result)
    {
        DateTimeOffset now = time.GetUtcNow();
        int attempt;
        TimeSpan? retryIn = null;
        lock (_lock)
        {
            delivery.InFlight = false;
            _inFlight--;
            attempt = ++delivery.Attempts;
            if (!result.Delivered && attempt < AttemptDelays.Length)
            {
                retryIn = AttemptDelays[attempt];
                delivery.DueAt = now + retryIn.Value;
            }
            else
            {
                Remove(delivery);
            }
        }

        string what = $"{Describe(delivery, target ?? "its receiver")}: attempt {attempt}";
        if (result.Delivered)
        {
            log.Info($"{what} delivered: {result}");
        }
        else if (retryIn is { } delay)
        {
            log.Info($"{what} failed: {result}; next in {delay}");
        }
        else
        {
            log.Warn($"{what} failed: {result}; dropped after {attempt} attempts");
        }
    }

    // The token is not active or has no webhook now: drops the attempt and every webhook of the token not in flight
    private void DropToken(Delivery attempted)
    {
        int dropped;
        lock (_lock)
        {
            attempted.InFlight = false;
            _inFlight--;
            List<Delivery> queue = _pending[attempted.TokenId];
            dropped = queue.RemoveAll(pending => !pending.InFlight);
            if (queue.Count == 0)
            {
                _pending.Remove(attempted.TokenId);
            }
        }
        log.Info($"Dropped {dropped} webhooks for service token {attempted.TokenId}: "
                 + "it is revoked or expired, or has no webhook now");
    }

    // Under the lock
    private void Remove(Delivery delivery)
    {
        List<Delivery> queue = _pending[delivery.TokenId];
        queue.Remove(delivery);
        if (queue.Count == 0)
        {
            _pending.Remove(delivery.TokenId);
        }
    }

    /// <summary>
    /// Calls the token's receiver and answers what it made of the call: POSTs the envelope <see cref="Enqueue"/> sends,
    /// signed as a webhook is, now and once, and reads up to <see cref="MaxCallAnswerBytes"/> of the answer. A 2xx
    /// whose body is a JSON object is <see cref="WebhookCallOutcome.Done"/>, with the object's <c>message</c> if it has
    /// one; a 4xx whose body is a JSON object with a <c>message</c> is <see cref="WebhookCallOutcome.Refused"/>. Any
    /// other answer, none, or no webhook is <see cref="WebhookCallOutcome.NotReached"/>: a bare 2xx is most likely a
    /// receiver that did not handle the call, a 4xx without a message one that refused the request itself (a failed
    /// signature check, a wrong path), not what it asked. A message is a string, trimmed and cut at
    /// <see cref="MaxCallMessageLength"/>; a blank one is none. Not queued, not retried, and not counted against the
    /// queue's bounds: whoever calls waits for the answer, and may call again. Never throws.
    /// </summary>
    public async Task<WebhookCallResult> CallAsync(string tokenId, string type, object data)
    {
        string id = NewId();
        ServiceTokenWebhook? webhook = tokens.FindWebhook(tokenId);
        if (webhook is null)
        {
            log.Info($"Call {id} ({type}) of service token {tokenId}: not sent, "
                     + "for the token is revoked or expired, or has no webhook");
            return WebhookCallResult.NotReached("no webhook");
        }

        string what = $"Call {id} ({type}) of service token {tokenId} to {ServiceWebhooks.LogTarget(webhook.Url)}";
        WebhookAttemptResult answer;
        try
        {
            DateTimeOffset now = time.GetUtcNow();
            byte[] body = Serialize(type, now.UtcDateTime, data);
            long timestamp = now.ToUnixTimeSeconds();
            string signature = ServiceWebhooks.Sign(webhook.Key, id, timestamp, body);
            answer = await transport.SendAsync(
                new WebhookRequest(webhook.Url, id, timestamp, signature, body, MaxCallAnswerBytes));
        }
        catch (Exception e)
        {
            // Its type, not its message, which may say more than the receiver's host
            answer = WebhookAttemptResult.Failed(e.GetType().Name);
        }

        WebhookCallResult result = Outcome(answer);
        if (result.Outcome != WebhookCallOutcome.NotReached)
        {
            log.Info($"{what}: {result.Outcome}: {answer}");
        }
        else if (answer.Status is not null)
        {
            // The receiver answered, but not as a call is answered
            log.Warn($"{what}: not taken: {result.Reason}");
        }
        else
        {
            log.Info($"{what}: no answer: {result.Reason}");
        }
        return result;
    }

    private static WebhookCallResult Outcome(WebhookAttemptResult answer)
    {
        switch (answer.Status)
        {
            case null:
                return WebhookCallResult.NotReached(answer.ToString());
            case >= 200 and <= 299:
                return ReadAnswer(answer.Body, out string? message)
                    ? WebhookCallResult.Done(message)
                    : WebhookCallResult.NotReached($"{answer} without a JSON object");
            case >= 400 and <= 499:
                return ReadAnswer(answer.Body, out string? refusal) && refusal is not null
                    ? WebhookCallResult.Refused(refusal)
                    : WebhookCallResult.NotReached($"{answer} without a message");
            default:
                return WebhookCallResult.NotReached(answer.ToString());
        }
    }

    // Whether the body is a JSON object, and its message, if it has one that is not blank: trimmed and cut
    private static bool ReadAnswer(byte[]? body, out string? message)
    {
        message = null;
        if (body is null)
        {
            return false;
        }
        try
        {
            using JsonDocument json = JsonDocument.Parse(body.AsMemory(body.AsSpan().StartsWith(Utf8Bom) ? 3 : 0));
            if (json.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            if (json.RootElement.TryGetProperty("message", out JsonElement text)
                && text.ValueKind == JsonValueKind.String)
            {
                message = Cut(text.GetString()!.Trim());
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    // Null for a blank one; not between the two halves of a surrogate pair
    private static string? Cut(string message)
    {
        if (message.Length == 0)
        {
            return null;
        }
        if (message.Length <= MaxCallMessageLength)
        {
            return message;
        }
        int length = char.IsHighSurrogate(message[MaxCallMessageLength - 1])
            ? MaxCallMessageLength - 1
            : MaxCallMessageLength;
        return message[..length].TrimEnd();
    }

    private static string NewId() => "msg_" + Guid.NewGuid().ToString("N");

    private byte[] Serialize(string type, DateTime timestamp, object data) =>
        JsonSerializer.SerializeToUtf8Bytes(new Envelope(type, timestamp, data), _json);

    private static string Describe(Delivery delivery, string target) =>
        $"Webhook {delivery.Id} ({delivery.Type}) of service token {delivery.TokenId} to {target}";

    /// <summary>A ping's data: the token it is for.</summary>
    public sealed record PingData(string TokenId, string TokenName);

    private sealed record Envelope(string Type, DateTime Timestamp, object Data);

    private sealed class Delivery(string id, string tokenId, string type, byte[] body)
    {
        public string Id => id;
        public string TokenId => tokenId;
        public string Type => type;
        public byte[] Body => body;
        // Made so far
        public int Attempts;
        public DateTimeOffset DueAt;
        public bool InFlight;
    }
}
