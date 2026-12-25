using CentralServer;
using CentralServer.ApiServer;
using CentralServer.LobbyServer.Admin;
using CentralServer.LobbyServer.Chat;
using CentralServer.LobbyServer.Friend;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// One run of the hosted services <see cref="LobbyServices.AddLobbyBackgroundServices"/> registers (the group request
/// expiry is in <see cref="GroupManagerTest"/>). The only test class that reads the audience gauge (doc 11).
/// </summary>
public class LobbyBackgroundServicesTest(ITestOutputHelper output) : EvosTest(output)
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task MatchmakingService_UpdatesTheQueues()
    {
        Mock<IMatchmakingManager> matchmaking = new();

        await new MatchmakingService(matchmaking.Object, _time).RunOnceAsync();

        matchmaking.Verify(manager => manager.Update(), Times.Once);
    }

    [Fact]
    public async Task FriendListRefreshService_TellsOnlineFriendsOnce()
    {
        AccountDao accounts = DB.CreateInMemory().AccountDao;
        FakeSessionRegistry sessions = new();
        RecordingClientNotifier notifier = new();
        long[] players = TestIds.Next(3);
        foreach (long accountId in players)
        {
            PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"friend{accountId}", 1500, 0, "elo");
            account.SocialComponent = new SocialComponent();
            accounts.CreateAccount(account);
        }
        FriendManager friends = new(accounts, sessions, notifier);
        friends.AddFriend(players[0], players[1]);
        friends.AddFriend(players[0], players[2]);
        sessions.StartSession(players[0]);
        sessions.StartSession(players[1]);
        notifier.ClearRecorded();
        FriendListRefreshService service = new(friends, sessions, notifier, _time);

        friends.MarkForUpdate(players[0]);
        await service.RunOnceAsync();
        await service.RunOnceAsync();

        Assert.Equal([players[1]], notifier.FriendListRefreshes);
    }

    [Fact]
    public async Task MuteExpiryService_LiftsTheMutesThatRanOut()
    {
        AccountDao accounts = DB.CreateInMemory().AccountDao;
        FakeSessionRegistry sessions = new();
        long[] players = TestIds.Next(2);
        foreach ((long accountId, int minutes) in players.Zip([-1, 1]))
        {
            PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"muted{accountId}", 1500, 0, "elo");
            account.AdminComponent = new AdminComponent
            {
                Muted = true,
                MutedUntil = _time.GetUtcNow().UtcDateTime.AddMinutes(minutes),
            };
            accounts.CreateAccount(account);
            sessions.StartSession(accountId);
        }

        await new MuteExpiryService(sessions, new AccountPenaltyExpiry(accounts, _time), _time).RunOnceAsync();

        Assert.Equal([false, true], players.Select(id => accounts.GetAccount(id).AdminComponent.Muted));
    }

    [Fact]
    public async Task ServerStatisticsService_CountsLoginsPerWindow()
    {
        AccountDao accounts = DB.CreateInMemory().AccountDao;
        TimeSpan[] lastLogins = [TimeSpan.FromHours(2), TimeSpan.FromDays(3), TimeSpan.FromDays(10), TimeSpan.FromDays(40)];
        foreach (TimeSpan ago in lastLogins)
        {
            long accountId = TestIds.Next();
            PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"audience{accountId}", 1500, 0, "elo");
            account.AdminComponent.LastLogin = _time.GetUtcNow().UtcDateTime - ago;
            accounts.CreateAccount(account);
        }

        await new ServerStatisticsService(accounts, _time).RunOnceAsync();

        Assert.Equal(4, ServerStatisticsService.Audience.WithLabels("allTime").Value);
        Assert.Equal(3, ServerStatisticsService.Audience.WithLabels("month").Value);
        Assert.Equal(2, ServerStatisticsService.Audience.WithLabels("week").Value);
        Assert.Equal(1, ServerStatisticsService.Audience.WithLabels("day").Value);
    }

    [Fact]
    public async Task WebhookDeliveryService_StartsTheDueWebhooksWithoutWaitingForThem()
    {
        ServiceTokenManager tokens = new(DB.CreateInMemory().ServiceTokenDao, _time, "a service API key, long enough for one");
        string tokenId = tokens.Create("site", null, [ServiceScope.Players], false, 7, "https://hooks.example.com/evos", 1)
            .Token!.Id;
        TaskCompletionSource<WebhookAttemptResult> answer = new();
        Mock<IWebhookTransport> transport = new();
        transport.Setup(t => t.SendAsync(It.IsAny<WebhookRequest>())).Returns(answer.Task);
        WebhookSender sender = new(tokens, transport.Object, _time);
        WebhookDeliveryService service = new(sender, _time);

        await service.RunOnceAsync();
        transport.Verify(t => t.SendAsync(It.IsAny<WebhookRequest>()), Times.Never);

        sender.Enqueue(tokenId, "test.thing", new { });
        Task run = service.RunOnceAsync();

        Assert.True(run.IsCompleted);
        transport.Verify(t => t.SendAsync(It.IsAny<WebhookRequest>()), Times.Once);
        answer.SetResult(WebhookAttemptResult.Answered(200));
    }

    [Fact]
    public async Task ConfirmationPromptService_ExpiresTheDuePrompts()
    {
        DB db = DB.CreateInMemory();
        long accountId = TestIds.Next();
        db.AccountDao.CreateAccount(TestAccountHelper.MakeAccount(accountId, $"prompt{accountId}", 1500, 0, "elo"));
        ConfirmationPromptManager prompts = new(
            db.ConfirmationPromptDao, db.AccountDao, new FakeSessionRegistry(), new RecordingChatBotPlatform(), _time,
            TimeSpan.FromSeconds(5));
        Guid id = prompts.Create(accountId, "Play?", TimeSpan.FromMinutes(1), 1).Prompt!.Id;
        _time.Advance(TimeSpan.FromMinutes(1));

        await new ConfirmationPromptService(prompts, _time).RunOnceAsync();

        Assert.Equal(ConfirmationPromptState.Expired, prompts.GetPrompt(id)!.State);
    }

    [Fact]
    public async Task MapPickBanService_ChoosesTheOverdueMaps()
    {
        AccountDao accounts = DB.CreateInMemory().AccountDao;
        FakeSessionRegistry sessions = new();
        RecordingClientNotifier notifier = new();
        long[] captains = [TestIds.Next(), TestIds.Next()];
        foreach (long accountId in captains)
        {
            accounts.CreateAccount(TestAccountHelper.MakeAccount(accountId, $"maps{accountId}", 1500, 0, "elo"));
            sessions.StartSession(accountId);
        }
        MapPickBanManager pickBans = new(
            accounts, sessions, new GroupManager(sessions, notifier, accounts, _time), notifier,
            new RecordingChatBotPlatform(), _time);
        Guid id = pickBans.Start(captains[0], captains[1], 3, null, null, 1).Session!.Id;
        _time.Advance(MapPickBanManager.DefaultStepTime);

        await new MapPickBanService(pickBans, _time).RunOnceAsync();

        Assert.True(Assert.Single(pickBans.GetSession(id)!.Choices).Random);
    }
}
