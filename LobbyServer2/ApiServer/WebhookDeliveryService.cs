#nullable enable
using System;
using System.Threading.Tasks;
using CentralServer.Utils;

namespace CentralServer.ApiServer;

/// <summary>
/// Every second, starts the service tokens' webhooks that are due (<see cref="WebhookSender"/>), so a webhook waits up to
/// a second for its first attempt. With nothing pending, a tick does nothing, and logs nothing.
/// </summary>
public class WebhookDeliveryService(WebhookSender sender, TimeProvider time)
    : PeriodicService(TimeSpan.FromSeconds(1), time, logRuns: false)
{
    internal override Task RunOnceAsync()
    {
        // Not awaited, so that a slow receiver delays no other's webhooks. The attempts handle their own failures.
        _ = sender.DeliverDueAsync();
        return Task.CompletedTask;
    }
}
