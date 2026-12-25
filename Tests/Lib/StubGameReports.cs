using System.Collections.Concurrent;
using CentralServer.BridgeServer;
using EvoS.Framework.Network.Static;

namespace Tests.Lib;

/// <summary>
/// Stands in for the reports on a game (<see cref="GameReports"/>: Trust War, stats, Discord): records each start and
/// what it was asked to send, and returns what a test sets.
/// </summary>
public sealed class StubGameReports : IGameReports
{
    private readonly ConcurrentQueue<bool> _sendStats = new();
    private readonly ConcurrentQueue<string> _dodges = new();

    public List<string> Dodges => [.. _dodges];

    // Called for what SendAsync returns; a completed task unless a test sets another, or throws
    public Func<Task> Result { get; set; } = () => Task.CompletedTask;

    // Runs on each start, before Result
    public Action? OnSend { get; set; }

    // For each start, whether the game was to go to the stats API
    public List<bool> SendStats => [.. _sendStats];

    public Task SendAsync(IFinalizationHost game, LobbyGameSummary summary, bool sendStats)
    {
        _sendStats.Enqueue(sendStats);
        OnSend?.Invoke();
        return Result();
    }

    public void ReportDodge(string message) => _dodges.Enqueue(message);
}
