#nullable enable
using System;
using EvoS.Framework.Network.NetworkMessages;

namespace CentralServer.LobbyServer.Chat;

/// <summary>
/// Whispers between players and the lobby's chat bots, which <see cref="ChatManager"/> routes. A whisper goes to a bot
/// when its recipient is a bot's name (<see cref="RegisterBot"/>) in any case, or has
/// <see cref="ChatManager.BotHandlePrefix"/> in front, as a reply to a bot's whisper does.
/// </summary>
public interface IBotChat
{
    /// <summary>
    /// Makes <paramref name="handle"/> a bot's name: a whisper to it, typed in any case, with a sprite or a dev tag in
    /// front or not, goes to the bot and never to a player. Each bot calls it when it is built.
    /// </summary>
    void RegisterBot(string handle);

    /// <summary>
    /// Hands <paramref name="callback"/> the player's whispers to the bot from now on, in place of the bot's earlier
    /// callback for that player. Called on the player's connection.
    /// </summary>
    void RegisterWhisperHandler(long senderAccountId, string recipientHandle, Action<ChatNotification>? callback = null);

    void UnregisterWhisperHandler(long senderAccountId, string recipientHandle);

    /// <summary>Whispers to the player as the bot; logs an error and does nothing if they are offline.</summary>
    void SendSystemWhisper(string senderHandle, long recipientAccountId, string text);
}
