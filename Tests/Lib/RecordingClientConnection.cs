using System.Collections.Generic;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Friend;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;

namespace Tests.Lib;

/// <summary>
/// Hand-rolled recording fake for <see cref="IClientConnection"/>. Accumulates all sent
/// messages so tests can assert on protocol output without spinning up live connections.
/// </summary>
public class RecordingClientConnection : IClientConnection
{
    public long AccountId { get; set; }
    public string Handle { get; set; } = "Test#1";
    public string UserName { get; set; } = "testuser";
    public long SessionToken { get; set; }
    public int CloseConnectionCalls;
    public Game CurrentGame { get; set; } = null!;
    public bool InQueue { get; set; }
    public bool IsInQueue() => InQueue;
    public bool InGroup { get; set; }
    public bool IsInGroup() => InGroup;
    public bool InGame { get; set; }
    public bool IsInGame() => InGame;
    public bool InCharacterSelect { get; set; }
    public bool IsInCharacterSelect() => InCharacterSelect;
    public readonly List<WebSocketMessage> Sent = new();
    public readonly List<WebSocketMessage> Broadcasts = new();
    public readonly List<LocalizationPayload> SystemMessages = new();
    public readonly List<string> TextSystemMessages = new();
    public int FriendListRefreshes;
    public int FriendListSends;
    public readonly List<bool> GroupRefreshes = new();
    public int GroupSends;
    public int VisualsUpdates;
    public int ResetReadyStateCalls;
    public int GameUnassignmentCalls;
    public readonly List<Game> AssignedGames = new();
    public readonly List<Game> LeftGames = new();
    public bool LeaveGameResult { get; set; } = true;

    public bool IsConnected { get; set; } = true;
    public PlayerOnlineStatus Status { get; set; } = PlayerOnlineStatus.Online;
    // Runs on each Send, after the message is recorded
    public Action<WebSocketMessage>? OnSend { get; set; }

    public void Send(WebSocketMessage message)
    {
        Sent.Add(message);
        OnSend?.Invoke(message);
    }

    public void Broadcast(WebSocketMessage message) => Broadcasts.Add(message);
    public void SendSystemMessage(LocalizationPayload message) => SystemMessages.Add(message);
    public void SendSystemMessage(string text) => TextSystemMessages.Add(text);
    public void BroadcastRefreshFriendList() => FriendListRefreshes++;
    public void RefreshFriendList() => FriendListSends++;
    public void BroadcastRefreshGroup(bool resetReadyState = false) => GroupRefreshes.Add(resetReadyState);
    public void RefreshGroup() => GroupSends++;
    // For each SetLobbyReady, how many messages had been sent by then
    public readonly List<int> LobbyReadySentCounts = new();
    public void SetLobbyReady() => LobbyReadySentCounts.Add(Sent.Count);
    public void OnAccountVisualsUpdated() => VisualsUpdates++;
    public void ResetReadyState() => ResetReadyStateCalls++;
    public void SendGameUnassignmentNotification() => GameUnassignmentCalls++;
    // Called by OnGameAssigned, after the game is recorded: a test can make it throw
    public Action<Game>? GameAssignedHook { get; set; }
    public void OnGameAssigned(Game game)
    {
        AssignedGames.Add(game);
        GameAssignedHook?.Invoke(game);
    }
    // Called by JoinGame: a test can join the game through a game lifecycle module of its own, as the protocol does
    public Action<Game>? JoinGameHook { get; set; }
    public void JoinGame(Game game) => JoinGameHook?.Invoke(game);
    public bool LeaveGame(Game game)
    {
        LeftGames.Add(game);
        return LeaveGameResult;
    }
    public void OnStartGame(Game game) { }
    public void Initialize(long accountId, string userName, long sessionToken)
    {
        AccountId = accountId;
        UserName = userName;
        SessionToken = sessionToken;
    }
    public void CloseConnection() => CloseConnectionCalls++;
    public string? ProxyName => null;
    public string ConnectionMark { get; set; } = "C ~0";
    public CharacterType? ActiveCharacterType { get; set; }
}
