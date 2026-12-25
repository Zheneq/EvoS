using CentralServer.BridgeServer;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.Gamemode;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit.Abstractions;
using static Tests.Lib.TestSubTypeFiles;
using CharacterManager = EvoS.DirectoryServer.Character.CharacterManager;

namespace Tests;

/// <summary>
/// Tests for what a game takes from the sub types its match was made with (<see cref="Game.SubTypeSnapshot"/>): the
/// draft's bans. A catalog over <see cref="FakeConfigFiles"/>. A custom game's owner has an account in
/// <c>DB.Get()</c> and a group in the global group registry, so each test uses accounts of its own.
/// Joined to [Collection("ClientNotifierSeam")]: a custom game notifies its players through the global notifier.
/// </summary>
[Collection("ClientNotifierSeam")]
public class GameSubTypeSnapshotTest(ITestOutputHelper output) : EvosTest(output)
{
    private const string Draft = "Draft@Test";

    private static readonly TestLobby Lobby = new();

    // As the queue or a match event starts it
    private sealed class StartedGame : TestPvpGame
    {
        public StartedGame(SubTypeSnapshot subTypes, string subType)
        {
            SubTypeSnapshot = subTypes;
            GameSubType = subTypes.SubTypes.Single(st => st.LocalizedName == subType).Clone();
        }
    }

    // An account as the lobby makes them (data for every character)
    private static long MakeAccount()
    {
        long accountId = TestIds.Next();
        PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"snapshot{accountId}", 1500, 0, "elo");
        account.AccountComponent.LastCharacter = CharacterType.Archer;
        account.CharacterData = CharacterManager.GetPersistedCharacterData(accountId);
        DB.Get().AccountDao.CreateAccount(account);
        return accountId;
    }

    // Created by its owner, with the sub type of that name, as the owner's client sends it: without bans, which the
    // client does not have
    private static CustomGame NewCustomGame(SubTypeSnapshot customSubTypes, string subType)
    {
        long owner = MakeAccount();
        Lobby.Groups.CreateGroup(owner);
        return Lobby.GameFactory.CreateCustomGame(new FakeCustomGameHost(), owner, [owner], new LobbyGameConfig
        {
            TeamAPlayers = 1,
            TeamBPlayers = 1,
            SubTypes = [new GameSubType { LocalizedName = subType, Mods = [] }],
        }, customSubTypes);
    }

    // Its own snapshot's, however the catalog has changed since its match was made
    [Fact]
    public void HasBans_FromItsSnapshot()
    {
        FakeConfigFiles files = Minimal().With(DeathMatch, SubTypes(SubType(Draft, bans: true)));
        SubTypeCatalog catalog = new(files);
        IDraftHost game = new StartedGame(catalog.Get(GameType.PvP), Draft);

        files.Write(DeathMatch, SubTypes(SubType(Draft, bans: false)));

        Assert.True(game.HasBans);
        Assert.False(((IDraftHost)new StartedGame(catalog.Get(GameType.PvP), Draft)).HasBans);
    }

    // The catalog's custom sub type of the name the client sent, as the catalog had it when the game was created
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HasBans_CustomGame_TheCustomSubTypeOfItsName(bool bans)
    {
        using ClientNotifierScope _ = new();
        FakeConfigFiles files = Minimal().With(Custom, SubTypes(SubType(Draft, bans: bans)));
        SubTypeCatalog catalog = new(files);
        IDraftHost game = NewCustomGame(catalog.Get(GameType.Custom), Draft);

        files.Write(Custom, SubTypes(SubType(Draft, bans: !bans)));

        Assert.Equal(bans, game.HasBans);
    }

    // A sub type the catalog does not have (an old client's, or one removed since) has no bans
    [Fact]
    public void HasBans_CustomGameOfAnUnknownSubType_None()
    {
        using ClientNotifierScope _ = new();
        SubTypeCatalog catalog = new(Minimal().With(Custom, SubTypes(SubType(Draft, bans: true))));

        IDraftHost game = NewCustomGame(catalog.Get(GameType.Custom), "Unknown@Test");

        Assert.False(game.HasBans);
    }
}
