using System.Security.Cryptography;
using CentralServer.BridgeServer;
using EvoS.Framework.Auth;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Network.Static;

namespace Tests.Scenarios;

/// <summary>
/// A game server connected to the lobby (<see cref="ScenarioLobby.StartGameServer"/>), with a key of its own. It plays
/// no games: the test says what happens in one.
/// </summary>
public sealed class ScenarioGameServer(string name) : ScenarioConnection<AllianceMessageBase>(name)
{
    private readonly RSA _key = RSA.Create(2048);
    private LaunchGameRequest? _launch;

    public string ProcessCode { get; } = $"{name}-{Guid.NewGuid()}";

    public string Fingerprint => GameServerAuth.ComputeFingerprint(PublicKey);

    private string PublicKey => _key.ToXmlString(false);

    protected override byte[] Serialize(AllianceMessageBase message) =>
        BridgeMessageSerializer.SerializeMessage(BridgeMessageSerializer.GetMessageType(message), message);

    protected override AllianceMessageBase Deserialize(byte[] data) =>
        BridgeMessageSerializer.DeserializeMessage(data, out _);

    /// <summary>Connects and asks to be registered; the lobby answers once an admin has approved its key.</summary>
    internal async Task Connect(Uri endpoint)
    {
        await Open(endpoint);
        ServerAuthChallengeNotification challenge = await Expect<ServerAuthChallengeNotification>();
        byte[] signature = _key.SignData(
            Convert.FromBase64String(challenge.Nonce), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        await Send(new RegisterGameServerRequest
        {
            SessionInfo = new LobbySessionInfo
            {
                ConnectionAddress = "ws://127.0.0.1:6061",
                ProcessCode = ProcessCode,
                UserName = Name,
                BuildVersion = "test",
            },
            isPrivate = false,
            PublicKey = PublicKey,
            Signature = Convert.ToBase64String(signature),
        });
    }

    /// <summary>Waits for the lobby to launch a game here, which the server then runs.</summary>
    public async Task<LaunchGameRequest> ExpectLaunch() => _launch = await Expect<LaunchGameRequest>();

    /// <summary>Every player has loaded, and the match begins.</summary>
    public Task StartMatch() => Send(new ServerGameStatusNotification { GameStatus = GameStatus.Started });

    /// <summary>A player's connection to the server is lost, or closed on the lobby's request.</summary>
    public Task ReportDisconnected(long accountId) => Send(new PlayerDisconnectedNotification
    {
        PlayerInfo = Player(accountId),
        SessionInfo = _launch!.SessionInfo[Player(accountId).PlayerId],
    });

    public Task EndMatch(GameResult result) => Send(new ServerGameSummaryNotification
    {
        GameSummary = new LobbyGameSummary
        {
            GameResult = result,
            GameServerAddress = _launch!.GameInfo.GameServerAddress,
            TimeText = "",
            NumOfTurns = 20,
            TeamAPoints = result == GameResult.TeamAWon ? 5 : 3,
            TeamBPoints = result == GameResult.TeamBWon ? 5 : 3,
            MatchTime = TimeSpan.FromMinutes(20),
            PlayerGameSummaryList = _launch.TeamInfo.TeamPlayerInfo.Select(Summary).ToList(),
        }
    });

    private LobbyServerPlayerInfo Player(long accountId) =>
        _launch!.TeamInfo.TeamPlayerInfo.Single(player => player.AccountId == accountId);

    private static PlayerGameSummary Summary(LobbyServerPlayerInfo player, int index) => new()
    {
        AccountId = player.AccountId,
        PlayerId = player.PlayerId,
        InGameName = player.Handle,
        CharacterPlayed = player.CharacterType,
        Team = (int)player.TeamId,
        ActorIndex = index,
        TotalGameTurns = 20,
    };
}
