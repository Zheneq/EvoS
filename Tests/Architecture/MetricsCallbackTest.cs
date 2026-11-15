using System.Reflection;
using CentralServer;
using EvoS.Framework.DataAccess;
using Prometheus;

namespace Tests.Architecture;

/// <summary>
/// Nothing but <see cref="LobbyMetrics"/> calls <c>AddBeforeCollectCallback</c> (doc 12, section F): a callback
/// cannot be removed, so one registered by a class keeps every instance of it alive and collected, including
/// those tests build. A class with metrics to refresh before a scrape gets an <c>internal CollectMetrics()</c>,
/// which <see cref="LobbyMetrics.Register"/> calls on the container's instance.
/// </summary>
public class MetricsCallbackTest
{
    [Fact]
    public void OnlyLobbyMetricsAddsCollectCallbacks()
    {
        Assembly[] assemblies =
        [
            typeof(LobbyMetrics).Assembly,
            typeof(DB).Assembly,
            typeof(EvoS.DirectoryServer.DirectoryServer).Assembly,
        ];

        IEnumerable<string> callers = assemblies
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type.DeclaringType == null && AddsCollectCallback(type))
            .Select(type => type.FullName!);

        Ratchet.Check(callers, [typeof(LobbyMetrics).FullName!]);
    }

    [Fact]
    public void FindsCallsInLambdas()
    {
        Assert.True(AddsCollectCallback(typeof(Fixture)));
    }

    private static bool AddsCollectCallback(Type type)
    {
        return IlCalls.OfType(type).Any(member => member is MethodInfo { Name: "AddBeforeCollectCallback" });
    }

    private class Fixture
    {
        public Action Later() => () => Metrics.DefaultRegistry.AddBeforeCollectCallback(() => { });
    }
}
