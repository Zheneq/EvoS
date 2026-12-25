using CentralServer;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Chat;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.Static;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Lib;
using Xunit.Abstractions;
using PendingShutdownType = CentralServer.CentralServer.PendingShutdownType;

namespace Tests;

/// <summary>
/// Tests for <see cref="AdminManager"/>: what an admin does takes effect, and is raised for the Discord audit only when
/// it did.
/// </summary>
public class AdminManagerTest : EvosTest
{
    private const long Admin = 1;

    private readonly FakeTimeProvider _time = new();
    private readonly DB _db = DB.CreateInMemory();
    private readonly FakeSessionRegistry _sessions = new();
    private readonly Mock<IMatchmakingManager> _matchmaking = new();
    private readonly Mock<IQueuePenaltyManager> _penalties = new();
    private readonly Mock<ILobbyShutdown> _shutdown = new();
    private readonly CustomGameManager _customGames = new(Mock.Of<IGameRegistry>(), Mock.Of<IGameFactory>());
    private readonly AdminMessageManager _messages;
    private readonly AdminManager _admin;
    private readonly List<string> _raised = [];

    public AdminManagerTest(ITestOutputHelper output) : base(output)
    {
        _matchmaking.SetupProperty(matchmaking => matchmaking.Enabled, true);
        _messages = new AdminMessageManager(_db.AdminMessageDao, _time);
        _admin = new AdminManager(
            _db.AccountDao, _messages, _sessions, _matchmaking.Object, _customGames, _penalties.Object, _shutdown.Object,
            _time);
        _admin.OnAdminAction += (_, record) => _raised.Add($"{record.ActionType}");
        _admin.OnAdminMessage += (_, _, text) => _raised.Add(text);
        _admin.OnPauseQueue += (_, paused) => _raised.Add($"paused {paused}");
        _admin.OnScheduleShutdown += (_, type) => _raised.Add($"shutdown {type}");
        _admin.OnClearQueuePenalties += (_, _) => _raised.Add("cleared");
    }

    private long MakeAccount()
    {
        long accountId = TestIds.Next();
        PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"admin{accountId}", 1500, 0, "elo");
        account.AdminComponent = new AdminComponent();
        _db.AccountDao.CreateAccount(account);
        return accountId;
    }

    [Fact]
    public void Mute_ThenUnmute()
    {
        long player = MakeAccount();

        Assert.True(_admin.Mute(player, TimeSpan.FromHours(1), "admin", "spam"));

        AdminComponent muted = _db.AccountDao.GetAccount(player).AdminComponent;
        Assert.True(muted.Muted);
        Assert.Equal(_time.GetUtcNow().UtcDateTime.AddHours(1), muted.MutedUntil);

        Assert.True(_admin.Mute(player, TimeSpan.Zero, "admin", "sorry"));

        AdminComponent unmuted = _db.AccountDao.GetAccount(player).AdminComponent;
        Assert.False(unmuted.Muted);
        Assert.Equal(2, unmuted.AdminActions.Count);
        Assert.Equal(["Mute", "Unmute"], _raised);
    }

    [Fact]
    public void Ban_DisconnectsThePlayer()
    {
        long player = MakeAccount();
        RecordingClientConnection conn = _sessions.StartSession(player);

        Assert.True(_admin.Ban(player, TimeSpan.FromDays(1), "admin", "cheats"));

        Assert.True(_db.AccountDao.GetAccount(player).AdminComponent.Locked);
        Assert.Equal(1, conn.CloseConnectionCalls);
        Assert.Equal(["Lock"], _raised);
    }

    [Fact]
    public void UnknownAccount_NothingRaised()
    {
        long nobody = TestIds.Next();

        Assert.False(_admin.Mute(nobody, TimeSpan.FromHours(1), "admin", ""));
        Assert.False(_admin.Ban(nobody, TimeSpan.FromHours(1), "admin", ""));
        Assert.False(_admin.SendAdminMessage(nobody, Admin, "hello"));
        Assert.False(_admin.ClearQueuePenalties(Admin, nobody));

        Assert.Empty(_raised);
    }

    // Shown once: at the player's next login
    [Fact]
    public void AdminMessage_PoppedOnce()
    {
        long player = MakeAccount();

        Assert.True(_admin.SendAdminMessage(player, Admin, "be nice"));

        Assert.Equal("be nice", _messages.PopAdminMessage(player));
        Assert.Null(_messages.PopAdminMessage(player));
        Assert.Equal(["be nice"], _raised);
    }

    [Fact]
    public void PauseQueue_PausesCustomGamesToo()
    {
        _admin.PauseQueue(Admin, true);
        Assert.False(_matchmaking.Object.Enabled);
        Assert.False(_customGames.Enabled);

        _admin.PauseQueue(Admin, false);
        Assert.True(_matchmaking.Object.Enabled);
        Assert.True(_customGames.Enabled);
        Assert.Equal(["paused True", "paused False"], _raised);
    }

    [Fact]
    public void ShutdownAndClearedPenalties_AreRaised()
    {
        long player = MakeAccount();
        _penalties.Setup(penalties => penalties.ClearQueuePenalties(player)).Returns(true);

        _admin.ScheduleShutdown(Admin, PendingShutdownType.WaitForGamesToEnd);
        Assert.True(_admin.ClearQueuePenalties(Admin, player));

        _shutdown.Verify(shutdown => shutdown.Request(PendingShutdownType.WaitForGamesToEnd), Times.Once);
        Assert.Equal(["shutdown WaitForGamesToEnd", "cleared"], _raised);
    }
}
