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
/// bot's name, typed in any case, with its sprite or not, goes to the bot and to no player; and a bot's whisper to a
/// player. Each test registers a bot of its own on the global chat, so that no test whispers to another's.
/// Joined to [Collection("ClientNotifierSeam")] because a whisper reaches a player through the global notifier, and
/// logging in creates a group in the process-global <see cref="CentralServer.LobbyServer.Group.GroupManager"/>.
/// </summary>
[Collection("ClientNotifierSeam")]
public class ChatModuleTest : EvosTest
{
    private readonly TestLobby _lobby = new();
    private readonly RecordingBot _bot = new($"Bot{TestIds.Next()}");
    private readonly long _sender = MakeAccount("sender");
    private readonly RecordingClientConnection _conn;
    private readonly CapturingRegistry _registry = new();

    public ChatModuleTest(ITestOutputHelper output) : base(output)
    {
        ChatManager.Get().RegisterBot(_bot);
        _conn = _lobby.Connect(_sender);
        _lobby.ChatModule(_conn).Register(_registry);
    }

    private sealed class RecordingBot(string handle) : IChatBot
    {
        public string Handle => handle;

        /// <summary>The whispers it got, oldest first.</summary>
        public List<ChatNotification> Got { get; } = [];

        public void OnWhisper(ChatNotification whisper) => Got.Add(whisper);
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
        ChatNotification got = Assert.Single(_bot.Got);
        Assert.Equal((_sender, text), (got.SenderAccountId, got.Text));
        ChatNotification echo = Assert.IsType<ChatNotification>(Assert.Single(_conn.Sent));
        Assert.Equal(ChatManager.BotHandlePrefix + _bot.Handle, echo.RecipientHandle);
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
            "as named" => _bot.Handle,
            "lower case" => _bot.Handle.ToLowerInvariant(),
            "upper case" => _bot.Handle.ToUpperInvariant(),
            "sprite" => ChatManager.BotHandlePrefix + _bot.Handle,
            "rendered sprite" => TmpSprite.Rendered(TmpSpriteId.Iso) + _bot.Handle,
            "dev tag" => "(Dev) " + _bot.Handle,
            _ => throw new ArgumentOutOfRangeException(nameof(form)),
        };

        Whisper(recipient, "yes");

        AssertWhisperedToTheBot("yes");
    }

    // A reply to an admin's whisper, which has the sprite before whatever name the admin gave
    [Fact]
    public void Whisper_WithTheSpriteBeforeANameNoBotHas_OnlyShownToTheSender()
    {
        using var scope = new ClientNotifierScope();
        string name = $"Support{TestIds.Next()}";

        Whisper(ChatManager.BotHandlePrefix + name, "thanks");

        Assert.Empty(_bot.Got);
        Assert.Empty(scope.Notifier.Sent);
        ChatNotification echo = Assert.IsType<ChatNotification>(Assert.Single(_conn.Sent));
        Assert.Equal(ChatManager.BotHandlePrefix + name, echo.RecipientHandle);
        Assert.Empty(_conn.SystemMessages);
    }

    // An account named so before the name was reserved (registration refuses it now)
    [Fact]
    public void Whisper_ToTheBotsName_NotToAnOnlinePlayerOfThatName()
    {
        using var scope = new ClientNotifierScope();
        long player = MakeAccount(_bot.Handle);
        _lobby.LogIn(player);
        scope.Notifier.ClearRecorded();

        Whisper(_bot.Handle, "yes");

        AssertWhisperedToTheBot("yes");
        Assert.Empty(scope.Notifier.Sent);
    }

    [Fact]
    public void Whisper_ToANameThatOnlyStartsWithABots_ReachesThePlayer()
    {
        using var scope = new ClientNotifierScope();
        string userName = _bot.Handle + "Fan";
        long player = MakeAccount(userName);
        _lobby.LogIn(player);
        scope.Notifier.ClearRecorded();

        Whisper(userName, "hi");

        Assert.Empty(_bot.Got);
        (long to, var message) = Assert.Single(scope.Notifier.Sent);
        Assert.Equal(player, to);
        ChatNotification whisper = Assert.IsType<ChatNotification>(message);
        Assert.Equal((_sender, userName, "hi"), (whisper.SenderAccountId, whisper.RecipientHandle, whisper.Text));
        Assert.Same(message, Assert.Single(_conn.Sent));
        Assert.Empty(_conn.SystemMessages);
    }

    // The bot goes on with what it was doing: its whisper went out
    [Fact]
    public void BotWhisper_AChatHandlerFails_LoggedNotThrown()
    {
        using var scope = new ClientNotifierScope();
        long player = MakeAccount($"player{TestIds.Next()}");
        _lobby.LogIn(player);
        scope.Notifier.ClearRecorded();
        string text = $"Hello {player}";
        // Only on this whisper: the chat is the whole process's
        void Fail(ChatNotification message, bool _)
        {
            if (message.Text == text)
            {
                throw new InvalidOperationException("handler failed");
            }
        }
        using LogCapture logs = new();
        ChatManager.Get().OnChatMessage += Fail;
        try
        {
            ChatManager.Get().SendSystemWhisper(_bot.Handle, player, text);
        }
        finally
        {
            ChatManager.Get().OnChatMessage -= Fail;
        }

        (long to, var message) = Assert.Single(scope.Notifier.Sent);
        Assert.Equal(player, to);
        ChatNotification whisper = Assert.IsType<ChatNotification>(message);
        Assert.Equal((ChatManager.BotHandlePrefix + _bot.Handle, text), (whisper.SenderHandle, whisper.Text));
        Assert.Contains(logs.ErrorsAbout(player), e => e.ExceptionObject?.Message == "handler failed");
    }
}
