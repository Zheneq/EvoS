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

/// <summary>
/// Sends service tokens' webhooks, each to the URL an admin set on its token, signed with the token's webhook key, as
/// Standard Webhooks has it (<see cref="ServiceWebhooks"/>). A feature enqueues a webhook and goes on: attempts are made
/// on <see cref="WebhookDeliveryService"/>'s ticks, never on the caller's thread, and a failure stops nothing else.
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
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new Envelope(type, happenedAt ?? now.UtcDateTime, data), _json);
        Delivery delivery = new("msg_" + Guid.NewGuid().ToString("N"), tokenId, type, body) { DueAt = now };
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
