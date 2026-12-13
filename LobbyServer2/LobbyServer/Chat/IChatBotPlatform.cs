#nullable enable
namespace CentralServer.LobbyServer.Chat;

/// <summary>
/// Whispers between players and the lobby's chat bots, which <see cref="ChatManager"/> routes. A whisper goes to a bot
/// when its recipient is the bot's name (<see cref="IChatBot.Handle"/>) in any case, or has
/// <see cref="ChatManager.BotHandlePrefix"/> in front, as a reply to a bot's whisper does.
/// </summary>
public interface IChatBotPlatform
{
    /// <summary>
    /// Hands the bot every player's whisper to its name from now on: typed in any case, with a sprite or a dev tag in
    /// front or not. No player gets one. In place of an earlier bot of that name. Each bot registers when it is built.
    /// </summary>
    void RegisterBot(IChatBot bot);

    /// <summary>
    /// Whispers to the player as the bot; logs an error and does nothing if they are offline. What fails once the
    /// whisper is sent, keeping it in the chat history or a handler of what is said in chat, is logged, not thrown: a
    /// bot calls this in the middle of a change, which goes on.
    /// </summary>
    void SendSystemWhisper(string senderHandle, long recipientAccountId, string text);
}
