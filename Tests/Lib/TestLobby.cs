using System.Net;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Account;
using CentralServer.LobbyServer.Admin;
using CentralServer.LobbyServer.Character;
using CentralServer.LobbyServer.Chat;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.Friend;
using CentralServer.LobbyServer.GameLifecycle;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Login;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.SoloGames;
using CentralServer.LobbyServer.Store;
using CentralServer.LobbyServer.TrustWar;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;
using Moq;

namespace Tests.Lib;

/// <summary>
/// The one place tests construct lobby modules, connections and the protocol, so that a
/// constructor change touches this file instead of every test.
/// Each lobby's services are its own, wired as the server's container wires them, so tests share nothing through them.
/// Only the accounts are shared, those of <c>DB.Get()</c>, where static helpers look handles up: each test uses accounts
/// of its own (<see cref="TestIds"/>).
/// </summary>
public sealed class TestLobby
{
    private readonly LobbyNotifier _notifier;
    private readonly Lazy<MatchmakingManager> _matchmaking;

    public ISessionRegistry Sessions { get; }
    public IGroupRegistry Groups { get; }
    public IServerPool Servers { get; } = new ServerManager(TimeProvider.System);
    public IGameRegistry Games { get; }
    public IQueuePenaltyManager Penalties { get; }
    public IQueuePriorityManager Priority { get; } = new QueuePriorityManager(TimeProvider.System);

    /// <summary>Built when it is first asked for: its queues take a while to build, and few tests need them.</summary>
    public MatchmakingManager Matchmaking => _matchmaking.Value;

    /// <summary>Creates games over this lobby's services, which send no reports.</summary>
    public IGameFactory GameFactory { get; }

    public SoloGameLauncher SoloGames { get; }

    /// <summary>
    /// Sends to the connections of the players logged in, unless a <see cref="ClientNotifierScope"/> records instead.
    /// </summary>
    public IClientNotifier Notifier => _notifier;

    /// <summary>The per-player blocks.</summary>
    public GameTypeAvailabilityManager Availability { get; }

    /// <summary>The repository's sub types (<see cref="TestSubTypeFiles.Catalog"/>).</summary>
    public SubTypeCatalog SubTypes { get; } = TestSubTypeFiles.Catalog();

    /// <summary>The custom games in their lobby and the invites to them.</summary>
    public CustomGameManager CustomGames { get; }

    public TrustWarManager TrustWar { get; }

    public FriendManager Friends { get; }

    /// <summary>What the clients report is stored in the global DB.</summary>
    public CrashReportManager CrashReports { get; }

    public AdminMessageManager AdminMessages { get; } = new(DB.Get().AdminMessageDao, TimeProvider.System);

    /// <summary>None: the server's asks GitHub.</summary>
    public IPatchNotes PatchNotes { get; } = Mock.Of<IPatchNotes>();

    public ChatManager Chat { get; }

    /// <summary>The global DB's accounts, where the tests create theirs.</summary>
    public AccountDao Accounts { get; } = DB.Get().AccountDao;

    public TestLobby()
    {
        Sessions = new SessionManager(
            Accounts, TimeProvider.System, new AccountPenaltyExpiry(Accounts, TimeProvider.System));
        _notifier = new LobbyNotifier(new SessionManagerClientNotifier(Sessions));
        Groups = new GroupManager(Sessions, Notifier, Accounts, TimeProvider.System);
        Games = new GameManager(Servers);
        Penalties = new QueuePenaltyManager(Accounts, Groups, Notifier, TimeProvider.System);
        Availability = new GameTypeAvailabilityManager(Notifier, SubTypes);
        GameFactory = new GameFactory(
            Servers, Sessions, Notifier, Games, Penalties, Priority, Accounts,
            DB.Get().MatchHistoryDao, new StubGameReports(), TimeProvider.System);
        _matchmaking = new Lazy<MatchmakingManager>(() => new MatchmakingManager(
            Sessions, Groups, Penalties, Availability, SubTypes, Priority, GameFactory, Servers, Notifier, Accounts,
            DB.Get().MatchHistoryDao, TimeProvider.System));
        SoloGames = new SoloGameLauncher(GameFactory, Servers, Games, Groups, Accounts);
        CustomGames = new CustomGameManager(Games, GameFactory);
        TrustWar = new TrustWarManager(Accounts, DB.Get().MiscDao, Sessions, Notifier);
        Friends = new FriendManager(Accounts, Sessions, Notifier);
        CrashReports = CrashReportsOver(Sessions, Notifier, DB.Get());
        Chat = new ChatManager(Sessions, Groups, Notifier, Accounts, DB.Get().ChatHistoryDao, TimeProvider.System);
    }

    public RecordingClientConnection Connect(long accountId, string? userName = null)
    {
        var conn = new RecordingClientConnection { AccountId = accountId };
        if (userName != null)
        {
            conn.UserName = userName;
        }
        return conn;
    }

    /// <summary>
    /// Logs in the way the directory server (<c>CreateSession</c>) and <c>LoginModule</c> (<c>OnPlayerConnect</c>,
    /// then <c>OnPlayerReady</c>) do, and returns the player's connection. The account must exist.
    /// </summary>
    public RecordingClientConnection LogIn(long accountId, string? buildVersion = null)
    {
        return LogIn(Sessions, accountId, buildVersion);
    }

    /// <summary>As <see cref="LogIn(long, string?)"/>, through another session registry (a test's own).</summary>
    public RecordingClientConnection LogIn(ISessionRegistry sessions, long accountId, string? buildVersion = null)
    {
        LobbySessionInfo session = sessions.CreateSession(
            accountId,
            buildVersion is null ? null : new LobbySessionInfo { BuildVersion = buildVersion },
            IPAddress.Loopback,
            hasLiveGame: false);
        RecordingClientConnection conn = Connect(accountId);
        sessions.OnPlayerConnect(conn, new RegisterGameClientRequest
        {
            SessionInfo = new LobbySessionInfo { AccountId = accountId, SessionToken = session.SessionToken }
        });
        sessions.OnPlayerReady(conn);
        return conn;
    }

    public LoginModule LoginModule(IClientConnection conn) => new(conn, Sessions, Groups, Availability, TrustWar, Friends, AdminMessages, PatchNotes);
    public ChatModule ChatModule(IClientConnection conn) => new(conn, Chat);
    /// <summary>Over the global DB's accounts unless the test passes its own.</summary>
    public StoreModule StoreModule(IClientConnection conn, AccountDao? accounts = null) => new(conn, accounts ?? Accounts);
    public TelemetryModule TelemetryModule(IClientConnection conn) => new(conn, Sessions, CrashReports);
    /// <summary>Over the global DB's accounts unless the test passes its own.</summary>
    public AccountModule AccountModule(IClientConnection conn, AccountDao? accounts = null) => new(conn, accounts ?? Accounts);
    public GroupModule GroupModule(IClientConnection conn) => new(conn, Sessions, Groups, Games, Availability);
    public FriendModule FriendModule(IClientConnection conn) => new(conn, Friends, Sessions, Accounts);
    public MatchmakingModule MatchmakingModule(IClientConnection conn) => new(conn, Sessions, Groups, Matchmaking, Penalties, Availability);
    /// <summary>Over the lobby's group registry unless the test passes another.</summary>
    public CustomGameModule CustomGameModule(IClientConnection conn, IGroupRegistry? groups = null) =>
        new(conn, Sessions, groups ?? Groups, CustomGames, Notifier, Availability, SubTypes, Accounts);

    /// <summary>Builds the module's custom game module unless the test passes its own.</summary>
    public GameLifecycleModule GameLifecycleModule(IClientConnection conn, CustomGameModule? customGameModule = null) =>
        new(conn, Games, CustomGames, customGameModule ?? CustomGameModule(conn), Availability, SoloGames, Accounts);

    public DraftModule DraftModule(IClientConnection conn) => new(conn);
    public AdminModule AdminModule(IClientConnection conn) => new(conn, Games);

    /// <summary>
    /// Builds the module's matchmaking and game lifecycle dependencies unless the test
    /// passes its own (to inspect their state afterwards).
    /// </summary>
    public CharacterModule CharacterModule(
        IClientConnection conn,
        MatchmakingModule? matchmaking = null,
        GameLifecycleModule? gameLifecycle = null,
        AccountDao? accounts = null)
    {
        return new CharacterModule(
            conn,
            Groups,
            matchmaking ?? MatchmakingModule(conn),
            gameLifecycle ?? GameLifecycleModule(conn),
            accounts ?? Accounts);
    }

    public LobbyServerProtocol Protocol() =>
        new(Sessions, Groups, Games, Servers, CustomGames, SoloGames, Matchmaking, Penalties, Notifier, Availability, SubTypes, TrustWar, Chat, Friends, CrashReports, AdminMessages, PatchNotes, Accounts);

    /// <summary>
    /// A protocol over a test's own registries, with custom games, blocks and accounts (empty) that only it sees.
    /// Other services the protocol needs are mocks, or are built over the test's.
    /// </summary>
    public static LobbyServerProtocol ProtocolOver(
        ISessionRegistry sessions,
        IGroupRegistry groups,
        IClientNotifier notifier,
        IMatchmakingManager? matchmaking = null,
        CustomGameManager? customGames = null,
        DB? db = null)
    {
        db ??= DB.CreateInMemory();
        SubTypeCatalog subTypes = TestSubTypeFiles.Catalog();
        return new LobbyServerProtocol(
            sessions,
            groups,
            Mock.Of<IGameRegistry>(),
            Mock.Of<IServerPool>(),
            customGames ?? new CustomGameManager(Mock.Of<IGameRegistry>(), Mock.Of<IGameFactory>()),
            new SoloGameLauncher(
                Mock.Of<IGameFactory>(), Mock.Of<IServerPool>(), Mock.Of<IGameRegistry>(), groups, db.AccountDao),
            matchmaking ?? Mock.Of<IMatchmakingManager>(),
            Mock.Of<IQueuePenaltyManager>(),
            notifier,
            new GameTypeAvailabilityManager(notifier, subTypes),
            subTypes,
            new TrustWarManager(db.AccountDao, db.MiscDao, sessions, notifier),
            new ChatManager(sessions, groups, notifier, db.AccountDao, db.ChatHistoryDao, TimeProvider.System),
            new FriendManager(db.AccountDao, sessions, notifier),
            CrashReportsOver(sessions, notifier, db),
            new AdminMessageManager(db.AdminMessageDao, TimeProvider.System),
            Mock.Of<IPatchNotes>(),
            db.AccountDao);
    }

    private static CrashReportManager CrashReportsOver(ISessionRegistry sessions, IClientNotifier notifier, DB db) =>
        new(sessions, notifier, db.ClientErrorDao, db.ClientErrorReportDao, db.UserFeedbackDao, TimeProvider.System);

    /// <summary>Sends what the lobby's services send to <paramref name="target"/>; back to the players if null.</summary>
    internal void Redirect(IClientNotifier? target) => _notifier.Redirect(target);

    private sealed class LobbyNotifier(IClientNotifier players) : IClientNotifier
    {
        private volatile IClientNotifier _target = players;

        public void Redirect(IClientNotifier? target) => _target = target ?? players;

        public bool IsOnline(long accountId) => _target.IsOnline(accountId);

        public void Send(long accountId, WebSocketMessage message) => _target.Send(accountId, message);

        public void SendSystemMessage(long accountId, LocalizationPayload message) =>
            _target.SendSystemMessage(accountId, message);

        public void SendSystemMessage(long accountId, string text) => _target.SendSystemMessage(accountId, text);

        public void MarkFriendListForUpdate(long accountId) => _target.MarkFriendListForUpdate(accountId);

        public void RefreshFriendList(long accountId) => _target.RefreshFriendList(accountId);

        public void BroadcastRefreshGroup(long accountId, bool resetReadyState) =>
            _target.BroadcastRefreshGroup(accountId, resetReadyState);

        public void RefreshGroup(long accountId) => _target.RefreshGroup(accountId);
    }
}
