using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Microsoft.Extensions.DependencyInjection;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests.Scenarios;

/// <summary>A PvP match from the queue to its end, as the players' clients and the game server see it.</summary>
public class PvpMatchScenarios(ITestOutputHelper output) : EvosTest(output)
{
    [Fact]
    public async Task TwoPlayersQueue_PlayAMatch_AndItsResultIsStored()
    {
        await using ScenarioLobby lobby = await ScenarioLobby.Start();
        ScenarioGameServer server = await lobby.StartGameServer();
        ScenarioPlayer first = await lobby.LogInNewPlayer();
        ScenarioPlayer second = await lobby.LogInNewPlayer();

        Assert.True((await first.JoinQueue(GameType.PvP)).Success);
        await lobby.RunMatchmaking();
        Assert.Empty(first.Received<GameAssignmentNotification>());
        Assert.True((await second.JoinQueue(GameType.PvP)).Success);
        await lobby.RunMatchmaking();

        GameAssignmentNotification assignment = await first.ExpectAssignment();
        Assert.Equal(server.ProcessCode, assignment.GameInfo.GameServerProcessCode);
        await second.ExpectAssignment();
        await first.ExpectGame(GameStatus.LoadoutSelecting);
        await second.ExpectGame(GameStatus.LoadoutSelecting);

        LaunchGameRequest launch = await lobby.PassTimeUntil(server.ExpectLaunch());
        Assert.Equal(
            new HashSet<long> { first.AccountId, second.AccountId },
            launch.TeamInfo.TeamPlayerInfo.Select(player => player.AccountId).ToHashSet());
        Assert.Equal(ScenarioLobby.Map, launch.GameInfo.GameConfig.Map);
        await first.ExpectGame(GameStatus.Launched);
        await second.ExpectGame(GameStatus.Launched);

        await server.StartMatch();
        await server.EndMatch(GameResult.TeamAWon);

        await lobby.PassTimeUntil(first.Expect<MatchResultsNotification>());
        await second.Expect<MatchResultsNotification>();
        await lobby.PassTimeUntil(server.Expect<ShutdownGameRequest>());
        await first.ExpectGame(GameStatus.Stopped);
        await second.ExpectGame(GameStatus.Stopped);

        long winner = launch.TeamInfo.TeamPlayerInfo.Single(player => player.TeamId == Team.TeamA).AccountId;
        long loser = launch.TeamInfo.TeamPlayerInfo.Single(player => player.TeamId == Team.TeamB).AccountId;
        Assert.True(Elo(winner) > Elo(loser));
        foreach (long accountId in new[] { winner, loser })
        {
            MatchComponent match = Assert.Single(lobby.History.Find(accountId)).MatchComponent;
            Assert.Equal(accountId == winner ? PlayerGameResult.Win : PlayerGameResult.Lose, match.Result);
            Assert.Equal(ScenarioLobby.PvpSubType, match.SubTypeLocTag);
        }

        // Back in the lobby, they can go again
        Assert.True((await first.JoinQueue(GameType.PvP)).Success);
        Assert.True((await second.JoinQueue(GameType.PvP)).Success);

        float Elo(long accountId) => lobby.GetElo(accountId, GameType.PvP, ScenarioLobby.PvpSubType);
    }

    [Fact]
    public async Task PlayerLeavesCharacterSelect_TheMatchIsCancelled_AndOnlyTheyCannotQueueAgain()
    {
        await using ScenarioLobby lobby = await ScenarioLobby.Start();
        ScenarioGameServer server = await lobby.StartGameServer();
        (ScenarioPlayer player, ScenarioPlayer dodger) = await lobby.MakeMatch();
        DateTimeOffset matched = lobby.Clock.GetUtcNow();
        lobby.Clock.Advance(TimeSpan.FromSeconds(5));

        await dodger.Drop();

        await player.ExpectUnassignment();
        await server.Expect<ShutdownGameRequest>();
        Assert.Empty(server.Received<LaunchGameRequest>());

        dodger = await lobby.LogIn(dodger.AccountId);
        JoinMatchmakingQueueResponse refused = await dodger.JoinQueue(GameType.PvP);
        Assert.False(refused.Success);
        Assert.NotNull(refused.LocalizedFailure);

        // The other player is as far in the queue as before the match
        Assert.True((await player.JoinQueue(GameType.PvP)).Success);
        MatchmakingQueue queue = lobby.Services.GetRequiredService<IMatchmakingManager>().GetQueue(GameType.PvP);
        Assert.True(queue.GetQueueTime(Assert.Single(queue.GetRawQueuedGroups()), out DateTime queueTime));
        Assert.Equal(matched.UtcDateTime, queueTime);
        Assert.Empty(lobby.History.Find(player.AccountId));
    }

    [Fact]
    public async Task PlayerLosesConnection_ComesBackToTheMatch_AndFinishesIt()
    {
        await using ScenarioLobby lobby = await ScenarioLobby.Start();
        ScenarioGameServer server = await lobby.StartGameServer();
        (ScenarioPlayer player, ScenarioPlayer lost, LaunchGameRequest launch) = await lobby.StartMatch(server);

        await lost.Drop();
        await server.ReportDisconnected(lost.AccountId);

        ScenarioPlayer back = await lobby.LogIn(lost.AccountId);
        LobbyGameInfo previous = (await back.Request<PreviousGameInfoResponse>(new PreviousGameInfoRequest()))
            .PreviousGameInfo;
        Assert.Equal(launch.GameInfo.GameServerProcessCode, previous.GameServerProcessCode);

        RejoinGameResponse rejoined = await back.Request<RejoinGameResponse>(
            new RejoinGameRequest { PreviousGameInfo = previous, Accept = true });
        Assert.True(rejoined.Success);
        Assert.True((await back.ExpectAssignment()).Reconnection);
        ReconnectPlayerRequest reconnect = await server.Expect<ReconnectPlayerRequest>();
        Assert.Equal(back.AccountId, reconnect.AccountId);

        await server.EndMatch(GameResult.TeamBWon);
        await lobby.PassTimeUntil(back.Expect<MatchResultsNotification>());
        await player.Expect<MatchResultsNotification>();
        Assert.Single(lobby.History.Find(back.AccountId));
    }

    [Fact]
    public async Task GameServerIsLost_TheMatchEndsWithNoResult()
    {
        await using ScenarioLobby lobby = await ScenarioLobby.Start();
        ScenarioGameServer server = await lobby.StartGameServer();
        (ScenarioPlayer first, ScenarioPlayer second, _) = await lobby.StartMatch(server);

        await server.Drop();

        await lobby.PassTimeUntil(first.ExpectGame(GameStatus.Stopped));
        await second.ExpectGame(GameStatus.Stopped);
        await ScenarioLobby.Until(() => lobby.Games.GetGameWithPlayer(first.AccountId) is null, "the game is over");
        Assert.Empty(lobby.History.Find(first.AccountId));
        Assert.True((await first.JoinQueue(GameType.PvP)).Success);
    }

    [Fact]
    public async Task GameServerNotApproved_GetsNoGames()
    {
        await using ScenarioLobby lobby = await ScenarioLobby.Start();
        ScenarioGameServer server = await lobby.ConnectGameServer();
        ScenarioPlayer first = await lobby.LogInNewPlayer();
        ScenarioPlayer second = await lobby.LogInNewPlayer();
        Assert.True((await first.JoinQueue(GameType.PvP)).Success);
        Assert.True((await second.JoinQueue(GameType.PvP)).Success);

        await lobby.RunMatchmaking();
        Assert.Empty(first.Received<GameAssignmentNotification>());

        await lobby.ApproveKey(server);
        await server.Expect<RegisterGameServerResponse>();
        await lobby.RunMatchmaking();
        Assert.Equal(server.ProcessCode, (await first.ExpectAssignment()).GameInfo.GameServerProcessCode);
    }
}
