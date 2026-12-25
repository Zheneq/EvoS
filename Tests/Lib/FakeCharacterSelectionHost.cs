using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.Static;

namespace Tests.Lib;

/// <summary>
/// Hand-rolled fake for <see cref="ICharacterSelectionHost"/>: slots to add, and a record of the game infos sent. Whatever
/// is sent, to a player directly too, must be sent without the slot lock.
/// </summary>
public class FakeCharacterSelectionHost : ICharacterSelectionHost
{
    public Lock SlotLock { get; } = new();
    public LobbyGameInfo GameInfo { get; } = TestGames.PvpGameInfo(GameStatus.FreelancerSelecting);
    public LobbyServerTeamInfo TeamInfo { get; } = new() { TeamPlayerInfo = [] };
    public FakeSessionRegistry Sessions { get; } = new();

    public int GameInfoToAll { get; private set; }
    public List<long> GameInfoTo { get; } = [];

    // A connected player's slot
    public LobbyServerPlayerInfo AddPlayer(
        long accountId, Team team, CharacterType characterType, ReadyState readyState = ReadyState.Ready)
    {
        RecordingClientConnection conn = new() { AccountId = accountId, OnSend = _ => CheckSending() };
        Sessions.Attach(conn);
        return AddSlot(accountId, team, characterType, readyState);
    }

    public LobbyServerPlayerInfo AddSlot(
        long accountId, Team team, CharacterType characterType, ReadyState readyState = ReadyState.Ready)
    {
        LobbyServerPlayerInfo slot = new()
        {
            AccountId = accountId,
            PlayerId = TeamInfo.TeamPlayerInfo.Count + 1,
            Handle = $"Player#{accountId}",
            GameAccountType = accountId == 0 ? PlayerGameAccountType.None : PlayerGameAccountType.Human,
            TeamId = team,
            CharacterInfo = new LobbyCharacterInfo { CharacterType = characterType },
            ReadyState = readyState,
        };
        TeamInfo.TeamPlayerInfo.Add(slot);
        return slot;
    }

    public LobbyServerPlayerInfo? GetPlayerInfo(long accountId) =>
        TeamInfo.TeamPlayerInfo.Find(p => p.AccountId == accountId && !p.IsRemoteControlled);

    public LobbyServerPlayerInfo? GetPlayerById(int playerId) =>
        TeamInfo.TeamPlayerInfo.Find(p => p.PlayerId == playerId);

    public void SendGameInfoNotifications()
    {
        CheckSending();
        GameInfoToAll++;
    }

    public void SendGameInfo(IClientConnection client)
    {
        CheckSending();
        GameInfoTo.Add(client.AccountId);
    }

    public void CheckSending() => Assert.False(SlotLock.IsHeldByCurrentThread, "Sent under the slot lock");
}
