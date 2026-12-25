using CentralServer.LobbyServer.Chat;
using CentralServer.LobbyServer.Group;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for who gets a player's message (<see cref="ChatManager"/>), on a chat, sessions and groups of the test's own.
/// Whispers to the chat bots are in <see cref="ChatModuleTest"/>.
/// </summary>
public class ChatManagerTest : EvosTest
{
    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingClientNotifier _notifier = new();
    private readonly DB _db = DB.CreateInMemory();
    private readonly IGroupRegistry _groups;
    private readonly ChatManager _chat;

    public ChatManagerTest(ITestOutputHelper output) : base(output)
    {
        FakeTimeProvider time = new();
        _groups = new GroupManager(_sessions, _notifier, _db.AccountDao, time);
        _chat = new ChatManager(_sessions, _groups, _notifier, _db.AccountDao, _db.ChatHistoryDao, time);
    }

    private RecordingClientConnection Player(bool muted = false, params long[] blocked)
    {
        long accountId = TestIds.Next();
        PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"chat{accountId}", 1500, 0, "elo");
        account.AdminComponent = new AdminComponent { Muted = muted };
        account.SocialComponent = new SocialComponent { BlockedAccounts = [.. blocked] };
        // Chat reads the player's emojis from the global accounts
        DB.Get().AccountDao.CreateAccount(account);
        _db.AccountDao.CreateAccount(account);
        return _sessions.StartSession(new RecordingClientConnection { AccountId = accountId, Handle = account.Handle });
    }

    private void Say(RecordingClientConnection from, ConsoleMessageType type)
    {
        _notifier.ClearRecorded();
        _chat.HandleChatNotification(from, new ChatNotification { ConsoleMessageType = type, Text = "hi" });
    }

    private IEnumerable<long> Receivers => _notifier.Sent.Select(sent => sent.AccountId).Order();

    [Fact]
    public void Global_ReachesEveryoneButThoseWhoBlockedTheSender()
    {
        RecordingClientConnection sender = Player();
        RecordingClientConnection other = Player();
        Player(blocked: sender.AccountId);
        List<ChatNotification> mirrored = [];
        _chat.OnGlobalChatMessage += mirrored.Add;

        Say(sender, ConsoleMessageType.GlobalChat);

        Assert.Equal(new[] { sender.AccountId, other.AccountId }.Order(), Receivers);
        Assert.Equal("hi", Assert.Single(mirrored).Text);
    }

    // They see their own message, so that they do not notice
    [Fact]
    public void Global_FromAMutedPlayer_OnlyShownToThem()
    {
        RecordingClientConnection sender = Player(muted: true);
        Player();
        List<ChatNotification> mirrored = [];
        _chat.OnGlobalChatMessage += mirrored.Add;

        Say(sender, ConsoleMessageType.GlobalChat);

        Assert.Equal([sender.AccountId], Receivers);
        Assert.Empty(mirrored);
    }

    [Fact]
    public void Group_ReachesTheGroup()
    {
        RecordingClientConnection sender = Player();
        RecordingClientConnection member = Player();
        Player();
        _groups.JoinGroup(_groups.GetGroupID(sender.AccountId), member.AccountId);

        Say(sender, ConsoleMessageType.GroupChat);

        Assert.Equal(new[] { sender.AccountId, member.AccountId }.Order(), Receivers);
        Assert.Contains(member.AccountId, Assert.Single(History(sender)).recipients);
    }

    private List<ChatHistoryDao.Entry> History(RecordingClientConnection of) =>
        _db.ChatHistoryDao.GetRelevantMessages(
            of.AccountId, includeBlocked: true, includeGeneral: true, isAfter: true, DateTime.MinValue, limit: 10);
}
