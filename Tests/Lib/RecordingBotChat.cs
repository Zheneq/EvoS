using CentralServer.LobbyServer.Chat;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Network.NetworkMessages;

namespace Tests.Lib;

/// <summary>
/// The chat bots' side of whispers, for a test: records the bots' names and what the bots whisper to whom, online or
/// not, and hands a player's whisper to a bot to the bot's callback for that player, as <see cref="ChatManager"/> does.
/// </summary>
public class RecordingBotChat : IBotChat
{
    public sealed record Whisper(string Bot, long AccountId, string Text);

    private readonly Dictionary<(long, string), Action<ChatNotification>?> _handlers = new();

    /// <summary>What the bots whispered, oldest first.</summary>
    public List<Whisper> Whispers { get; } = [];

    /// <summary>The bots' names, as they gave them.</summary>
    public HashSet<string> Bots { get; } = [];

    public void RegisterBot(string handle)
    {
        Bots.Add(handle);
    }

    public void RegisterWhisperHandler(
        long senderAccountId,
        string recipientHandle,
        Action<ChatNotification>? callback = null)
    {
        _handlers[(senderAccountId, recipientHandle)] = callback;
    }

    public void UnregisterWhisperHandler(long senderAccountId, string recipientHandle)
    {
        _handlers.Remove((senderAccountId, recipientHandle));
    }

    public void SendSystemWhisper(string senderHandle, long recipientAccountId, string text)
    {
        Whispers.Add(new Whisper(senderHandle, recipientAccountId, text));
    }

    /// <summary>Whether the bot takes the player's whispers.</summary>
    public bool Listens(string bot, long accountId) => _handlers.ContainsKey((accountId, bot));

    /// <summary>The player whispers to the bot, whose callback for them gets it, if it has one.</summary>
    public void WhisperToBot(long accountId, string bot, string text)
    {
        if (_handlers.GetValueOrDefault((accountId, bot)) is { } callback)
        {
            callback(new ChatNotification
            {
                SenderAccountId = accountId,
                RecipientHandle = bot,
                ConsoleMessageType = ConsoleMessageType.WhisperChat,
                Text = text,
            });
        }
    }
}
