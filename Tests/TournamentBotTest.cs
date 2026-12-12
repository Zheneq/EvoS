using CentralServer.LobbyServer.Chat;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="TournamentBot"/>, each on a bot of its own over in-memory DAOs, with a
/// <see cref="TournamentManager"/> of its own, a <see cref="FakeSessionRegistry"/> (Ann, who whispers the commands, is
/// online), a <see cref="RecordingChatBotPlatform"/> and fake organizers (<see cref="FakeCalls"/>), who take every
/// command unless the test says otherwise. Ann's friends are Bob and Cid; she has blocked her friend Fay, sent Eve a
/// friend request, and Dan is no one to her.
/// </summary>
public class TournamentBotTest : EvosTest
{
    private const string Bot = "Tournament";
    private const long Admin = 7;
    private static readonly ServiceTokenOwner Bracket = new("bracket id", "Bracket");

    private readonly long Ann = TestIds.Next();
    private readonly long Bob = TestIds.Next();
    private readonly long Cid = TestIds.Next();
    private readonly long Dan = TestIds.Next();
    private readonly long Eve = TestIds.Next();
    private readonly long Fay = TestIds.Next();

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly AccountDao _accounts;
    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingChatBotPlatform _chat = new();
    private readonly FakeCalls _calls = new();
    private readonly TournamentManager _tournaments;
    private readonly TournamentBot _bot;

    public TournamentBotTest(ITestOutputHelper output) : base(output)
    {
        DB db = DB.CreateInMemory();
        _accounts = db.AccountDao;
        foreach ((long id, string name) in new[]
                 {
                     (Ann, "Ann"), (Bob, "Bob"), (Cid, "Cid"), (Dan, "Dan"), (Eve, "Eve"), (Fay, "Fay"),
                 })
        {
            _accounts.CreateAccount(TestAccountHelper.MakeAccount(id, name, 1500, 0, ""));
            db.LoginDao.Save(new LoginDao.LoginEntry
            {
                AccountId = id, Username = name.ToLower(), Salt = "", Hash = "",
            });
        }
        SocialComponent social = _accounts.GetAccount(Ann).SocialComponent;
        foreach (long friend in new[] { Bob, Cid, Fay })
        {
            social.FriendInfo[friend] = new SocialComponent.FriendData();
        }
        social.BlockedAccounts.Add(Fay);
        social.OutgoingFriendRequests = [Eve];
        db.ServiceTokenDao.Insert(new ServiceTokenDao.ServiceToken
        {
            Id = Bracket.Id,
            Name = Bracket.Name,
            Secret = "secret",
            Scopes = [ServiceScope.Players],
            Renewable = false,
            LifetimeDays = 30,
            CreatedAt = _time.GetUtcNow().UtcDateTime,
            CreatedByAccountId = Admin,
            ExpiresAt = _time.GetUtcNow().UtcDateTime.AddDays(30),
            WebhookUrl = "https://bracket.example/webhook",
            WebhookSalt = "salt",
        });
        _tournaments = new TournamentManager(db.MiscDao, db.ServiceTokenDao, _time);
        _bot = new TournamentBot(_tournaments, _accounts, db.LoginDao, _sessions, _chat, _calls);
        _sessions.StartSession(Ann);
    }

    /// <summary>The organizers: records each command, and answers as the test says, done at once unless told.</summary>
    private sealed class FakeCalls : ITournamentCalls
    {
        public readonly List<(Tournament Tournament, TournamentPlayer Player, TournamentCommand Command)> Calls = [];

        public Func<TournamentCommand, Task<TournamentCallResult>> Answer =
            _ => Task.FromResult(new TournamentCallResult(TournamentCallOutcome.Done, null));

        public Task<TournamentCallResult> CallAsync(
            Tournament tournament,
            TournamentPlayer player,
            TournamentCommand command)
        {
            lock (Calls)
            {
                Calls.Add((tournament, player, command));
            }
            return Answer(command);
        }
    }

    private Tournament CreateServices(string name = "Spring Cup")
    {
        TournamentResult result = _tournaments.Create(name, Bracket);
        Assert.True(result.Succeeded, result.Message);
        return result.Tournament!;
    }

    private string Handle(long accountId) => _accounts.GetAccount(accountId).Handle;

    private TournamentPlayer Player(long accountId) => new(accountId, Handle(accountId));

    // Ann whispers to the bot, and the organizers answer, if they are called
    private async Task Say(string text)
    {
        _chat.WhisperToBot(Ann, Bot, text);
        await _bot.WhenAnswered();
    }

    // What the bot whispered to Ann, oldest first
    private List<string> Whispers() => _chat.Whispers.Where(w => w.AccountId == Ann).Select(w => w.Text).ToList();

    private TournamentCommand Sent() => Assert.Single(_calls.Calls).Command;

    private static void AnswerWith(FakeCalls calls, TournamentCallOutcome outcome, string? message) =>
        calls.Answer = _ => Task.FromResult(new TournamentCallResult(outcome, message));

    [Theory]
    [InlineData("register Night Owls")]
    [InlineData("help")]
    [InlineData("")]
    public async Task NoTournament_SaysSo(string text)
    {
        await Say(text);

        Assert.Equal([TournamentBot.NoTournamentText], Whispers());
        Assert.Empty(_calls.Calls);
    }

    [Theory]
    [InlineData("help")]
    [InlineData("HELP")]
    [InlineData("")]
    [InlineData("hello there")]
    [InlineData("registers Night Owls")]
    public async Task AnythingElse_TheCommands(string text)
    {
        Tournament tournament = CreateServices();

        await Say(text);

        string help = Assert.Single(Whispers());
        Assert.Equal(TournamentBot.HelpText(tournament), help);
        Assert.StartsWith("Spring Cup", help);
        Assert.All(new[] { "register", "add-player", "remove-player", "status", "withdraw" },
            command => Assert.Contains($"\n  {command}", help));
        Assert.Empty(_calls.Calls);
    }

    [Theory]
    [InlineData("register Night Owls")]
    [InlineData("  REGISTER   Night Owls  ")]
    [InlineData("Register Night Owls")]
    public async Task Register_SendsTheTeam(string text)
    {
        Tournament tournament = CreateServices();

        await Say(text);

        (Tournament to, TournamentPlayer by, TournamentCommand command) = Assert.Single(_calls.Calls);
        Assert.Equal(tournament, to);
        Assert.Equal(Player(Ann), by);
        Assert.Equal(TournamentCommandKind.Register, command.Kind);
        Assert.Equal("Night Owls", command.TeamName);
        Assert.Equal(["Night Owls are registered for Spring Cup."], Whispers());
    }

    [Fact]
    public async Task Register_ANameTooLongOrNone_Refused()
    {
        CreateServices();

        await Say("register");
        await Say("register " + new string('a', TournamentBot.MaxTeamNameLength + 1));
        await Say("register " + new string('a', TournamentBot.MaxTeamNameLength));

        Assert.Equal(
            [
                "Name your team: register <team name>",
                $"A team name is {TournamentBot.MaxTeamNameLength} characters at most.",
            ],
            Whispers().Take(2));
        Assert.Equal(new string('a', TournamentBot.MaxTeamNameLength), Sent().TeamName);
    }

    // By handle or user name, in any case, each once
    [Fact]
    public async Task AddPlayer_Friends()
    {
        CreateServices();

        await Say($"add-player {Handle(Bob)} CID bob");

        TournamentCommand command = Sent();
        Assert.Equal(TournamentCommandKind.AddPlayers, command.Kind);
        Assert.Equal([Player(Bob), Player(Cid)], command.Players);
        Assert.Equal(["Added."], Whispers());
    }

    // Not an online player who is no friend (as AllOnlineAreFriends would list them), not a friend request, not a
    // blocked friend; every reason at once
    [Fact]
    public async Task AddPlayer_NotFriends_RefusedWithEveryReason()
    {
        CreateServices();
        _sessions.StartSession(Dan);

        await Say("add-player Bob Dan Eve Fay Zed");

        Assert.Equal(
            [
                $"{Handle(Dan)} is not on your friends list.\n"
                + $"{Handle(Eve)} is not on your friends list.\n"
                + $"{Handle(Fay)} is not on your friends list.\n"
                + "No player Zed.",
            ],
            Whispers());
        Assert.Empty(_calls.Calls);
    }

    [Theory]
    [InlineData("add-player", "Name the players: add-player <player> ...")]
    [InlineData("remove-player", "Name the players: remove-player <player> ...")]
    [InlineData("add-player a b c d e f g h i j k", "10 players at most.")]
    [InlineData("remove-player a b c d e f g h i j k", "10 players at most.")]
    public async Task Players_NoneOrTooMany_Refused(string text, string refusal)
    {
        CreateServices();

        await Say(text);

        Assert.Equal([refusal], Whispers());
        Assert.Empty(_calls.Calls);
    }

    // A name given twice counts once
    [Fact]
    public async Task AddPlayer_ANameGivenAgain_CountsOnce()
    {
        CreateServices();

        await Say("add-player bob cid bob BOB Bob cid Cid cid bob cid bob");

        Assert.Equal([Player(Bob), Player(Cid)], Sent().Players);
    }

    // Anyone, friend or not, online or not
    [Fact]
    public async Task RemovePlayer_AnyPlayer()
    {
        CreateServices();

        await Say($"remove-player dan {Handle(Bob)} Eve");

        TournamentCommand command = Sent();
        Assert.Equal(TournamentCommandKind.RemovePlayers, command.Kind);
        Assert.Equal([Player(Dan), Player(Bob), Player(Eve)], command.Players);
        Assert.Equal(["Removed."], Whispers());
    }

    [Fact]
    public async Task RemovePlayer_NoSuchPlayer_Refused()
    {
        CreateServices();

        await Say("remove-player Bob Zed Yan");

        Assert.Equal(["No player Zed.\nNo player Yan."], Whispers());
        Assert.Empty(_calls.Calls);
    }

    [Theory]
    [InlineData("status", TournamentCommandKind.Status, "The organizers have nothing to tell you.")]
    [InlineData("withdraw", TournamentCommandKind.Withdraw, "You have withdrawn from Spring Cup.")]
    public async Task StatusAndWithdraw_Sent(string text, TournamentCommandKind kind, string answer)
    {
        CreateServices();

        await Say(text);

        Assert.Equal(kind, Sent().Kind);
        Assert.Equal([answer], Whispers());
    }

    [Theory]
    [InlineData(TournamentCallOutcome.Done, "Night Owls are registered, with you as captain.")]
    [InlineData(TournamentCallOutcome.Refused, "Registration for Spring Cup closed on Friday.")]
    public async Task TheOrganizersMessage_Whispered(TournamentCallOutcome outcome, string message)
    {
        CreateServices();
        AnswerWith(_calls, outcome, message);

        await Say("register Night Owls");

        Assert.Equal([message], Whispers());
    }

    [Fact]
    public async Task TheOrganizersNotReached_SaysSo()
    {
        CreateServices();
        AnswerWith(_calls, TournamentCallOutcome.NotReached, null);

        await Say("register Night Owls");
        _calls.Answer = _ => throw new InvalidOperationException("a bug");
        await Say("status");

        Assert.Equal([TournamentBot.NotReachedText, TournamentBot.NotReachedText], Whispers());
        Assert.Equal(2, _calls.Calls.Count);
    }

    [Fact]
    public async Task OneCommandAtATime()
    {
        CreateServices();
        TaskCompletionSource<TournamentCallResult> answer = new();
        _calls.Answer = _ => answer.Task;

        _chat.WhisperToBot(Ann, Bot, "register Night Owls");
        _chat.WhisperToBot(Ann, Bot, "status");

        Assert.Equal([TournamentBot.WaitingText], Whispers());

        answer.SetResult(new TournamentCallResult(TournamentCallOutcome.Done, null));
        await _bot.WhenAnswered();
        Assert.Equal(TournamentCommandKind.Register, Sent().Kind);
        Assert.Equal([TournamentBot.WaitingText, "Night Owls are registered for Spring Cup."], Whispers());

        AnswerWith(_calls, TournamentCallOutcome.Done, null);
        await Say("status");
        Assert.Equal(2, _calls.Calls.Count);
    }

    // Not on the whisperer's connection: were it, the whisper would wait for the organizers' answer
    [Fact]
    public async Task TheCall_OffTheWhisperersConnection()
    {
        CreateServices();
        using ManualResetEventSlim organizers = new();
        _calls.Answer = _ =>
        {
            organizers.Wait(TimeSpan.FromSeconds(5));
            return Task.FromResult(new TournamentCallResult(TournamentCallOutcome.Done, null));
        };

        _chat.WhisperToBot(Ann, Bot, "status");

        Assert.Empty(Whispers());
        organizers.Set();
        await _bot.WhenAnswered();
        Assert.Equal(["The organizers have nothing to tell you."], Whispers());
    }

    [Fact]
    public async Task AnswerAfterTheWhispererLeft_NotWhispered()
    {
        CreateServices();
        TaskCompletionSource<TournamentCallResult> answer = new();
        _calls.Answer = _ => answer.Task;

        _chat.WhisperToBot(Ann, Bot, "status");
        _sessions.EndSession(Ann);
        answer.SetResult(new TournamentCallResult(TournamentCallOutcome.Done, "Check-in opens at 18:00."));
        await _bot.WhenAnswered();

        Assert.Empty(Whispers());
    }

    // To try the bot out: the lobby takes every command, and calls no one
    [Fact]
    public async Task AnAdminsTournament_TheLobbyTakesTheCommands()
    {
        _tournaments.Create("Spring Cup", Admin);

        await Say("register Night Owls");
        await Say("add-player Bob");
        await Say("status");
        await Say("add-player Dan");

        Assert.Equal(
            [
                "Night Owls are registered for Spring Cup.",
                "Added.",
                "The organizers have nothing to tell you.",
                $"{Handle(Dan)} is not on your friends list.",
            ],
            Whispers());
        Assert.Empty(_calls.Calls);
    }

    // As the tournament is when the command is sent
    [Fact]
    public async Task TheTournamentRenamed_TheNewName()
    {
        Tournament tournament = CreateServices();
        _tournaments.Rename(tournament.Id, "Spring Cup 2026");

        await Say("withdraw");

        Assert.Equal("Spring Cup 2026", Assert.Single(_calls.Calls).Tournament.Name);
        Assert.Equal(["You have withdrawn from Spring Cup 2026."], Whispers());
    }
}
