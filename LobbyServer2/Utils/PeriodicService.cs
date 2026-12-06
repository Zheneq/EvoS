using System;
using System.Threading;
using System.Threading.Tasks;
using log4net;
using Microsoft.Extensions.Hosting;

namespace CentralServer.Utils;

/// <summary>
/// Background work the host runs once when it starts and then once per period, until it stops. A run that throws is
/// logged and the next one happens on time, as with <see cref="PeriodicRunner"/> (which <c>FriendsTask</c> still
/// uses). Registered by <see cref="LobbyServices.AddLobbyBackgroundServices"/>.
/// </summary>
/// <param name="logRuns">Whether to log each run at debug level: not for one that runs every second</param>
public abstract class PeriodicService(TimeSpan period, TimeProvider time, bool logRuns = true) : BackgroundService
{
    private static readonly ILog log = LogManager.GetLogger(typeof(PeriodicService));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The first run must not hold up the host's start
        await Task.Yield();
        using PeriodicTimer timer = new(period, time);
        await RunLogged();
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunLogged();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>One run of the work. Tests call it directly.</summary>
    internal abstract Task RunOnceAsync();

    private async Task RunLogged()
    {
        string className = GetType().ToString();
        try
        {
            if (logRuns)
            {
                log.Debug($"Executing task {className}");
            }
            await RunOnceAsync();
        }
        catch (Exception ex)
        {
            log.Error($"Failed to execute {className}", ex);
        }
    }
}
