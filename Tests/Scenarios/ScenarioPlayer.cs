using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Network;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;

namespace Tests.Scenarios;

/// <summary>
/// A player's game client, connected to the lobby (<see cref="ScenarioLobby.LogIn"/>). Its methods are what the player
/// does in the client: each sends the request the client does.
/// </summary>
public sealed class ScenarioPlayer(long accountId, string userName)
    : ScenarioConnection<WebSocketMessage>(userName)
{
    private int _lastRequestId;

    public long AccountId => accountId;

    public string UserName => userName;

    public LobbyServerReadyNotification Ready { get; private set; } = null!;

    protected override byte[] Serialize(WebSocketMessage message)
    {
        using MemoryStream stream = new();
        EvosSerializer.Instance.Serialize(stream, message);
        return stream.ToArray();
    }

    protected override WebSocketMessage Deserialize(byte[] data)
    {
        using MemoryStream stream = new(data);
        return (WebSocketMessage)EvosSerializer.Instance.Deserialize(stream);
    }

    internal async Task LogIn(Uri endpoint, LobbySessionInfo session)
    {
        await Open(endpoint);
        RegisterGameClientResponse response = await Request<RegisterGameClientResponse>(new RegisterGameClientRequest
        {
            AuthInfo = new AuthInfo(),
            SessionInfo = new LobbySessionInfo { AccountId = accountId, SessionToken = session.SessionToken },
        });
        Assert.True(response.Success, response.ErrorMessage);
        Ready = await Expect<LobbyServerReadyNotification>();
    }

    /// <summary>Sends a request and waits for its response.</summary>
    public async Task<TResponse> Request<TResponse>(WebSocketMessage request) where TResponse : WebSocketResponseMessage
    {
        request.RequestId = Interlocked.Increment(ref _lastRequestId);
        await Send(request);
        return await Expect<TResponse>(response => response.ResponseId == request.RequestId);
    }

    public Task<JoinMatchmakingQueueResponse> JoinQueue(GameType gameType) =>
        Request<JoinMatchmakingQueueResponse>(new JoinMatchmakingQueueRequest { GameType = gameType });

    /// <summary>The player readies up in the lobby of a custom game, or in the character select of a match.</summary>
    public async Task ReadyUp(string gameProcessCode)
    {
        PlayerInfoUpdateResponse response = await Request<PlayerInfoUpdateResponse>(new PlayerInfoUpdateRequest
        {
            PlayerInfoUpdate = new LobbyPlayerInfoUpdate
            {
                ContextualReadyState = new ContextualReadyState
                {
                    ReadyState = ReadyState.Ready,
                    GameProcessCode = gameProcessCode,
                },
            },
        });
        Assert.True(response.Success, response.ErrorMessage);
    }

    /// <summary>Waits until the player's game has reached this status, and returns what the client is told of it.</summary>
    public Task<GameInfoNotification> ExpectGame(GameStatus status) =>
        Expect<GameInfoNotification>(notification => notification.GameInfo?.GameStatus == status);

    public Task<GameAssignmentNotification> ExpectAssignment() =>
        Expect<GameAssignmentNotification>(notification => notification.GameInfo is not null);

    public Task<GameAssignmentNotification> ExpectUnassignment() =>
        Expect<GameAssignmentNotification>(notification => notification.GameInfo is null);
}
