# 03 – Lobby & Sessions

## Responsibilities

Everything a connected game client can do outside an actual match: session registration,
character/loadout updates, store purchases, groups, queueing, chat, custom games, ranked
draft interactions, error/feedback reporting.

## Key classes

| Class | Location | Notes                                                                                                                                                                                                                                                                                                                                                                                  |
|-------|----------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `WebSocketBehaviorBase<TMessage>` | `LobbyServer2/WebSocketBehaviorBase.cs` | Generic websocket connection base: receive loop, typed handler registry (`RegisterHandler<T>`), serialized sends with websocket-sharp-compatible fragmentation, per-connection log context. One static `Connections` registry per closed generic type                                                                                                                                  |
| `LobbyServerProtocol` | `LobbyServer2/LobbyServer/LobbyServerProtocol.cs` | Connection identity (`AccountId`, `SessionToken`), `CurrentGame` pointer, transport plumbing (`Send(WebSocketMessage)`, `Broadcast`, per-connection message patching via `ProxyPatcher` and `ProtocolPatcher`). Implements `IClientConnection` and `IHandlerRegistry`; its public surface is exactly `IClientConnection`, and no signature outside `LobbyServer/Session` mentions the concrete type (`ConcreteConnectionUsageTest`; `CentralServer` and `LobbyServices` construct and register it). Registers no handlers itself: every message handler is in one of the `ILobbyModule`s it composes (`Login`, `Chat`, `Store`, `Telemetry`, `Account`, `Group`, `Friend`, `Matchmaking`, `GameLifecycle`, `Draft`, `Character`, `Admin`). Every handler but `RegisterGameClientRequest`'s runs only while the connection holds its account's session (`ISessionRegistry.GetClientConnection(AccountId)` is the connection): messages of a connection that has not registered, or whose session has ended or passed to a newer connection, are dropped with a warning. A session that ends while a handler runs can still leave the handler without the player's group |
| `SessionManager` | `LobbyServer2/LobbyServer/Session/SessionManager.cs` | Session registry, an instance behind `ISessionRegistry` (static forwarders remain for callers not converted yet): `SessionInfos` (active), `ConnectingSessions` (login issued, WS not yet up, 30s expiry), `DisconnectedSessionInfos` (reconnect window, 10 min). Built from an `AccountDao`, a `TimeProvider` and an `AccountPenaltyExpiry`. Also Prometheus lobby gauges                                                                                                                                                                                  |
| `AdminManager` | `LobbyServer2/LobbyServer/AdminManager.cs` | Singleton; ban/mute penalty bookkeeping, admin action events, muted-refresh loop (through the container's `AccountPenaltyExpiry`, passed to `Start`). `AccountPenaltyExpiry` (`LobbyServer/Admin/`) clears bans and mutes that have run out; it depends on the account store and the clock only, so the session registry uses it without depending on `AdminManager`                                                                                                                                                                                                                                                                                                       |
| `UsernameRequestManager` | `LobbyServer2/LobbyServer/UsernameRequestManager.cs` | Create account requests (approved via admin API)                                                                                                                                                                                                                                                                                                                                       |
| `CrashReportManager`, `AccoladeUtils`, etc. | `LobbyServer2/LobbyServer/Utils/` | Support utilities                                                                                                                                                                                                                                                                                                                                                                      |

## Session lifecycle

0. **Concurrent login wait**: a fresh login for an account that is still online first waits in
   `DirectoryServer.WaitForPreviousSessionToEnd`, polling `SessionManager.HasActiveSession` (up to
   `ConcurrentLoginWaitPeriod`, 20s). The lobby endpoint pings
   clients (`LobbyServerKeepAliveTimeout`) and aborts ones that stop answering, so a crashed client's
   session ends and the relaunched client gets in; a live second instance is rejected once the wait expires.
1. **CreateSession** (called by DirectoryServer): under `lock (SessionInfos)`; enforces
   single-session-per-account when `rejectIfActive` (fresh logins). Preserves the old
   `SessionToken` when the caller says the player has a running game (`hasLiveGame`; the
   directory server asks `GameManager`) (so the game server still recognizes
   them); always regenerates `ReconnectSessionToken`. Registers into `ConnectingSessions`.
2. **OnPlayerConnect** (from `LoginModule.HandleRegisterGame`): validates the
   session token against `ConnectingSessions`, checks bans (`AccountPenaltyExpiry.Refresh` first),
   raises `OnSessionStarting` (the group manager puts the player in a new solo group), then
   moves the session to `SessionInfos`. The event is raised under the session lock before
   the session is registered, so a registered session always has a group.
   **OnPlayerReady** (also from `LoginModule.HandleRegisterGame`, once the client has been sent
   `RegisterGameClientResponse` and `LobbyServerReadyNotification`): the client has logged in.
   It lets the connection send group updates and raises `OnSessionReady` (below). A rejected
   registration never gets here.
3. **OnPlayerDisconnect** (from `LobbyServerProtocol.HandleClose`): ends the session only
   for the connection that holds it (reconnects can race the old close event, and a
   reconnect into a live game keeps the session token, so the connection is compared, not
   the token); session parked in `DisconnectedSessionInfos`, `OnSessionEnded` raised (the
   group manager takes the player out of their group), `LastLogout` persisted (the shutdown
   service listens to `OnSessionEnded`, doc 01). A close of a connection that no longer holds the session
   ends nothing. The rest of `HandleClose` runs for every close, a replaced connection's
   included: a closing socket is a disconnected player. It tells the game that connection
   was in (`OnPlayerDisconnectedFromLobby`; a game past launch ignores it, so a player who
   has rejoined a running game is not disturbed, and a client restarted during the draft
   has left it) and drops the account's custom game invites, which by account cannot tell
   the old client's from the new session's (accepted for now; doc 12, B9).
4. **KillSession** (a new login through `CreateSession`, and the user API): removes the
   session under the session lock, raises `OnSessionEnded`, then closes the connection.
5. **Reconnection**: DirectoryServer validates both tokens against the parked session;
   `Game.ReconnectPlayer` re-attaches the connection to a running game.

The session events are `OnSessionStarting` (before the session is registered) and
`OnSessionEnded` (once it is removed, so the player is already offline), both raised under
the session lock; a listener that takes its own lock nests it inside the session lock. The
group manager listens to both. A third, `OnSessionStarted(IClientConnection)`, is raised
once the session is registered and the lock released, so a handler may call back into the
registry; it is not raised for a rejected connection. It is raised inside `OnPlayerConnect`,
before `LoginModule` sends `RegisterGameClientResponse` and `LobbyServerReadyNotification`, so
anything a listener sends reaches a client that has not finished logging in. A fourth,
`OnSessionReady(IClientConnection)`, is raised by `OnPlayerReady` after those two have been sent,
also outside the lock. The stock client counts itself logged in once it handles
`LobbyServerReadyNotification` (it sets `ClientGameManager.IsReady` there) and handles messages
in order, so what a listener sends reaches a logged-in client. `OnPlayerReady` does nothing for a
connection that no longer holds the session (a newer login took it over; that login raises its
own). `MatchEventManager` listens to `OnSessionReady`, to put a player of an event back in their
team's group (doc 05, "Match events"), `ConfirmationPromptManager`, to show a player their
prompt (doc 06, "Confirmation prompts"), and `MapPickBanManager`, to ask a captain again for
their ban or pick (doc 06, "Map pick/ban"); nothing on master listens to `OnSessionStarted`. A listener of
`OnSessionEnded` that throws is logged and does not stop the teardown (the other listeners,
`LastLogout`, closing a killed session's connection, the login that killed it): the session is
gone by then. A listener of `OnSessionStarted` or `OnSessionReady` that throws is logged as
well; the other listeners run and the login succeeds, since the session is registered by then.
These three events call each listener on its own through `Extensions.InvokeEach`
(`EvoS.Framework`). A listener of `OnSessionStarting` that throws fails the registration.
`SessionManager` calls no other manager: `LobbyShutdown` stops the games before
`NotifyServerShutdown` tells the sessions.

Until `OnPlayerReady`, the connection sends no group update (`LobbyServerProtocol.RefreshGroup`
returns early). `LobbyServerReadyNotification` replaces the stock client's group, so an update
sent before it is lost, and one that lists members throws in a client that has no account data
yet (`ClientGameManager.HandleGroupUpdateNotification`). `SetLobbyReady` then sends one update,
so a group change made after the ready notification read the group still reaches the client.
That is one extra `GroupUpdateNotification` per login.

Token generation is weak by design (`GenerateToken` = GUID string hashcode); tokens are
session-scoped, not secrets equivalent to passwords, but the TODO in
`DirectoryServer.HandleReconnection` acknowledges hijack potential.

## Lobby modules

Each `ILobbyModule` registers its handlers with the connection (`IHandlerRegistry.Register`,
which throws on a message type registered twice; `LobbyHandlerRegistrationTest` locks the
set). The modules live in the feature folders under `LobbyServer2/LobbyServer/`:

- **`LoginModule`**: `RegisterGameClientRequest` (session registration, the ready
  notification with the queue status, patch notes, then `OnPlayerReady`).
- **`AccountModule`**: options, keybinds, region, UI state, dev tag, banner/title/ribbon
  selection, account status, RAF stubs, the player's match data.
- **`CharacterModule`**: `PlayerInfoUpdateRequest` (character, loadouts, game type, and the
  ready state, passed to `MatchmakingModule.SetContextualReadyState`, which decides between
  joining the queue, readying in a custom game and loading a game) and remote characters.
- **`StoreModule`**: prices and the `Purchase*` handlers. The price and what it buys are one
  write (doc 07, "Changing an account"): a purchase that cannot be saved fails, and the player
  keeps the money.
- **`GroupModule`**: invite, join request, confirmation, suggestion, leave, kick, promote,
  the leader's game type; the moves themselves are `GroupManager`'s (doc 06).
- **`MatchmakingModule`**: join/leave queue, sub type selection.
- **`GameLifecycleModule`**: the player's current game; create (practice, tutorial, and
  custom through `CustomGameModule`, once the creator's block is checked), leave, rejoin,
  in-game requests (overcons, GG packs), leaderboard and freelancer stats stubs.
- **`CustomGameModule`**: custom games (doc 04): creating one for `GameLifecycleModule`,
  joining, the owner's settings and teams, invites, the custom game browser. It reaches the
  player's current game through the connection, which forwards to `GameLifecycleModule`.
- **`DraftModule`**: hover/ban/selection/trade requests, passed to
  `DraftController.Hover`/`Ban`/`Select`/`Trade` of the current game (doc 04); the module
  only maps results onto responses.
- **`ChatModule`**: chat and group chat → `ChatManager`.
- **`TelemetryModule`**: client status/error/feedback/performance reports → DAOs + Discord.
- **`FriendModule`**: `FriendUpdateRequest` (add/accept/reject/block/note...) and the
  player's status.
- **`AdminModule`**: admin slash commands.

State pushed to clients goes through `IClientNotifier` or the connection's own
callbacks (`SendGameInfoNotifications`, `BroadcastRefreshFriendList`,
`BroadcastRefreshGroup`, `SendSystemMessage`, ...).

## Observations

- `LobbyServerProtocol` used to mix transport identity with player domain logic and
  fan-out to other players. The domain logic is in the modules now; what the connection
  still carries beyond transport is the refresh and game callbacks other code calls on it
  through `IClientConnection` (a wide interface; doc 12, B4).
- `HandleClose` cleans up for three subsystems inline (game, custom game invites, session;
  the group follows from the session's end). The game and invite cleanup runs even when the
  closing socket is an old one whose session a newer connection has taken over, on
  purpose: the old connection's state is cleaned up when it closes (doc 12, B9). The
  invites are dropped by account, so a late close also drops the new session's; dropping
  a session's invites when the session ends would fix that.
- Cross-links are pervasive: `LobbyServerProtocol` and the managers call each other in both
  directions. The connection and its modules reach the session, group, game and matchmaking
  managers through injected interfaces, `CustomGameManager` as an injected instance (the
  managers that are still static, statically); the managers reach connections through
  `SessionManager.GetClientConnection`, which returns `IClientConnection`.
- `SessionManager.Broadcast` delegates to *any* live connection's `Broadcast` because the
  broadcast registry lives in the connection base class — a smell worth fixing.
