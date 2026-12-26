using CentralServer.Utils;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>Tests for <see cref="PeriodicService"/>, on a counting service with a fake clock.</summary>
public class PeriodicServiceTest(ITestOutputHelper output) : EvosTest(output)
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly FakeTimeProvider _time = new();

    [Fact]
    public async Task RunsOnStartThenOncePerPeriod_UntilStopped()
    {
        CountingService service = new(_time);

        await service.StartAsync(CancellationToken.None);
        Assert.True(service.Ran.Wait(Timeout));

        _time.Advance(Period);
        Assert.True(service.Ran.Wait(Timeout));
        Assert.Equal(2, service.Runs);

        await service.StopAsync(CancellationToken.None);
        _time.Advance(Period);
        Assert.False(service.Ran.Wait(TimeSpan.FromMilliseconds(100)));
        Assert.Equal(2, service.Runs);
        Assert.True(service.ExecuteTask!.IsCompleted);
    }

    [Fact]
    public async Task KeepsRunningAfterARunThrows()
    {
        CountingService service = new(_time) { ThrowOnRun = 1 };

        using (LogCapture logs = new())
        {
            await service.StartAsync(CancellationToken.None);
            Assert.True(service.Ran.Wait(Timeout));

            // The second run starts after the first one's error was logged
            _time.Advance(Period);
            Assert.True(service.Ran.Wait(Timeout));
            Assert.Equal(2, service.Runs);
            Assert.Contains(logs.Errors(), e => e.RenderedMessage!.Contains(nameof(CountingService)));
        }

        await service.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LogsEachRun_UnlessToldNot(bool logRuns)
    {
        CountingService service = new(_time, logRuns);
        using LogCapture logs = new();

        await service.StartAsync(CancellationToken.None);
        Assert.True(service.Ran.Wait(Timeout));
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(logRuns, logs.Mentioning(typeof(CountingService).ToString()).Count > 0);
    }

    private sealed class CountingService(TimeProvider time, bool logRuns = true)
        : PeriodicService(Period, time, logRuns)
    {
        public readonly SemaphoreSlim Ran = new(0);
        public int ThrowOnRun { get; init; }
        public int Runs { get; private set; }

        internal override Task RunOnceAsync()
        {
            Runs++;
            Ran.Release();
            return Runs == ThrowOnRun ? throw new InvalidOperationException("run failed") : Task.CompletedTask;
        }
    }
}
