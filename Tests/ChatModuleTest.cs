using CentralServer.LobbyServer.Chat;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.NetworkMessages;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Whispers to the chat bots, through <see cref="ChatModule"/> and the global <see cref="ChatManager"/>: a whisper to a
/// bot's name, typed in any case, with its sprite or not, goes to the bot and to no player. Each test names a bot of its
/// own on the global chat, so that no test whispers to another's.
/// Joined to [Collection("ClientNotifierSeam")] because a whisper reaches a player through the global notifier, and
/// logging in creates a group in the process-global <see cref="CentralServer.LobbyServer.Group.GroupManager"/>.
/// </summary>
[Collection("ClientNotifierSeam")]
public class ChatModuleTest : EvosTest
{
    private readonly TestLobby _lobby = new();
    private readonly string _bot = $"Bot{TestIds.Next()}";
    private readonly long _sender = MakeAccount("sender");
    private readonly RecordingClientConnection _conn;
    private readonly CapturingRegistry _registry = new();
    // What the bot got from the sender
    private readonly List<ChatNotification> _botGot = [];

    public ChatModuleTest(ITestOutputHelper output) : base(output)
    {
        ChatManager.Get().RegisterBot(_bot);
        ChatManager.Get().RegisterWhisperHandler(_sender, _bot, _botGot.Add);
        _conn = _lobby.Connect(_sender);
        _lobby.ChatModule(_conn).Register(_registry);
    }

    private static long MakeAccount(string userName)
    {
        long accountId = TestIds.Next();
        DB.Get().AccountDao.CreateAccount(TestAccountHelper.MakeAccount(accountId, userName, 1500, 0, ""));
        return accountId;
    }

    private void Whisper(string recipient, string text)
    {
        _registry.Dispatch(new ChatNotification
        {
            ConsoleMessageType = ConsoleMessageType.WhisperChat,
            RecipientHandle = recipient,
            Text = text,
        });
    }

    // The sender sees their whisper to the bot, with the bot's sprite, and is not told that no player was found
    private void AssertWhisperedToTheBot(string text)
    {
        ChatNotification got = Assert.Single(_botGot);
        Assert.Equal((_sender, text), (got.SenderAccountId, got.Text));
        ChatNotification echo = Assert.IsType<ChatNotification>(Assert.Single(_conn.Sent));
        Assert.Equal(ChatManager.BotHandlePrefix + _bot, echo.RecipientHandle);
        Assert.Equal(text, echo.Text);
        Assert.Empty(_conn.SystemMessages);
    }

    [Theory]
    [InlineData("as named")]
    [InlineData("lower case")]
    [InlineData("upper case")]
    [InlineData("sprite")]
    [InlineData("rendered sprite")]
    [InlineData("dev tag")]
    public void Whisper_ToTheBotsName_ReachesTheBot(string form)
    {
        string recipient = form switch
        {
            "as named" => _bot,
            "lower case" => _bot.ToLowerInvariant(),
            "upper case" => _bot.ToUpperInvariant(),
            "sprite" => ChatManager.BotHandlePrefix + _bot,
            "rendered sprite" => TmpSprite.Rendered(TmpSpriteId.Iso) + _bot,
            "dev tag" => "(Dev) " + _bot,
            _ => throw new ArgumentOutOfRangeException(nameof(form)),
        };

        Whisper(recipient, "yes");

        AssertWhisperedToTheBot("yes");
    }

    // An account named so before the name was reserved (registration refuses it now)
    [Fact]
    public void Whisper_ToTheBotsName_NotToAnOnlinePlayerOfThatName()
    {
        using var scope = new ClientNotifierScope();
        long player = MakeAccount(_bot);
        _lobby.LogIn(player);
        scope.Notifier.ClearRecorded();

        Whisper(_bot, "yes");

        AssertWhisperedToTheBot("yes");
        Assert.Empty(scope.Notifier.Sent);
    }

    [Fact]
    public void Whisper_ToANameThatOnlyStartsWithABots_ReachesThePlayer()
    {
        using var scope = new ClientNotifierScope();
        string userName = _bot + "Fan";
        long player = MakeAccount(userName);
        _lobby.LogIn(player);
        scope.Notifier.ClearRecorded();

        Whisper(userName, "hi");

        Assert.Empty(_botGot);
        (long to, var message) = Assert.Single(scope.Notifier.Sent);
        Assert.Equal(player, to);
        ChatNotification whisper = Assert.IsType<ChatNotification>(message);
        Assert.Equal((_sender, userName, "hi"), (whisper.SenderAccountId, whisper.RecipientHandle, whisper.Text));
        Assert.Same(message, Assert.Single(_conn.Sent));
        Assert.Empty(_conn.SystemMessages);
    }
}
