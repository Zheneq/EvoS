using CentralServer.BridgeServer;
using CentralServer.LobbyServer.CustomGames;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit.Abstractions;
using CharacterManager = EvoS.DirectoryServer.Character.CharacterManager;

namespace Tests;

/// <summary>
/// Tests for the slots a custom game gives its draft (<c>IDraftHost.Roster</c>). The game is set up as its owner's
/// client does (<c>CustomGame.UpdateGameInfo</c>), with accounts in <c>DB.Get()</c> and the owner's group in the
/// global group registry, so each test uses accounts of its own.
/// Joined to [Collection("ClientNotifierSeam")]: the game notifies its players through the global notifier.
/// </summary>
[Collection("ClientNotifierSeam")]
public class CustomGameDraftTest(ITestOutputHelper output) : EvosTest(output)
{
    private static readonly TestLobby Lobby = new();

    // An account as the lobby makes them (data for every character)
    private static long MakeAccount()
    {
        long accountId = TestIds.Next();
        PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"draft{accountId}", 1500, 0, "elo");
        account.AccountComponent.LastCharacter = CharacterType.Archer;
        account.CharacterData = CharacterManager.GetPersistedCharacterData(accountId);
        DB.Get().AccountDao.CreateAccount(account);
        return accountId;
    }

    private static LobbyPlayerInfo Human(long accountId, Team team, CharacterType characterType) => new()
    {
        AccountId = accountId,
        TeamId = team,
        CharacterInfo = new LobbyCharacterInfo { CharacterType = characterType },
    };

    private static LobbyPlayerInfo Bot(Team team, CharacterType characterType) => new()
    {
        TeamId = team,
        Handle = $"Bot {characterType}",
        CharacterInfo = new LobbyCharacterInfo { CharacterType = characterType },
    };

    // The game lists its humans first (team A's, team B's, the spectator), then its bots: the draft takes team A's
    // slots, then team B's, and leaves the spectator out
    [Fact]
    public void Roster_TeamAThenTeamB_NoSpectators()
    {
        using ClientNotifierScope _ = new();
        long owner = MakeAccount();
        long teamB = MakeAccount();
        long spectator = MakeAccount();
        Lobby.Groups.CreateGroup(owner);
        CustomGame game = Lobby.GameFactory.CreateCustomGame(new FakeCustomGameHost(), owner, [owner], new LobbyGameConfig
        {
            TeamAPlayers = 2,
            TeamBPlayers = 2,
            Spectators = 1,
            SubTypes = [new GameSubType { Mods = [] }],
        }, TestSubTypeFiles.Catalog().Get(GameType.Custom));

        // As the client sends it: team A, team B, the spectators
        game.UpdateGameInfo(game.GameInfo, new LobbyTeamInfo
        {
            TeamPlayerInfo =
            [
                Human(owner, Team.TeamA, CharacterType.Archer),
                Bot(Team.TeamA, CharacterType.Rampart),
                Human(teamB, Team.TeamB, CharacterType.Scoundrel),
                Bot(Team.TeamB, CharacterType.NanoSmith),
                Human(spectator, Team.Spectator, CharacterType.Spark),
            ],
        });
        Assert.Equal([owner, teamB, spectator, 0, 0], game.TeamInfo.TeamPlayerInfo.Select(p => p.AccountId));

        IReadOnlyList<LobbyServerPlayerInfo> roster = ((IDraftHost)game).Roster;

        Assert.Equal(
            [(Team.TeamA, owner), (Team.TeamA, 0L), (Team.TeamB, teamB), (Team.TeamB, 0L)],
            roster.Select(p => (p.TeamId, p.AccountId)));
        Assert.Equal([1, 4, 2, 5], roster.Select(p => p.PlayerId));
    }
}
