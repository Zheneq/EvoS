using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests.Scenarios;

/// <summary>Games other than PvP matches: a group against bots, practice, a custom game.</summary>
public class OtherGameScenarios(ITestOutputHelper output) : EvosTest(output)
{
    [Fact]
    public async Task TwoPlayersGroupUp_AndPlayAgainstBots()
    {
        await using ScenarioLobby lobby = await ScenarioLobby.Start();
        ScenarioGameServer server = await lobby.StartGameServer();
        ScenarioPlayer leader = await lobby.LogInNewPlayer();
        ScenarioPlayer friend = await lobby.LogInNewPlayer();

        Assert.True((await leader.Request<GroupInviteResponse>(
            new GroupInviteRequest { FriendHandle = friend.UserName })).Success);
        GroupConfirmationRequest invite = await friend.Expect<GroupConfirmationRequest>();
        await friend.Send(new GroupConfirmationResponse
        {
            GroupId = invite.GroupId,
            Acceptance = GroupInviteResponseType.PlayerAccepted,
            ConfirmationNumber = invite.ConfirmationNumber,
            JoinerAccountId = invite.JoinerAccountId,
        });
        await leader.Expect<GroupUpdateNotification>(group => group.Members.Count == 2);
        await friend.Expect<GroupUpdateNotification>(group => group.Members.Count == 2);

        Assert.False((await friend.JoinQueue(GameType.Coop)).Success);
        Assert.True((await leader.JoinQueue(GameType.Coop)).Success);
        await lobby.RunMatchmaking();
        await leader.ExpectAssignment();
        await friend.ExpectAssignment();

        LaunchGameRequest launch = await lobby.PassTimeUntil(server.ExpectLaunch());
        Assert.Equal(
            new HashSet<long> { leader.AccountId, friend.AccountId },
            launch.TeamInfo.TeamPlayerInfo
                .Where(player => player.TeamId == Team.TeamA)
                .Select(player => player.AccountId)
                .ToHashSet());
        Assert.Equal(2, launch.TeamInfo.TeamPlayerInfo.Count(player => player.TeamId == Team.TeamB && player.IsNPCBot));

        await server.StartMatch();
        await server.EndMatch(GameResult.TeamAWon);
        await lobby.PassTimeUntil(leader.ExpectGame(GameStatus.Stopped));
        await friend.ExpectGame(GameStatus.Stopped);
        Assert.Single(lobby.History.Find(friend.AccountId));
    }

    [Fact]
    public async Task PlayerPractices_AndLeaves()
    {
        await using ScenarioLobby lobby = await ScenarioLobby.Start();
        ScenarioGameServer server = await lobby.StartGameServer();
        ScenarioPlayer player = await lobby.LogInNewPlayer();

        CreateGameResponse created = await player.Request<CreateGameResponse>(
            new CreateGameRequest { GameConfig = new LobbyGameConfig { GameType = GameType.Practice } });
        Assert.True(created.Success);
        LaunchGameRequest launch = await lobby.PassTimeUntil(server.ExpectLaunch());
        Assert.Equal(player.AccountId, launch.TeamInfo.TeamPlayerInfo.Single(slot => !slot.IsNPCBot).AccountId);
        await server.StartMatch();

        await player.Request<LeaveGameResponse>(new LeaveGameRequest());
        DisconnectPlayerRequest disconnect = await server.Expect<DisconnectPlayerRequest>();
        Assert.Equal(player.AccountId, disconnect.PlayerInfo.AccountId);

        // Only PvP is penalized
        Assert.True((await player.JoinQueue(GameType.PvP)).Success);
    }

    [Fact]
    public async Task PlayerHostsACustomGame_AnotherFindsItInTheList_AndTheyPlay()
    {
        await using ScenarioLobby lobby = await ScenarioLobby.Start();
        ScenarioGameServer server = await lobby.StartGameServer();
        ScenarioPlayer host = await lobby.LogInNewPlayer();
        ScenarioPlayer guest = await lobby.LogInNewPlayer();

        CreateGameResponse created = await host.Request<CreateGameResponse>(new CreateGameRequest
        {
            GameConfig = new LobbyGameConfig
            {
                GameType = GameType.Custom,
                Map = ScenarioLobby.Map,
                RoomName = "Duel",
                TeamAPlayers = 1,
                TeamBPlayers = 1,
                InstanceSubTypeBit = 1,
                SubTypes = host.Ready.ServerQueueConfiguration.GameTypeAvailabilies[GameType.Custom].SubTypes,
            },
        });
        Assert.True(created.Success);

        await guest.Send(new SubscribeToCustomGamesRequest());
        LobbyGameInfo listed = Assert.Single((await guest.Expect<LobbyCustomGamesNotification>()).CustomGameInfos);
        Assert.Equal("Duel", listed.GameConfig.RoomName);
        Assert.True((await guest.Request<JoinGameResponse>(
            new JoinGameRequest { GameServerProcessCode = listed.GameServerProcessCode })).Success);
        await host.Expect<GameInfoNotification>(game => game.TeamInfo.TeamPlayerInfo.Count == 2);

        await guest.ReadyUp(listed.GameServerProcessCode);
        await host.ReadyUp(listed.GameServerProcessCode);

        LaunchGameRequest launch = await lobby.PassTimeUntil(server.ExpectLaunch());
        Assert.Equal(2, launch.TeamInfo.TeamPlayerInfo.Count);
        await server.StartMatch();
        await server.EndMatch(GameResult.TeamBWon);
        await lobby.PassTimeUntil(host.ExpectGame(GameStatus.Stopped));
        await guest.ExpectGame(GameStatus.Stopped);

        Assert.Equal(GameType.Custom, Assert.Single(lobby.History.Find(guest.AccountId)).MatchComponent.GameType);
        // Leaves no trace in the PvP rating
        Assert.Equal(
            lobby.GetElo(host.AccountId, GameType.PvP, ScenarioLobby.PvpSubType),
            lobby.GetElo(guest.AccountId, GameType.PvP, ScenarioLobby.PvpSubType));
    }
}
