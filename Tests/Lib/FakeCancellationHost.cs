using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Network.Static;

namespace Tests.Lib;

/// <summary>
/// Hand-rolled fake for <see cref="ICancellationHost"/>: the match's state and steps (<see cref="FakeMatchFacts"/>), and
/// its players, connected through <see cref="Sessions"/>. The steps of its own: "friends", which can fail, and "end".
/// </summary>
public class FakeCancellationHost : FakeMatchFacts, ICancellationHost
{
    private readonly List<IClientConnection> _playing = [];

    public FakeSessionRegistry Sessions { get; } = new();

    public bool ServerConnected { get; set; } = true;

    // A connected player in the game's team A
    public RecordingClientConnection AddPlayer(long accountId)
    {
        RecordingClientConnection conn = new() { AccountId = accountId };
        Sessions.Attach(conn);
        _playing.Add(conn);
        TeamInfo.TeamPlayerInfo.Add(new LobbyServerPlayerInfo
        {
            AccountId = accountId,
            Handle = $"Player#{accountId}",
            TeamId = Team.TeamA,
        });
        return conn;
    }

    // As when the player leaves the game for another
    public void Leave(IClientConnection client) => _playing.Remove(client);

    public bool IsServerConnected() => ServerConnected;

    public List<IClientConnection> GetClients() =>
        TeamInfo.TeamPlayerInfo.Select(player => Sessions.GetClientConnection(player.AccountId)!).ToList();

    public bool IsPlaying(IClientConnection client) => _playing.Contains(client);

    public bool TakeOut(IClientConnection client) => _playing.Remove(client);

    public void UpdateFriendStatuses() => Take("friends");

    public void EndCancelled() => Step("end");
}
