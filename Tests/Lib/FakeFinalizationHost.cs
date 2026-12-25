using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Network.Static;

namespace Tests.Lib;

/// <summary>
/// Hand-rolled fake for <see cref="IFinalizationHost"/>: the match's state and steps (<see cref="FakeMatchFacts"/>) and
/// the players' connections. The steps of its own that can fail: "game info".
/// </summary>
public class FakeFinalizationHost : FakeMatchFacts, IFinalizationHost
{
    public bool SkipEloUpdate { get; set; }
    public List<MatchPlayerData> Players { get; } = [];
    IEnumerable<MatchPlayerData> IFinalizationHost.Players => Players;

    public string ServerName { get; set; } = "Fake server";
    public string ServerAddress { get; set; } = "ws://fake:6061";
    public string ServerBuildVersion { get; set; } = "fake";

    public LobbyGameSummary? GameSummary { get; set; }

    public List<RecordingClientConnection> Clients { get; } = [];

    // Runs where the game raises OnGameFinished, after the step is recorded
    public Action? OnGameFinished { get; set; }

    // A player in the game, whose messages are steps
    public RecordingClientConnection AddClient(long accountId)
    {
        RecordingClientConnection conn = new() { AccountId = accountId };
        conn.OnSend = message => Step(message.GetType().Name);
        Clients.Add(conn);
        return conn;
    }

    public List<IClientConnection> GetClients() => [.. Clients];

    public void RaiseGameFinished()
    {
        Step("event");
        OnGameFinished?.Invoke();
    }

    public void SendGameInfoNotifications() => Take("game info");

    public void Terminate() => Step("terminate");
}
