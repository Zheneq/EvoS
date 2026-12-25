using System.Net;
using CentralServer;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Login;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.DirectoryServer.Account;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Lib;

namespace Tests.Scenarios;

/// <summary>
/// A whole lobby, as the server's host builds it (<see cref="LobbyServices.AddLobbyServices"/>,
/// <see cref="LobbyEndpoints.Map"/>), which game clients and game servers connect to over websockets on a port of its
/// own on the loopback. What differs from the server:
/// <list type="bullet">
/// <item>its time passes when the test says so (<see cref="PassTimeUntil{T}"/>);</item>
/// <item>nothing runs in the background: the test runs matchmaking (<see cref="RunMatchmaking"/>);</item>
/// <item>its sub types are one of each game type, for small teams.</item>
/// </list>
/// The accounts are in the DAOs all tests share (<c>DB.Get()</c>), where static code looks them up; each scenario has
/// accounts of its own.
/// </summary>
public sealed class ScenarioLobby : IAsyncDisposable
{
    public const string PvpSubType = "Duel@Test";
    public const string CoopSubType = "Coop@Test";
    public const string Map = "Skyway_Deathmatch";
    private const long AdminId = 1;

    private readonly WebApplication _app;
    private readonly List<IAsyncDisposable> _connections = [];
    private Uri _address = null!;

    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);

    public IServiceProvider Services => _app.Services;

    public AccountDao Accounts => Services.GetRequiredService<AccountDao>();

    public MatchHistoryDao History => Services.GetRequiredService<MatchHistoryDao>();

    public IGameRegistry Games => Services.GetRequiredService<IGameRegistry>();

    private ScenarioLobby()
    {
        FakeConfigFiles subTypes = TestSubTypeFiles.Minimal()
            .With(
                TestSubTypeFiles.DeathMatch,
                TestSubTypeFiles.SubTypes(TestSubTypeFiles.SubType(PvpSubType, teamPlayers: 1, map: Map)))
            .With(
                TestSubTypeFiles.Coop,
                TestSubTypeFiles.SubTypes(TestSubTypeFiles.SubType(CoopSubType, teamPlayers: 2, map: Map, teamBBots: 2)));

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddLobbyServices();
        builder.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock));
        builder.Services.Replace(ServiceDescriptor.Singleton<IConfigFiles>(subTypes));
        builder.Services.Replace(ServiceDescriptor.Singleton(Mock.Of<IPatchNotes>()));
        _app = builder.Build();
        LobbyServices.Activate(_app.Services);
        LobbyEndpoints.Map(_app);
        _app.Urls.Add("http://127.0.0.1:0");
    }

    public static async Task<ScenarioLobby> Start()
    {
        ScenarioLobby lobby = new();
        await lobby._app.StartAsync();
        lobby._address = new UriBuilder(lobby._app.Urls.Single()) { Scheme = "ws" }.Uri;
        return lobby;
    }

    /// <summary>Registers a new account, as the directory server does.</summary>
    private static long RegisterAccount() =>
        LoginManager.Register($"player{TestIds.Next()}", "a test's secret", ignoreConditions: true);

    public Task<ScenarioPlayer> LogInNewPlayer() => LogIn(RegisterAccount());

    /// <summary>
    /// The player starts the client: the directory server makes a session, with which the client connects to the lobby.
    /// </summary>
    public async Task<ScenarioPlayer> LogIn(long accountId)
    {
        LobbySessionInfo session = Services.GetRequiredService<ISessionRegistry>().CreateSession(
            accountId, null, IPAddress.Loopback, Games.GetGameWithPlayer(accountId) is not null);
        ScenarioPlayer player = new(accountId, Accounts.GetAccount(accountId).UserName);
        _connections.Add(player);
        await player.LogIn(new Uri(_address, LobbyEndpoints.GameClients), session);
        return player;
    }

    /// <summary>A game server that has not been here before connects. The lobby waits for an admin to approve it.</summary>
    public async Task<ScenarioGameServer> ConnectGameServer()
    {
        ScenarioGameServer server = new($"server{TestIds.Next()}");
        _connections.Add(server);
        await server.Connect(new Uri(_address, LobbyEndpoints.GameServers));
        return server;
    }

    /// <summary>A game server connects and an admin approves its key: it takes games from now on.</summary>
    public async Task<ScenarioGameServer> StartGameServer()
    {
        ScenarioGameServer server = await ConnectGameServer();
        await ApproveKey(server);
        Assert.True((await server.Expect<RegisterGameServerResponse>()).Success);
        return server;
    }

    public async Task ApproveKey(ScenarioGameServer server)
    {
        GameServerKeyManager keys = Services.GetRequiredService<GameServerKeyManager>();
        // The lobby stores the key when it handles the registration, which nothing answers until the key is approved
        await Until(() => keys.Approve(server.Fingerprint, AdminId), "the game server's key is known");
    }

    /// <summary>One run of the matchmaking the server does in the background.</summary>
    public Task RunMatchmaking() =>
        // On a thread without the test's synchronization context, like the server's
        Task.Run(() => Services.GetRequiredService<IMatchmakingManager>().Update());

    /// <summary>Two new players are matched with each other: they are assigned to a game that has not launched.</summary>
    public async Task<(ScenarioPlayer First, ScenarioPlayer Second)> MakeMatch()
    {
        ScenarioPlayer first = await LogInNewPlayer();
        ScenarioPlayer second = await LogInNewPlayer();
        Assert.True((await first.JoinQueue(GameType.PvP)).Success);
        Assert.True((await second.JoinQueue(GameType.PvP)).Success);
        await RunMatchmaking();
        await first.ExpectAssignment();
        await second.ExpectAssignment();
        return (first, second);
    }

    /// <summary>Two new players are in a match the game server runs.</summary>
    public async Task<(ScenarioPlayer First, ScenarioPlayer Second, LaunchGameRequest Launch)> StartMatch(
        ScenarioGameServer server)
    {
        (ScenarioPlayer first, ScenarioPlayer second) = await MakeMatch();
        LaunchGameRequest launch = await PassTimeUntil(server.ExpectLaunch());
        await first.ExpectGame(GameStatus.Started);
        await second.ExpectGame(GameStatus.Started);
        await server.StartMatch();
        return (first, second, launch);
    }

    /// <summary>Lets the lobby's time pass, second by second, until <paramref name="awaited"/> completes.</summary>
    public async Task<T> PassTimeUntil<T>(Task<T> awaited)
    {
        while (!awaited.IsCompleted)
        {
            await Task.Run(() => Clock.Advance(TimeSpan.FromSeconds(1)));
            // Real: for the lobby to act on it, and to start waiting for the next thing
            await Task.WhenAny(awaited, Task.Delay(5));
        }
        return await awaited;
    }

    /// <summary>For what the lobby does without telling anyone. Real time.</summary>
    public static async Task Until(Func<bool> condition, string what)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting until {what}");
            await Task.Delay(5);
        }
    }

    public float GetElo(long accountId, GameType gameType, string subType)
    {
        Accounts.GetAccount(accountId).ExperienceComponent.EloValues.GetElo(
            Elo.GetEloKey(gameType, new GameSubType { LocalizedName = subType }), out float elo, out _);
        return elo;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (IAsyncDisposable connection in _connections)
        {
            await connection.DisposeAsync();
        }
        await _app.DisposeAsync();
    }
}
