using CentralServer.LobbyServer.Gamemode;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Network.Static;

namespace Tests.Lib;

/// <summary>
/// Hand-rolled fake for <see cref="IFinalizationHost"/>: game state to set, the players' connections, and the steps the
/// end of the game took, in order (<see cref="Steps"/>). A message sent to a player is a step named after its type, and
/// a test's other fakes add their own steps (<see cref="Step"/>). Steps can be taken on another thread: the end of the
/// game carries on after its waits there.
/// </summary>
public class FakeFinalizationHost : IFinalizationHost
{
    private readonly Lock _lock = new();
    private readonly List<string> _steps = [];

    public LobbyGameInfo? GameInfo { get; set; } = TestGames.PvpGameInfo(GameStatus.Started);
    public GameSubType GameSubType { get; set; } = new() { LocalizedName = "Deathmatch@SubTypes" };
    public string? ProcessCode => GameInfo?.GameServerProcessCode;
    public bool SkipEloUpdate { get; set; }
    public List<MatchPlayerData> Players { get; } = [];
    IEnumerable<MatchPlayerData> IFinalizationHost.Players => Players;
    public SubTypeSnapshot? SubTypeSnapshot { get; set; }

    public string ServerName { get; set; } = "Fake server";
    public string ServerAddress { get; set; } = "ws://fake:6061";
    public string ServerBuildVersion { get; set; } = "fake";

    public LobbyGameSummary? GameSummary { get; set; }
    public DateTime StopTime { get; set; }

    public List<RecordingClientConnection> Clients { get; } = [];
    public List<LobbyServerPlayerInfo> HumanPlayers { get; } = [];

    // Runs where the game raises OnGameFinished, after the step is recorded
    public Action? OnGameFinished { get; set; }

    // Thrown where the game takes the step of that name ("queue priority", "pardon", "game info"), after the step is
    // recorded
    public Dictionary<string, Exception> Failures { get; } = [];

    public List<string> Steps
    {
        get
        {
            lock (_lock)
            {
                return [.. _steps];
            }
        }
    }

    public void Step(string step)
    {
        lock (_lock)
        {
            _steps.Add(step);
        }
    }

    // A player in the game, whose messages are steps
    public RecordingClientConnection AddClient(long accountId)
    {
        RecordingClientConnection conn = new() { AccountId = accountId };
        conn.OnSend = message => Step(message.GetType().Name);
        Clients.Add(conn);
        return conn;
    }

    public List<IClientConnection> GetClients() => [.. Clients];

    public IEnumerable<LobbyServerPlayerInfo> GetHumanPlayerInfos() => HumanPlayers;

    public void RaiseGameFinished()
    {
        Step("event");
        OnGameFinished?.Invoke();
    }

    public void SendGameInfoNotifications() => Take("game info");

    public void Terminate() => Step("terminate");

    public void GrantQueuePriorityToInnocents() => Take("queue priority");

    public void PardonQueuePenalties() => Take("pardon");

    private void Take(string step)
    {
        Step(step);
        if (Failures.TryGetValue(step, out Exception? failure))
        {
            throw failure;
        }
    }
}
