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
/// Tests for the characters <c>Game.FillTeam</c> gives a player and the characters they control besides their own
/// (asymmetric games), on one team with no bots. The players log in to the process-wide session registry, which
/// <c>FillTeam</c> reads, and their accounts are in <c>DB.Get()</c>, so each test uses accounts of its own.
/// Joined to [Collection("ClientNotifierSeam")] because session state is process-global.
/// </summary>
[Collection("ClientNotifierSeam")]
public class FillTeamTest(ITestOutputHelper output) : EvosTest(output)
{
    private static readonly TestLobby Lobby = new();

    private sealed class FillingGame : PvpGame
    {
        public FillingGame(int teamSize) : base(null)
        {
            GameSubType = new GameSubType
            {
                LocalizedName = "Asymmetric@Test",
                Mods = [],
                TeamAPlayers = teamSize,
            };
        }

        public void Fill(MatchPlayerData player) => Assert.True(FillTeam([player], Team.TeamA, GameSubType));

        public List<CharacterType> Characters => TeamInfo.TeamPlayerInfo.Select(p => p.CharacterType).ToList();
    }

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
        return new MatchPlayerData(account.AccountId, account.Handle, "elo", account.ExperienceComponent.EloValues, 0,
            selectedCharacters, []);
    }

    // What the queue gives (Matchmaker.Team)
    private static MatchPlayerData QueuePlayer(PersistedAccountData account, int numControlledCharacters)
    {
        return Player(account, account.AccountComponent.GetLastCharacters(numControlledCharacters));
    }

    private static List<CharacterType> Fill(MatchPlayerData player)
    {
        FillingGame game = new(player.NumControlledCharacters);
        game.Fill(player);
        return game.Characters;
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
}
