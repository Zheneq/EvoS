#nullable enable
using EvoS.Framework.Network.NetworkMessages;

namespace CentralServer.LobbyServer.Chat;

/// <summary>A chat bot, which players whisper to by its name (<see cref="IChatBotPlatform"/>).</summary>
public interface IChatBot
{
    /// <summary>The bot's name, which players whisper to. A reserved user name (<c>LoginManager</c>).</summary>
    string Handle { get; }

    /// <summary>
    /// A player's whisper to the bot, on their connection. Any player's: the bot ignores those it expects nothing from.
    /// </summary>
    void OnWhisper(ChatNotification whisper);
}
