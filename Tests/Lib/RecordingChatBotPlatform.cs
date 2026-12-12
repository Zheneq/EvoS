using CentralServer.LobbyServer.Chat;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Network.NetworkMessages;

namespace Tests.Lib;

/// <summary>
/// The chat bots' side of whispers, for a test: records what the bots whisper to whom, online or not, and hands a
/// player's whisper to a bot to the bot of that name, as <see cref="ChatManager"/> does.
/// </summary>
public class RecordingChatBotPlatform : IChatBotPlatform
{
    public sealed record Whisper(string Bot, long AccountId, string Text);

    private readonly Dictionary<string, IChatBot> _bots = new();

    /// <summary>What the bots whispered, oldest first.</summary>
    public List<Whisper> Whispers { get; } = [];

    public void RegisterBot(IChatBot bot)
    {
        _bots[bot.Handle] = bot;
    }

    public void SendSystemWhisper(string senderHandle, long recipientAccountId, string text)
    {
        Whispers.Add(new Whisper(senderHandle, recipientAccountId, text));
    }

    /// <summary>The player whispers to the bot. No bot of that name registered fails the test.</summary>
    public void WhisperToBot(long accountId, string bot, string text)
    {
        if (!_bots.TryGetValue(bot, out IChatBot? chatBot))
        {
            throw new InvalidOperationException($"No bot is named {bot}");
        }
        chatBot.OnWhisper(new ChatNotification
        {
            SenderAccountId = accountId,
            RecipientHandle = bot,
            ConsoleMessageType = ConsoleMessageType.WhisperChat,
            Text = text,
        });
    }

    /// <summary>
    /// Whether the bot answers the player: the player whispers <paramref name="text"/> to it, and it whispers back to
    /// them. Whatever the whisper does to the bot is done, so the text is one it asks again for or ignores.
    /// </summary>
    public bool Answers(string bot, long accountId, string text)
    {
        int before = Whispers.Count;
        WhisperToBot(accountId, bot, text);
        return Whispers.Skip(before).Any(w => w.AccountId == accountId);
    }
}
