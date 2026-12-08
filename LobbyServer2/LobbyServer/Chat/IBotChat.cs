#nullable enable
using System;
using EvoS.Framework.Network.NetworkMessages;

namespace CentralServer.LobbyServer.Chat;

/// <summary>
/// Whispers between players and the lobby's chat bots, which <see cref="ChatManager"/> routes. A bot is a handle a
/// whisper's recipient has with <see cref="ChatManager.BotHandlePrefix"/> in front.
/// </summary>
public interface IBotChat
{
    /// <summary>
    /// Hands <paramref name="callback"/> the player's whispers to the bot from now on, in place of the bot's earlier
    /// callback for that player. Called on the player's connection.
    /// </summary>
    void RegisterWhisperHandler(long senderAccountId, string recipientHandle, Action<ChatNotification>? callback = null);

    void UnregisterWhisperHandler(long senderAccountId, string recipientHandle);

    /// <summary>Whispers to the player as the bot; logs an error and does nothing if they are offline.</summary>
    void SendSystemWhisper(string senderHandle, long recipientAccountId, string text);
}
