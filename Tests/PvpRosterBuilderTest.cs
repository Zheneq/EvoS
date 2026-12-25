using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Character;
using CentralServer.LobbyServer.Matchmaking;
using CharacterManager = EvoS.DirectoryServer.Character.CharacterManager;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="PvpRosterBuilder"/>: the characters it gives a player and their proxies (asymmetric games), on one
/// team with no bots, and the slots of a match with both teams and bots. The players' accounts are in <c>DB.Get()</c>, so
/// each test uses accounts of its own.
/// </summary>
public class PvpRosterBuilderTest(ITestOutputHelper output) : EvosTest(output)
{
    private static readonly TestLobby Lobby = new();

    private readonly PvpRosterBuilder _builder = new(Lobby.Sessions, Lobby.Accounts, new Random(1));

    // An account as the lobby makes them (data for every character), logged in
    private static PersistedAccountData MakeAccount(CharacterType lastCharacter, params CharacterType[] lastRemote)
    {
        long accountId = TestIds.Next();
        PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"fill{accountId}", 1500, 0, "elo");
        account.AccountComponent.LastCharacter = lastCharacter;
        account.AccountComponent.LastRemoteCharacters = [..lastRemote];
        account.CharacterData = CharacterManager.GetPersistedCharacterData(accountId);
        DB.Get().AccountDao.CreateAccount(account);
        Lobby.LogIn(accountId);
        return account;
    }

    private static MatchPlayerData Player(PersistedAccountData account, List<CharacterType> selectedCharacters)
    {
        return MatchPlayerData.Of(account, "elo", 0, selectedCharacters);
    }

    // What the queue gives (Matchmaker.Team)
    private static MatchPlayerData QueuePlayer(PersistedAccountData account, int numControlledCharacters)
    {
        return Player(account, account.AccountComponent.GetLastCharacters(numControlledCharacters));
    }

    private static GameSubType SubType(int teamA, int teamB = 0, int botsB = 0, params GameSubType.SubTypeMods[] mods) => new()
    {
        LocalizedName = "Asymmetric@Test",
        Mods = [..mods],
        TeamAPlayers = teamA,
        TeamBPlayers = teamB,
        TeamBBots = botsB,
    };

    private List<CharacterType> Fill(MatchPlayerData player)
    {
        PvpRoster built = _builder.Build([player], [], SubType(player.NumControlledCharacters));
        Assert.Null(built.OfflinePlayer);
        return built.Roster.TeamPlayerInfo.Select(p => p.CharacterType).ToList();
    }

    private static PersistedAccountData LogOut(PersistedAccountData account)
    {
        Lobby.Sessions.KillSession(account.AccountId);
        return account;
    }

    [Fact]
    public void QueuePlayer_PlaysLastCharacters()
    {
        PersistedAccountData account = MakeAccount(CharacterType.Scoundrel, CharacterType.Archer, CharacterType.Cleric);

        List<CharacterType> characters = Fill(QueuePlayer(account, 3));

        Assert.Equal([CharacterType.Scoundrel, CharacterType.Archer, CharacterType.Cleric], characters);
    }

    // Asymmetric queue, remote characters not all chosen: the queue pads the list with PendingWillFill (see
    // AccountComponent.GetLastCharacters), and the missing one is picked, as for a bot
    [Fact]
    public void QueuePlayer_ShortRemoteList_MissingCharacterPicked()
    {
        PersistedAccountData account = MakeAccount(CharacterType.Scoundrel, CharacterType.Archer);
        MatchPlayerData player = QueuePlayer(account, 3);
        Assert.Equal(CharacterType.PendingWillFill, player.SelectedCharacters[2]);

        List<CharacterType> characters = Fill(player);

        Assert.Equal([CharacterType.Scoundrel, CharacterType.Archer], characters.Take(2));
        Assert.True(CharacterRules.IsPlayable(characters[2]), $"{characters[2]} is not playable");
        Assert.DoesNotContain(characters[2], characters.Take(2));
    }

    [Fact]
    public void QueuePlayer_NoRemoteCharacters_AllPicked()
    {
        PersistedAccountData account = MakeAccount(CharacterType.Scoundrel);

        List<CharacterType> characters = Fill(QueuePlayer(account, 3));

        Assert.Equal(CharacterType.Scoundrel, characters[0]);
        Assert.All(characters.Skip(1), c => Assert.True(CharacterRules.IsPlayable(c), $"{c} is not playable"));
    }

    // Will fill in the queue: the player's own character is the account's, as before (the game resolves it later)
    [Fact]
    public void QueuePlayer_WillFill_KeepsAccountCharacter()
    {
        PersistedAccountData account = MakeAccount(CharacterType.PendingWillFill);

        List<CharacterType> characters = Fill(QueuePlayer(account, 1));

        Assert.Equal([CharacterType.PendingWillFill], characters);
    }

    // A match started with fixed characters (a tournament event) plays exactly those
    [Fact]
    public void GivenCharacters_PlayedAsGiven()
    {
        PersistedAccountData account = MakeAccount(CharacterType.Scoundrel, CharacterType.Archer, CharacterType.Cleric);

        List<CharacterType> characters = Fill(Player(account,
            [CharacterType.Rampart, CharacterType.NanoSmith, CharacterType.Spark]));

        Assert.Equal([CharacterType.Rampart, CharacterType.NanoSmith, CharacterType.Spark], characters);
    }

    // Placeholders are not characters to play: the account's characters are used instead, as for a queue match
    [Theory]
    [InlineData(CharacterType.None)]
    [InlineData(CharacterType.PendingWillFill)]
    [InlineData(CharacterType.TestFreelancer1)]
    public void GivenPlaceholders_AccountCharactersUsed(CharacterType placeholder)
    {
        PersistedAccountData account = MakeAccount(CharacterType.Scoundrel, CharacterType.Archer);

        List<CharacterType> characters = Fill(Player(account, [placeholder, placeholder]));

        Assert.Equal([CharacterType.Scoundrel, CharacterType.Archer], characters);
    }

    // Slots are numbered through both teams. A proxy is the player's, a bot is nobody's and fills a missing role.
    [Fact]
    public void Build_BothTeams_PlayersProxiesAndBots()
    {
        PersistedAccountData multi = MakeAccount(CharacterType.Scoundrel, CharacterType.Archer);
        PersistedAccountData single = MakeAccount(CharacterType.Rampart);

        PvpRoster built = _builder.Build(
            [QueuePlayer(multi, 2)], [QueuePlayer(single, 1)], SubType(teamA: 2, teamB: 2, botsB: 1));

        List<LobbyServerPlayerInfo> slots = built.Roster.TeamPlayerInfo;
        Assert.Equal([1, 2, 3, 4], slots.Select(p => p.PlayerId));
        Assert.Equal([Team.TeamA, Team.TeamA, Team.TeamB, Team.TeamB], slots.Select(p => p.TeamId));
        Assert.Equal([multi.AccountId, multi.AccountId, single.AccountId, 0], slots.Select(p => p.AccountId));
        Assert.Equal([0, 1, 0, 0], slots.Select(p => p.ControllingPlayerId));
        Assert.Equal([2], slots[0].ProxyPlayerIds);
        Assert.Equal([false, false, false, true], slots.Select(p => p.IsNPCBot));
        Assert.Equal(CharacterRole.Support, CharacterConfigs.Characters[slots[3].CharacterType].CharacterRole);
    }

    // One player controls all the characters of their team
    [Fact]
    public void Build_ControlAllBots_BotsArePlayersProxies()
    {
        PersistedAccountData account = MakeAccount(CharacterType.Scoundrel);
        GameSubType subType = SubType(teamA: 4, mods: GameSubType.SubTypeMods.ControlAllBots);
        subType.TeamABots = 3;

        PvpRoster built = _builder.Build([QueuePlayer(account, 1)], [], subType);

        Assert.Equal(4, built.Roster.TeamPlayerInfo.Count);
        Assert.All(built.Roster.TeamPlayerInfo, slot => Assert.Equal(account.AccountId, slot.AccountId));
        Assert.All(built.Roster.TeamPlayerInfo.Skip(1), slot => Assert.Equal(1, slot.ControllingPlayerId));
    }

    [Fact]
    public void Build_PlayerOffline_NamedWithTheSlotsBeforeThem()
    {
        PersistedAccountData online = MakeAccount(CharacterType.Scoundrel);
        PersistedAccountData offline = LogOut(MakeAccount(CharacterType.Scoundrel));

        PvpRoster built = _builder.Build([QueuePlayer(online, 1)], [QueuePlayer(offline, 1)], SubType(1, 1));

        Assert.Equal(offline.AccountId, built.OfflinePlayer.AccountId);
        Assert.Equal([online.AccountId], built.Roster.TeamPlayerInfo.Select(p => p.AccountId));
    }
}
