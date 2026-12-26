using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Character;
using CentralServer.LobbyServer.CustomGames;
using CharacterManager = EvoS.DirectoryServer.Character.CharacterManager;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for what is done about characters that two players of a team have or nobody can play, in a matchmade game
/// (<see cref="CharacterSelection"/>) and in a custom one (<see cref="CustomGameSelection"/>), over a
/// <see cref="FakeCharacterSelectionHost"/>, which checks that nothing is sent under the slot lock. What a player may
/// change and when is in <see cref="CharacterSelectionTest"/>. Also the characters a draft gives a real game.
/// </summary>
public class CharacterSwitchTest(ITestOutputHelper output) : EvosTest(output)
{
    private const long A = 1;
    private const long B = 2;
    private const long C = 3;
    private const long Owner = A;

    private readonly FakeCharacterSelectionHost _game = new();
    private readonly RecordingClientNotifier _notifier = new();
    private readonly AccountDao _accounts = DB.CreateInMemory().AccountDao;

    private CharacterSelection Selection() => new(_game, _game.Sessions, _notifier, _accounts, new Random(1));

    private CustomGameSelection CustomSelection() => new(_game, Owner, new Random(1));

    private LobbyServerPlayerInfo AddPlayer(
        long accountId, Team team, CharacterType characterType, ReadyState readyState = ReadyState.Ready)
    {
        PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"switch{accountId}", 1500, 0, "elo");
        account.CharacterData = CharacterManager.GetPersistedCharacterData(accountId);
        _accounts.CreateAccount(account);
        return _game.AddPlayer(accountId, team, characterType, readyState);
    }

    private List<T> SentTo<T>(long accountId) =>
        ((RecordingClientConnection)_game.Sessions.GetClientConnection(accountId)!).Sent.OfType<T>().ToList();

    // --- Matchmade: the players are asked to choose another character first ---

    [Fact]
    public void Check_NobodyHasToSwitch_NothingSent()
    {
        AddPlayer(A, Team.TeamA, CharacterType.Archer);
        AddPlayer(B, Team.TeamA, CharacterType.Rampart);
        AddPlayer(C, Team.TeamB, CharacterType.Archer); // the other team's

        Assert.False(Selection().CheckDuplicatedAndFill());

        Assert.All(_game.TeamInfo.TeamPlayerInfo, slot => Assert.Equal(ReadyState.Ready, slot.ReadyState));
        Assert.Empty(_notifier.Sent);
        Assert.Empty(_game.GameInfoTo);
    }

    // The first to have the character keeps it
    [Fact]
    public void Check_Duplicate_SecondPlayerAsked()
    {
        LobbyServerPlayerInfo first = AddPlayer(A, Team.TeamA, CharacterType.Archer);
        LobbyServerPlayerInfo second = AddPlayer(B, Team.TeamA, CharacterType.Archer);

        Assert.True(Selection().CheckDuplicatedAndFill());

        Assert.Equal((ReadyState.Ready, ReadyState.Unknown), (first.ReadyState, second.ReadyState));
        Assert.Empty(SentTo<FreelancerUnavailableNotification>(A));
        FreelancerUnavailableNotification asked = Assert.Single(SentTo<FreelancerUnavailableNotification>(B));
        Assert.Equal((CharacterType.Archer, first.Handle, false), (asked.oldCharacterType, asked.thiefName, asked.ItsTooLateToChange));
        // Everyone waits for them
        Assert.Equal([A, B], _notifier.Sent.Select(sent => sent.AccountId));
        Assert.Equal([A, B], _game.GameInfoTo);
    }

    [Theory]
    [InlineData(CharacterType.PendingWillFill)]
    [InlineData(CharacterType.TestFreelancer1)]
    public void Check_Placeholder_PlayerAsked(CharacterType placeholder)
    {
        LobbyServerPlayerInfo slot = AddPlayer(A, Team.TeamA, placeholder);

        Assert.True(Selection().CheckDuplicatedAndFill());

        Assert.Equal(ReadyState.Unknown, slot.ReadyState);
    }

    [Fact]
    public void Check_DuplicatesAllowed_NobodyAsked()
    {
        AddPlayer(A, Team.TeamA, CharacterType.Archer);
        AddPlayer(B, Team.TeamA, CharacterType.Archer);
        _game.GameInfo.GameConfig.GameOptionFlags = GameOptionFlag.AllowDuplicateCharacters;

        Assert.False(Selection().CheckDuplicatedAndFill());
    }

    // --- Matchmade: those who have not chosen are given one ---

    [Fact]
    public void Force_StillDuplicate_GivenACharacterNobodyHas()
    {
        LobbyServerPlayerInfo first = AddPlayer(A, Team.TeamA, CharacterType.Archer);
        LobbyServerPlayerInfo second = AddPlayer(B, Team.TeamA, CharacterType.Archer, ReadyState.Unknown);

        Selection().CheckIfAllSelected();

        Assert.Equal(CharacterType.Archer, first.CharacterType);
        Assert.NotEqual(CharacterType.Archer, second.CharacterType);
        Assert.True(CharacterRules.IsPlayable(second.CharacterType));
        Assert.Equal(ReadyState.Ready, second.ReadyState);
        Assert.Equal(
            second.CharacterType,
            Assert.Single(SentTo<ForcedCharacterChangeFromServerNotification>(B)).ChararacterInfo.CharacterType);
        FreelancerUnavailableNotification told = Assert.Single(SentTo<FreelancerUnavailableNotification>(B));
        Assert.Equal(
            (CharacterType.Archer, second.CharacterType, true),
            (told.oldCharacterType, told.newCharacterType, told.ItsTooLateToChange));
        Assert.Equal([B], _game.GameInfoTo);
    }

    [Fact]
    public void Force_TwoToFill_GivenDifferentCharacters()
    {
        LobbyServerPlayerInfo first = AddPlayer(A, Team.TeamA, CharacterType.PendingWillFill, ReadyState.Unknown);
        LobbyServerPlayerInfo second = AddPlayer(B, Team.TeamA, CharacterType.PendingWillFill, ReadyState.Unknown);

        Selection().CheckIfAllSelected();

        Assert.True(CharacterRules.IsPlayable(first.CharacterType));
        Assert.True(CharacterRules.IsPlayable(second.CharacterType));
        Assert.NotEqual(first.CharacterType, second.CharacterType);
    }

    [Fact]
    public void Force_ChosenOrReady_Kept()
    {
        LobbyServerPlayerInfo chosen = AddPlayer(A, Team.TeamA, CharacterType.Archer, ReadyState.Unknown);
        _game.AddSlot(0, Team.TeamA, CharacterType.Rampart); // a bot

        Selection().CheckIfAllSelected();

        Assert.Equal(CharacterType.Archer, chosen.CharacterType);
        Assert.Empty(_game.GameInfoTo);
    }

    // --- Custom: only bots and proxies are given another character, and at once ---

    [Fact]
    public void Custom_BotWithATeammatesCharacter_Switched_PlayersNot()
    {
        LobbyServerPlayerInfo player = AddPlayer(A, Team.TeamA, CharacterType.Archer, ReadyState.Unknown);
        LobbyServerPlayerInfo teammate = AddPlayer(B, Team.TeamA, CharacterType.Archer, ReadyState.Unknown);
        LobbyServerPlayerInfo bot = _game.AddSlot(0, Team.TeamA, CharacterType.Archer, ReadyState.Unknown);

        CustomSelection().CheckIfAllSelected();

        Assert.Equal((CharacterType.Archer, CharacterType.Archer), (player.CharacterType, teammate.CharacterType));
        Assert.NotEqual(CharacterType.Archer, bot.CharacterType);
        Assert.True(CharacterRules.IsPlayable(bot.CharacterType));
    }

    // In the game's lobby the owner chooses for the bots, which are named after their character; nobody else does
    [Fact]
    public void Custom_OnlyTheOwnerChoosesForABot()
    {
        AddPlayer(Owner, Team.TeamA, CharacterType.Archer);
        AddPlayer(B, Team.TeamA, CharacterType.Rampart);
        LobbyServerPlayerInfo bot = _game.AddSlot(0, Team.TeamB, CharacterType.Archer);
        _game.GameInfo.GameStatus = GameStatus.Assembling;
        string name = bot.Handle;

        Assert.False(Choose(B, bot, CharacterType.Spark, out string error));
        Assert.Equal($"Player {bot.PlayerId} is not controlled by you", error);
        Assert.Equal((CharacterType.Archer, name, 0), (bot.CharacterType, bot.Handle, _game.GameInfoToAll));

        Assert.True(Choose(Owner, bot, CharacterType.Spark, out _));
        Assert.Equal((CharacterType.Spark, 1), (bot.CharacterType, _game.GameInfoToAll));
        Assert.NotEqual(name, bot.Handle);
    }

    private bool Choose(long accountId, LobbyServerPlayerInfo slot, CharacterType characterType, out string error) =>
        CustomSelection().UpdateCharacterInfo(
            accountId,
            new LobbyCharacterInfo { CharacterType = characterType },
            new LobbyPlayerInfoUpdate { PlayerId = slot.PlayerId, CharacterType = characterType },
            false,
            out error);

    // --- The end of a draft ---

    private sealed class DraftedGame : TestPvpGame
    {
        public DraftedGame(TestLobby lobby, List<LobbyServerPlayerInfo> slots) : base(lobby)
        {
            TeamInfo = new LobbyServerTeamInfo { TeamPlayerInfo = slots };
        }
    }

    // Players get their own version of the character. Bots are named after theirs.
    [Fact]
    public void Draft_GivesTheGameTheCharacters()
    {
        long accountId = TestIds.Next();
        PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"draft{accountId}", 1500, 0, "elo");
        account.CharacterData = CharacterManager.GetPersistedCharacterData(accountId);
        DB.Get().AccountDao.CreateAccount(account);
        LobbyServerPlayerInfo player = _game.AddSlot(accountId, Team.TeamA, CharacterType.Archer);
        LobbyServerPlayerInfo bot = _game.AddSlot(0, Team.TeamB, CharacterType.Archer);
        IDraftHost game = new DraftedGame(new TestLobby(), [player, bot]);
        string handle = player.Handle;

        game.SetCharacters(new Dictionary<int, CharacterType>
        {
            [player.PlayerId] = CharacterType.Spark,
            [bot.PlayerId] = CharacterType.Rampart,
        });

        Assert.Equal((CharacterType.Spark, handle), (player.CharacterType, player.Handle));
        Assert.Equal((CharacterType.Rampart, "Rampart"), (bot.CharacterType, bot.Handle));
    }
}
