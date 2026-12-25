using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Character;
using CentralServer.LobbyServer.Chat;
using CentralServer.LobbyServer.Config;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.Discord;
using CentralServer.LobbyServer.Friend;
using CentralServer.LobbyServer.GameLifecycle;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.SoloGames;
using CentralServer.LobbyServer.Account;
using CentralServer.LobbyServer.Admin;
using CentralServer.LobbyServer.Login;
using CentralServer.LobbyServer.Store;
using CentralServer.LobbyServer.TrustWar;
using CentralServer.LobbyServer.Utils;
using CentralServer.Proxy;
using EvoS.DirectoryServer.Inventory;
using EvoS.Framework;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Misc;
using EvoS.Framework.Network;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;
using log4net;
using Prometheus;
using static EvoS.Framework.Misc.GameUtils;

namespace CentralServer.LobbyServer
{
    public class LobbyServerProtocol : WebSocketBehaviorBase<WebSocketMessage>, IClientConnection, IHandlerRegistry
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(LobbyServerProtocol));
        
        private static int _connectionCounter;
        private readonly int _connectionMark = Interlocked.Increment(ref _connectionCounter);

        public long AccountId { get; private set; }
        public string UserName { get; private set; }
        public long SessionToken { get; private set; }

        // Whether the client has been sent its LobbyServerReadyNotification (SetLobbyReady); no group update before
        private volatile bool _lobbyReady;

        private readonly ISessionRegistry _sessionRegistry;
        private readonly IGroupRegistry _groupRegistry;
        private readonly IGameRegistry _gameRegistry;
        private readonly IServerPool _servers;
        private readonly CustomGameManager _customGames;
        private readonly IMatchmakingManager _matchmakingManager;
        private readonly IClientNotifier _notifier;
        private readonly FriendManager _friends;
        private readonly MatchmakingModule _matchmaking;
        private readonly GameLifecycleModule _gameLifecycle;

        protected ProxyConfiguration.Proxy Proxy = null;

        protected override string GetConnContext()
        {
            return AccountId == 0 ? ConnectionMark : "C " + AccountId; // TODO cache?
        }

        protected override void HandleOpen()
        {
            Proxy = LobbyServerUtils.DetectProxy(Context);
            if (Proxy != null)
            {
                log.Info($"Detected proxy {Proxy.GetName()}");
            }
        }

        protected override WebSocketMessage DeserializeMessage(byte[] data, out int callbackId)
        {
            callbackId = 0;
            return (WebSocketMessage)EvosSerializer.Instance.Deserialize(new MemoryStream(data));
        }

        public void Send(WebSocketMessage message)
        {
            Wrap(SendImpl, message);
        }

        public void Broadcast(WebSocketMessage message)
        {
            Wrap(BroadcastImpl, message);
        }

        private void SendImpl(WebSocketMessage message)
        {
            if (!IsConnected)
            {
                log.Warn($"Attempted to send {message.GetType()} to a disconnected socket");
                return;
            }

            if (Proxy is not null && ProxyPatcher.Mapping.TryGetValue(message.GetType(), out var patcher))
            {
                message = patcher(message, Proxy, _servers);
            }

            if (ProtocolPatcher.Mapping.TryGetValue(message.GetType(), out var protocolPatcher))
            {
                message = protocolPatcher(message, _sessionRegistry.GetSessionInfo(AccountId)?.ProtocolVersion);
            }

            LogMessage(">", message);
            MemoryStream stream = new MemoryStream();
            EvosSerializer.Instance.Serialize(stream, message);
            Send(stream.ToArray());
        }

        private void BroadcastImpl(WebSocketMessage message)
        {
            // The same payload goes to every client, so it must be safe for all of them
            if (ProtocolPatcher.Mapping.TryGetValue(message.GetType(), out var protocolPatcher))
            {
                message = protocolPatcher(message, null);
            }

            MemoryStream stream = new MemoryStream();
            EvosSerializer.Instance.Serialize(stream, message);
            BroadcastRaw(stream.ToArray());
            LogMessage(">>", message);
        }

        public void Initialize(long accountId, string userName, long sessionToken)
        {
            AccountId = accountId;
            UserName = userName;
            SessionToken = sessionToken;
        }

        public string? ProxyName => Proxy?.Name;
        public string ConnectionMark => "C ~" + _connectionMark;

        public PlayerOnlineStatus Status { get; set; } = PlayerOnlineStatus.Online;

        public Game CurrentGame => _gameLifecycle.CurrentGame;

        public bool IsInGame() => _gameLifecycle.IsInGame();

        public bool IsInCharacterSelect() => _gameLifecycle.IsInCharacterSelect();

        public bool IsInGroup() => !_groupRegistry.GetPlayerGroup(AccountId)?.IsSolo() ?? false;

        public bool IsInQueue() => _matchmakingManager.IsQueued(_groupRegistry.GetPlayerGroup(AccountId));

        public CharacterType? ActiveCharacterType => _gameLifecycle.PlayerInfo?.CharacterType;

        public string Handle => LobbyServerUtils.GetHandle(AccountId);

        private static readonly Summary ConnectionEndStatus = Metrics
            .CreateSummary(
                "evos_connection_player_statuses",
                "Error code player connection are ended with.",
                new[] { "errorCode" },
                new SummaryConfiguration
                {
                    MaxAge = TimeSpan.FromHours(1)
                });

        // Every handler but registration acts for the connection's account and expects it to be online (in a group,
        // for one). A connection that has not registered, or whose session has ended or passed to a newer connection
        // (it is about to close), must not act for the account, so its messages are dropped. Messages are handled one
        // at a time, so those a client sends right after registering are handled once it is registered.
        void IHandlerRegistry.Register<T>(Action<T> handler)
        {
            if (typeof(T) == typeof(RegisterGameClientRequest))
            {
                RegisterHandler<T>(handler);
                return;
            }

            RegisterHandler<T>(message =>
            {
                if (_sessionRegistry.GetClientConnection(AccountId) != this)
                {
                    log.Warn($"Dropped {typeof(T).Name}: the connection does not hold the session of {AccountId}");
                    return;
                }
                handler(message);
            });
        }

        public LobbyServerProtocol(
            ISessionRegistry sessionRegistry,
            IGroupRegistry groupRegistry,
            IGameRegistry gameRegistry,
            IServerPool servers,
            CustomGameManager customGames,
            SoloGameLauncher soloGames,
            IMatchmakingManager matchmakingManager,
            IQueuePenaltyManager queuePenalties,
            IClientNotifier notifier,
            GameTypeAvailabilityManager availability,
            SubTypeCatalog subTypes,
            TrustWarManager trustWar,
            ChatManager chat,
            FriendManager friends,
            CrashReportManager crashReports,
            AdminMessageManager adminMessages,
            IPatchNotes patchNotes,
            AccountDao accounts)
        {
            _sessionRegistry = sessionRegistry;
            _groupRegistry = groupRegistry;
            _gameRegistry = gameRegistry;
            _servers = servers;
            _customGames = customGames;
            _matchmakingManager = matchmakingManager;
            _notifier = notifier;
            _friends = friends;
            _matchmaking = new MatchmakingModule(this, _sessionRegistry, _groupRegistry, _matchmakingManager, queuePenalties, availability);
            CustomGameModule customGameModule = new CustomGameModule(
                this,
                _sessionRegistry,
                _groupRegistry,
                _customGames,
                _notifier,
                availability,
                subTypes,
                accounts);
            _gameLifecycle = new GameLifecycleModule(this, _gameRegistry, _customGames, customGameModule, availability, soloGames, accounts);

            ILobbyModule[] modules = [
                new LoginModule(this, _sessionRegistry, _groupRegistry, availability, trustWar, _friends, adminMessages, patchNotes),
                new ChatModule(this, chat),
                new StoreModule(this, accounts),
                new TelemetryModule(this, _sessionRegistry, crashReports),
                new AccountModule(this, accounts),
                new GroupModule(this, _sessionRegistry, _groupRegistry, _gameRegistry, availability),
                new FriendModule(this, _friends, _sessionRegistry, accounts),
                _matchmaking,
                _gameLifecycle,
                customGameModule,
                new DraftModule(this),
                new CharacterModule(this, _groupRegistry, _matchmaking, _gameLifecycle, accounts),
                new AdminModule(this, _gameRegistry)
            ];
            foreach (ILobbyModule module in modules)
            {
                module.Register(this);
            }
        }

        protected override void HandleClose(WsCloseEventArgs e)
        {
            UnregisterAllHandlers();
            log.Info($"{UserName} disconnected from lobby server");
            ConnectionEndStatus.WithLabels(e.Code.ToString()).Observe(1);

            CurrentGame?.OnPlayerDisconnectedFromLobby(AccountId);
            // A restarted client has no invite popups
            _customGames.Invites.RemoveForInvitee(AccountId);

            // Ends the session, which takes the player out of their group, unless a newer connection holds it
            _sessionRegistry.OnPlayerDisconnect(this);

            BroadcastRefreshFriendList();
        }

        public void JoinGame(Game game) => _gameLifecycle.JoinGame(game);

        public bool LeaveGame(Game game) => _gameLifecycle.LeaveGame(game);

        public void BroadcastRefreshFriendList()
        {
            _friends.MarkForUpdate(AccountId);
        }

        public void RefreshFriendList()
        {
            Send(_friends.GetFriendStatusNotification(AccountId));
        }

        public void BroadcastRefreshGroup(bool resetReadyState = false)
        {
            GroupInfo group = _groupRegistry.GetPlayerGroup(AccountId);
            List<IClientConnection> members = group is null
                ? [this]
                : group.Members
                    .Select(member => _sessionRegistry.GetClientConnection(member))
                    .Where(conn => conn is not null)
                    .ToList();

            // Each member's update lists every member's ready state, so all of them are reset before anyone is told
            if (resetReadyState)
            {
                foreach (IClientConnection member in members)
                {
                    member.ResetReadyState();
                }
            }
            foreach (IClientConnection member in members)
            {
                member.RefreshGroup();
            }
        }

        public void RefreshGroup()
        {
            if (!_lobbyReady)
            {
                // The client is not ready to recieve group notifications yet.
                // Group info will be refreshed in <see cref="SetLobbyReady"/>.
                return;
            }

            LobbyPlayerGroupInfo info = _groupRegistry.GetGroupInfo(AccountId);

            Send(new GroupUpdateNotification
            {
                Members = info.Members,
                GameType = info.SelectedQueueType,
                SubTypeMask = info.SubTypeMask,
                AllyDifficulty = BotDifficulty.Medium,
                EnemyDifficulty = BotDifficulty.Medium,
                GroupId = _groupRegistry.GetGroupID(AccountId)
            });
        }

        public void SetLobbyReady()
        {
            if (_lobbyReady) return;
            
            _lobbyReady = true;
            // The ready notification may predate a group change whose update RefreshGroup dropped. The group is read
            // after the flag is set (under the group lock), so each change either shows here or is sent on its own.
            RefreshGroup();
        }

        public void SendGameUnassignmentNotification()
        {
            Send(new GameAssignmentNotification
            {
                GameInfo = null,
                GameResult = GameResult.NoResult,
                Reconnection = false
            });
        }

        public void ResetReadyState() => _matchmaking.ResetReadyState();

        public void OnAccountVisualsUpdated()
        {
            BroadcastRefreshFriendList();
            BroadcastRefreshGroup();
            CurrentGame?.OnAccountVisualsUpdated(AccountId);
        }

        public void OnStartGame(Game game)
        {
            _groupRegistry.SetReady(AccountId, false);
        }

        public void OnGameAssigned(Game game)
        {
            var serverName = CompilerExtensions.IsNullOrEmpty(game.Server.Name) ? "an unknown server" : game.Server.Name;
            var serverVersion = CompilerExtensions.IsNullOrEmpty(game.Server.BuildVersion) ? "" : $" v{game.Server.BuildVersion}";
            SendSystemMessage($"You are about to join {serverName}{serverVersion} for game {Maps.GetMapName.GetValueOrDefault(game.Map, "")} {GameIdString(game.GameInfo)}.");
        }

        public void SendSystemMessage(string text)
        {
            Send(new ChatNotification
            {
                ConsoleMessageType = ConsoleMessageType.SystemMessage,
                Text = text
            });
        }

        public void SendSystemMessage(LocalizationPayload text)
        {
            Send(new ChatNotification
            {
                ConsoleMessageType = ConsoleMessageType.SystemMessage,
                LocalizedText = text
            });
        }

    }
}
