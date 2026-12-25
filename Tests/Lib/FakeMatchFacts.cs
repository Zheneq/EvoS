using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.Static;

namespace Tests.Lib;

/// <summary>
/// The state of a match to set, for the fake hosts of a game's parts, which record the steps the part under test took,
/// in order (<see cref="Steps"/>). A message sent to a player is a step named after its type, and a test's other fakes
/// add their own steps (<see cref="Step"/>, <see cref="Take"/>). Steps can be taken on another thread: the end of the
/// game carries on after its waits there.
/// </summary>
public abstract class FakeMatchFacts : IMatchFacts
{
    private readonly Lock _lock = new();
    private readonly List<string> _steps = [];

    public LobbyGameInfo? GameInfo { get; set; } = TestGames.PvpGameInfo(GameStatus.Started);
    public string? ProcessCode => GameInfo?.GameServerProcessCode;
    public GameStatus GameStatus => GameInfo?.GameStatus ?? GameStatus.None;
    public bool IsDraft { get; set; }
    public bool MatchStarted { get; set; }
    public bool HasResult { get; set; }
    public bool EndedNaturally { get; set; }
    public bool SkipQueuePenalties { get; set; }
    public DateTime StopTime { get; set; }
    public LobbyServerTeamInfo TeamInfo { get; } = new() { TeamPlayerInfo = [] };
    public Dictionary<long, DateTime> QueueEntryTimes { get; } = [];
    IReadOnlyDictionary<long, DateTime> IMatchFacts.QueueEntryTimes => QueueEntryTimes;
    public LeaverPenalties LeaverPenalties { get; } = new();

    public LobbyServerPlayerInfo? GetPlayerInfo(long accountId) =>
        TeamInfo.TeamPlayerInfo.Find(player => player.AccountId == accountId);

    public IEnumerable<LobbyServerPlayerInfo> GetHumanPlayerInfos() => TeamInfo.TeamPlayerInfo;

    // Thrown where the step of that name is taken (Take), after it is recorded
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

    public void Take(string step)
    {
        Step(step);
        if (Failures.TryGetValue(step, out Exception? failure))
        {
            throw failure;
        }
    }
}
