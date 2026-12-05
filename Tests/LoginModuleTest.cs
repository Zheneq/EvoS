using System.Net;
using CentralServer.LobbyServer.Gamemode;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;
using Tests.Lib;
using Xunit.Abstractions;
using CharacterManager = EvoS.DirectoryServer.Character.CharacterManager;

namespace Tests;

/// <summary>
/// Tests for <see cref="CentralServer.LobbyServer.Login.LoginModule"/>: a login through the process-wide session
/// registry, with an account in <c>DB.Get()</c>.
/// Joined to [Collection("ClientNotifierSeam")] because starting a session creates a group in the
/// process-global group registry.
/// </summary>
[Collection("ClientNotifierSeam")]
public class LoginModuleTest(ITestOutputHelper output) : EvosTest(output)
{
    private readonly TestLobby _lobby = new();

    private static long MakeAccount()
    {
        long accountId = TestIds.Next();
        PersistedAccountData account = TestAccountHelper.MakeAccount(accountId, $"login{accountId}", 1500, 0, "elo");
        account.AdminComponent = new AdminComponent();
        account.AccountComponent.LastCharacter = CharacterType.Scoundrel;
        account.CharacterData = CharacterManager.GetPersistedCharacterData(accountId);
        DB.Get().AccountDao.CreateAccount(account);
        return accountId;
    }

    // Registers the client the way it does after the directory server's login; returns its connection
    private RecordingClientConnection Register(long accountId)
    {
        LobbySessionInfo session = _lobby.Sessions.CreateSession(accountId, null, IPAddress.Loopback, hasLiveGame: false);
        return Register(accountId, session.SessionToken);
    }

    private RecordingClientConnection Register(long accountId, long sessionToken)
    {
        RecordingClientConnection conn = _lobby.Connect(accountId);
        CapturingRegistry registry = new();
        _lobby.LoginModule(conn).Register(registry);

        registry.Dispatch(new RegisterGameClientRequest
        {
            RequestId = 1,
            AuthInfo = new AuthInfo(),
            SessionInfo = new LobbySessionInfo { AccountId = accountId, SessionToken = sessionToken },
        });

        return conn;
    }

    private static Dictionary<GameType, bool> Active(List<WebSocketMessage> sent)
    {
        LobbyServerReadyNotification ready = Assert.Single(sent.OfType<LobbyServerReadyNotification>());
        return ready.ServerQueueConfiguration.GameTypeAvailabilies.ToDictionary(kv => kv.Key, kv => kv.Value.IsActive);
    }

    [Fact]
    public void Login_QueueStatusIsTheLobbys()
    {
        long accountId = MakeAccount();

        Dictionary<GameType, bool> active = Active(Register(accountId).Sent);

        Assert.Equal(Active(_lobby.Availability.GetQueueStatus(TestIds.Next())), active);
        Assert.True(active[GameType.PvP]);
    }

    // The client has logged in once it handles the ready notification, and it handles messages in order: the
    // connection is ready, and sends group updates, only after the notification is sent
    [Fact]
    public void Login_ReadyAfterTheReadyNotification()
    {
        long accountId = MakeAccount();

        RecordingClientConnection conn = Register(accountId);

        int sentWhenReady = Assert.Single(conn.LobbyReadySentCounts);
        int readyNotification = conn.Sent.FindIndex(message => message is LobbyServerReadyNotification);
        Assert.InRange(readyNotification, 0, sentWhenReady - 1);
    }

    [Fact]
    public void Login_Rejected_NotReady()
    {
        long accountId = MakeAccount();

        RecordingClientConnection conn = Register(accountId, sessionToken: 1);

        Assert.False(Assert.Single(conn.Sent.OfType<RegisterGameClientResponse>()).Success);
        Assert.Empty(conn.LobbyReadySentCounts);
    }

    // A block set before the login (e.g. by an event the player is in) shows from the first queue status on
    [Fact]
    public void Login_Blocked_QueueStatusShowsTheBlock()
    {
        long accountId = MakeAccount();
        _lobby.Availability.Block(accountId, "event", "a tournament match", DisableFlags.Games);

        Dictionary<GameType, bool> active = Active(Register(accountId).Sent);

        Assert.False(active[GameType.PvP]);
        Assert.Equal(Active(_lobby.Availability.GetQueueStatus(accountId)), active);
    }

    private static Dictionary<GameType, bool> Active(ServerQueueConfigurationUpdateNotification status)
    {
        return status.GameTypeAvailabilies.ToDictionary(kv => kv.Key, kv => kv.Value.IsActive);
    }
}
