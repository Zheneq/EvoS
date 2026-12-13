using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.Network.Static;

namespace Tests.Lib;

/// <summary>
/// A host for a matchmaking queue a test builds only for its sub types: it never starts a game. IQueueHost is
/// internal, which Moq cannot proxy.
/// </summary>
internal sealed class IdleQueueHost : IQueueHost
{
    public bool Enabled => false;

    public Task StartGameAsync(List<MatchPlayerData> teamA, List<MatchPlayerData> teamB, GameType gameType,
        List<GameSubType> gameSubTypes, SubTypeSnapshot subTypeSnapshot, int subTypeIndex,
        Dictionary<long, DateTime> queueEntryTimes) =>
        throw new InvalidOperationException("The queue does not start games in these tests");

    public bool IsBlockedFromMatch(long accountId, GameType gameType) => false;

    public void UpdateSelectedSubTypes(GroupInfo groupInfo, bool resetReadyStateIfUpdated = true)
    {
    }

    public void OnGroupLeftQueue(long groupId)
    {
    }
}
