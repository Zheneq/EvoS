# 11 – Testing

## Infrastructure (`Tests/`)

- xUnit; `Tests/Lib/EvosTest.cs` base class wires log4net output into xUnit's
  `ITestOutputHelper` through `TestOutputAppender` (with careful once-only
  `XmlConfigurator.Configure` and appender teardown, which used to be racy). The known
  flaky tests are fixed, so a suite failure is a real regression; Mongo DAO timeouts
  usually mean a full disk. An API server built in a test (`ApiServer.Build`) leaves
  log4net's configuration alone; configuring it again would detach every test's appender
  (`ServiceApiServerTest` checks it).
- `Tests/Lib/TestAccountHelper.cs` — account fixtures.
- `Tests/Lib/TestIds.cs` — the one source of account ids for tests that share the account
  store or the global managers: `Next()` from a counter, `Next(count)` for a block in
  increasing order. Ids start above `int.MaxValue` and have ten digits, so no two tests
  share one and one id is never part of another in a log line. Tests with registries of
  their own may keep small fixed ids (1, 2, 1001, ...).
- `Tests/Lib/CapturingRegistry.cs` — an `IHandlerRegistry` that keeps what a module
  registers; `Dispatch(message)` calls the handler (and throws when there is none). What
  the module tests send their requests through.
- `Tests/Lib/TestGames.cs` — what the `PvpGame` test subclasses set up: `PvpGameInfo`
  (PvP, a process code of its own, an optional status), `AddProxies` (characters a player
  controls besides their own), `AddNpcBot`.
- `Tests/Lib/RecordingClientConnection.cs` — fake `IClientConnection` that records what a
  module sends; what the module tests are built on.
- `Tests/Lib/TestLobby.cs` — the one place tests construct connections (`Connect`), lobby
  modules (one factory per module) and `LobbyServerProtocol` (`Protocol`), and reach the
  managers (`Sessions`, `Groups`, `Servers`, `Games`, `Matchmaking`, `Penalties`) and the notifier
  (`Notifier`, which is `ClientNotifier.Ambient` for now, so a `ClientNotifierScope` still
  records what the modules send). `Availability`, the per-player blocks, is the lobby's own, so
  that no other test sees a block a test sets; only the modules it builds ask it. The shared
  `Matchmaking` has a block manager of its own, so a block set through `TestLobby` does not
  reach the queue (`AddGroupToQueue`, `TryTakeGroups`, the unqueue on `GamesBlocked`): a test
  of those builds its own matchmaking manager with the block manager it blocks through, as
  `MatchmakingManagerTest` does. This goes with the per-test graph. `LogIn(accountId)` logs a player in the way the
  directory server and `LoginModule` do (`CreateSession`, then `OnPlayerConnect` with the
  session's token) and returns the connection; an overload takes another session
  registry (a test's own manager or container). A constructor
  change touches this file, not the tests. Test classes keep one per test
  (`private readonly TestLobby _lobby = new();`). For now its services are the shared
  static `X.Instance`s; it becomes a fresh graph per test as the managers are converted
  (doc 12, Stage 3c).
- `Tests/Lib/RecordingClientNotifier.cs` — fake `IClientNotifier`, passed to a converted
  manager's constructor, or installed for the duration of a test with `ClientNotifierScope`
  for the shared ones. `ClearRecorded` forgets what a test's setup sent.
- `Tests/Lib/FakeSessionRegistry.cs` — fake `ISessionRegistry` for a manager built by the
  test: `StartSession` raises `OnSessionStarting` and registers a
  `RecordingClientConnection`, or any connection the test passes in; `Attach` registers a
  connection without raising the event (for setting up an online player in a given group
  state); `GetClientConnection`/`GetOnlinePlayers`/`GetOnlinePlayerByHandleOrUsername` read
  those (the last by the connection's handle and user name); `EndSession` unregisters the
  connection and raises `OnSessionEnded`, and `OnPlayerDisconnect` does that only for the
  connection that holds the session (where the session manager compares tokens). The rest
  throws.
- `Tests/Lib/FakeServerPool.cs` — fake `IServerPool` for a matchmaking queue built by the
  test: `IsAnyServerAvailable` returns `Available` (false until set), or throws once after
  `FailNextCheck` is set (a broken pool), and runs `OnNextCheck` once before it answers; the
  rest throws.
- `Tests/Lib/IdleQueueHost.cs` — an `IQueueHost` (internal, which Moq cannot proxy) for a
  matchmaking queue a test builds only for its sub types: it never starts a game.
- `Tests/Lib/EventGame.cs` — a `PvpGame(null)` that runs nothing, as a fake
  `IMatchmakingManager.StartGame` returns it to a match event: left in `FreelancerSelecting`
  on a test map; the test sets its status and plays its end (`End` with a result, or none for
  an abrupt end; `Cancel` for a match called off).
- `Tests/Lib/FakeDraftHost.cs` — fake `IDraftHost`: a roster to fill in, settable game
  state, and a record of draft snapshots and match cancellations. A `DraftController` is
  built directly over it, without a `Game`. Tests put a controller in a sub-phase with
  `OpenSubPhaseForTest` and read its state with `GetStateForTest` (a copy taken under the
  draft's lock).
- `Tests/Lib/LogCapture.cs` — records everything logged, from every thread, while open;
  `ErrorsAbout(ids)` returns the errors that mention the given accounts, `WarningsAbout(ids)`
  the warnings and errors, `Errors()` all errors (filter them by something unique). Other classes log at the same time, so use account ids from
  `TestIds`.
- `Tests/Lib/GroupInvariants.cs` — `AssertConsistent`: every online player is in exactly
  one group and `GetGroupID` agrees with the groups' members.
- `Tests/Lib/ClosingWebSocket.cs` — a websocket the client closes at once:
  `RunConnection` over it runs a connection's open and close handlers, as for a client
  that connects and goes away.
- `Tests/Lib/ScriptedWebSocket.cs` — a websocket over which the client sends the given
  messages (serialized as on the wire), then closes it: `RunConnection` over it handles
  them through the connection's real receive loop and dispatch.
- `Tests/Lib/RecordingWebSocket.cs` — a websocket that stays open until the client closes
  it, keeping what is sent over it, deserialized: a connection's `RunConnection` over it
  returns at once, and what the connection sends can be read back.
- `Tests/DataAccess/DbTestFramework.cs` — harness for DAO tests (Mongo-backed DAOs and
  cached decorators).
- `Tests/Architecture/` — the ratchet tests for the rules of doc 12, section F, and two
  helpers. `IlCalls` reads method bodies without a package (over
  `MethodBody.GetILAsByteArray()` and `OpCodes`): `Of(method)` gives the methods a body
  calls, creates objects with or makes delegates of, and the static fields it reads or
  writes; `WithOpCodes` adds the instruction (to tell a call from a delegate);
  `MethodsOf(type)` includes static constructors and nested types, where lambdas, async
  methods and iterators live. `Ratchet.Check(found, allowed)` compares what a test found
  with its allowlist.

  The convention: each test keeps today's violations as an allowlist in its own file,
  one line per member (or class and member called), in the form its failure message
  prints, so the lines can be pasted. It fails on a violation not on the list (new debt)
  and on a listed one the code no longer has, so the list shrinks with the code and a
  refactoring step shows up as deleted lines. Adding a line needs a reason in the review.
  Each test proves on a fixture type that it detects every kind of violation and skips
  the exempt ones; the tests whose subjects come from the container also check that the
  subject list holds a known class, so a scan that finds nothing cannot pass by accident.

## What is covered

| Test | Target | Enabler |
|------|--------|---------|
| `StoreModuleTest`, `AccountModuleTest`, `TelemetryModuleTest`, `FriendModuleTest`, `GroupModuleTest`, `MatchmakingModuleTest`, `CharacterModuleTest`, `GameLifecycleModuleTest` | lobby handler modules (doc 03) | module from `TestLobby` over a `RecordingClientConnection`, mock DAO mode. `GroupModuleTest`'s kick tests (the kicked player moves to a solo group and the others are told once; a player now in another group is not kicked) and its block tests build the module over a `GroupManager` of their own with `FakeSessionRegistry` and `RecordingClientNotifier`; its tests of another player going offline mid-handler (an invitee, a join request's friend or their leader, a member's suggestion to the leader, an inviter answered) build it over Moq session and group registries set up in the state a disconnect leaves for a moment (connection gone and group not yet, or the reverse), with the invitee logged in to the global session manager, where `InviteRules` looks them up. Per-player blocks (`GameTypeAvailabilityManager`): per handler that asks, a blocked player gets the failed response and system message and nothing changes, a member's block fails the leader's queue join request, an invite or join request accepted by a blocked player, or after its sender was blocked, leaves both groups as they were and tells the other player why, and blocks on other flags refuse nothing (`TestLobby.Availability`, an instance per `TestLobby`, or one of the test's own) |
| `LoginModuleTest` | the queue status in the login's ready notification: the lobby's, and with a block set before the login, the block shown; the connection made ready (`OnPlayerReady`) only after the ready notification is sent, and not after a rejected registration | a login through `LoginModule` on the global session registry, an account in `DB.Get()`, `TestLobby.Availability` |
| `GameTypeAvailabilityManagerTest` | blocks and reasons by flag, replacing a source's block, two sources on an account, unblocking the last; adding only for a source with no block and replacing only one that has one, a refused one changing, sending and raising nothing; unblocking a missing block returns false and logs no error; the queue status with every game type inactive under Games (Tutorial included), as usual under GroupManagement, and not shown to another account; a Solo entry with nothing to play in it, blocked or not; the queue status sent on a change of Games (also when a block replaces one that covered them), not for GroupManagement, not to an offline account; `GamesBlocked` raised once a Games block is set, not for GroupManagement or an unblock, and a handler that throws logged with the others still run; parallel block and unblock lose no block | own instance per test over a `RecordingClientNotifier`, accounts from `TestIds` (it reads the errors logged about them); the repository's game types |
| `GameEndedTest` | the real `Game.OnGameEnded` on a 1v1 game that ends with a summary: `OnGameFinished` once with the summary set, a throwing handler does not stop the penalty pass or the other handlers, Elo updated, and unchanged with `SkipEloUpdate`; the results sent before the Elo update (no GG window) and `StopTime` counted from the end, not from after a slow Elo update (a slow handler stands in for it); each player's history entry keeps the sub type they queued for, while the game is recorded as its own; an unrated game (`SkipEloUpdate`) is in the history as an unrated one of each player's sub type (`MatchEntry.UnratedSubType`), not found for the sub type itself; the reports not waited for: one that never finishes or fails does not keep the game from terminating; a history save that fails does not stop Elo, the event, the pardons or the termination, nor does a pardon pass that fails (a throwing `OnPardon` subscriber) the termination; `OnGameFinished` once with no summary for a cancelled match and for the lobby shutting down (before `Stopped`), and not again at shutdown for a game that has ended; at shutdown, not for a custom game in its lobby, but for one in character select | an `EndingGame : PvpGame(null)` filled through the real `FillTeam`, the results parked on an infinite GG window unless a test shortens it (`GGDelay`), the shutdown on an infinite delay unless a test shortens it (`ShutdownDelay`), the reports (Trust War, stats, Discord) replaced by a task the test sets (`SendReports`), the match history by a DAO the test sets (`History`; a `FailingMatchHistoryDao` whose `Save` throws), `Terminate` counted; the players' `RecordingClientConnection`s kept per test; players logged in to the global session registry, accounts in `DB.Get()`, the global matchmaking and penalty managers; `ClientNotifierScope` |
| `StartFlowTest` | a start flow that throws, PvP (`PvpGame.StartGameAsync`) or custom game (`StartCustomGameAsync`): the returned task does not fault, the error is logged, the match is cancelled where it threw (still `FreelancerSelecting`), `OnGameFinished` is raised once and the other player is unassigned; a PvP start with a player offline as the teams are filled is called off by the time the call returns, as `IMatchmakingManager.StartGame` relies on | a player's `RecordingClientConnection` throws from `OnGameAssigned` (`GameAssignedHook`), right after both flows set `FreelancerSelecting`; a `StartingGame : PvpGame(null)` with a server address and process code of its own, a sub type with one map; a custom game made by a logged-in owner in a group, the other player added with `Join`; players logged in to the global session registry, accounts in `DB.Get()`; `ClientNotifierScope`, `LogCapture` |
| `FillTeamTest` | the characters `FillTeam` gives a player and their proxies: a queue player's last characters with a full, short (a picked one, not `PendingWillFill`) or empty remote list, will fill; given characters played as given; placeholders fall back to the account's | a `FillingGame : PvpGame(null)` with one team and no bots; players logged in to the global session registry, accounts made by `CharacterManager.GetPersistedCharacterData` in `DB.Get()` |
| `LobbyHandlerRegistrationTest` | the set of message types the lobby handles (wire contract snapshot) | `TestLobby.Protocol()`: `LobbyServerProtocol` constructed without a socket |
| `LobbyServerProtocolSessionGuardTest` | a connection's messages are handled while it holds its account's session, dropped once a newer connection holds it and before it registers, except the registration itself | own `LobbyServerProtocol` per test over a `ScriptedWebSocket`, Moq session registry and matchmaking manager, a `GroupManager` of its own |
| `StatusControllerTest` | the admin and public status handlers list the online players (with their connection's status) and their group, or one group each | the first test of an API handler: called directly with a `FakeSessionRegistry`, a real `GroupManager` over it, an in-memory `AccountDao` and Moq server pool, game registry and matchmaking manager with empty lists; the `IResult` unwrapped as `JsonHttpResult<Status>` |
| `GameTypeBlockControllerTest` | the admin block handlers: listing a player's blocks; adding, refused with a 409 for a source the player has a block from; editing and lifting, a 404 for a block that is gone, setting nothing; a 400 for a blank source or reason or unknown flags; a 404 for an unknown player; a 401 without the admin's identity | called directly with a `GameTypeAvailabilityManager` of its own over a `RecordingClientNotifier`, an in-memory `AccountDao` and a hand-made admin `ClaimsPrincipal` |
| `MatchEventManagerTest` | match events (doc 05): creating one (the teams as given, asymmetric sub types for players given several characters, a control-all-bots sub type; refused for no name, a sub type that is not a base one of the PvP queue, an empty team, a player twice or unknown, an unplayable character, more characters than any asymmetric sub type has, a character twice in a team but not across teams, a team that does not fill the sub type, a player in another event); activating (blocks from the event's source, each team grouped under its first player, an outsider left out, a team's group kept, an offline captain or team grouped as they log in, a player who logs in again put back, none for a Pending or finished event); each operation refused in a state that does not allow it, and a finished event finished again leaving a newer one's blocks and players alone; the characters selected at activation and again at a start (saved to the account, the client told, nothing for one already selected); starting a match (the teams in order, the sub types cloned, unrated, the map passed on or refused, refused for a player offline or in a game by their connection or the registry, no game server, a match called off as it starts); a match's live status and its end as a win, a tie, no result with or without a summary, or called off, the event Active again; cancelling while a match is played ending the game with no result (the game server's tie then taken for none); completing refused while a match is played; a player logging in during a match put back in the team's group; a finished event listed for a day | a manager of its own per test over a real `GroupManager` on a `FakeSessionRegistry`, a real `GameTypeAvailabilityManager`, a PvP `MatchmakingQueue` on the repository's sub types (`IdleQueueHost`), in-memory accounts recording saves, a `RecordingClientNotifier`, a `FakeTimeProvider` and a Moq game registry; a Moq `IMatchmakingManager.StartGame` returns an `EventGame` (`Tests/Lib`: a `PvpGame(null)` that runs nothing, whose start and end the test plays) and records what it was given |
| `MatchEventControllerTest` | the admin event handlers: creating (the event as answered, players' sub types and characters by name), characters only by their exact names (not a number, another case, padded or several), an unplayable one refused; listing and reading; activating, starting (with no body, a blank map, a map of the pool or a map not of it), completing and cancelling answered with the event; each refusal kind answered 400, 404 or 409 with its kind in the body; the sub types with their teams, character counts and maps, no asymmetric ones | called directly with a `MatchEventManager` of its own over the same kind of fakes as `MatchEventManagerTest` and a hand-made admin `ClaimsPrincipal` |
| `ServiceTokenManagerTest` | service tokens (doc 09, "Service API"): creating one (the name and description trimmed, the scopes once each in order, the lifetime, the longest by default; refused for no name, no scope or an unknown one, a lifetime out of range, storing nothing) and its JWT authenticating; refused: not a JWT, a token not stored, a JWT signed with another secret, an expired token (not a second before), a revoked one; revoking (once; an unknown token); renewing (the same token with a new secret, lasting its lifetime from then, never longer than tokens may last now; the JWT before refused; refused for a token not renewable, revoked or expired, or a JWT renewed before; `Superseded` when another request renews or revokes it between the check and the write) | own instance over an in-memory `ServiceTokenDao` and a `FakeTimeProvider`, which the JWTs' lifetimes are checked against too; a DAO decorator runs the other request just before the renewal's write |
| `ServiceTokenControllerTest` | the admin token handlers: the list with every scope and the longest lifetime; creating, answered with the token (the admin's handle) and a JWT that authenticates; scopes only by their exact names (not a number, another case, padded or several); the manager's refusals answered 400, 404 or 409 with the kind; revoking answered with the token revoked (by whom); a 401 without the admin's identity | called directly with a `ServiceTokenManager` of its own, an in-memory `AccountDao` and hand-made admin `ClaimsPrincipal`s |
| `ServiceApiLobbyControllerTest` | the service API's player lookups: by account id and by handle (the user name, any case, any number after `#`), as the public status shows a player online or not; a 404 for no such player; the batch in the order asked, each once, unknown ids left out, up to 100, a 400 for none or more | called directly with an in-memory `LoginDao` and `AccountDao` and a `FakeSessionRegistry` |
| `ServiceApiServerTest` | the service API server as it runs: a 401 with `WWW-Authenticate: Bearer` for no token, a malformed one or a revoked one, on a route that says nothing too; a 403 for a token without the route's scope, the lobby routes' included; the calling token; a renewal (a new JWT, the one before refused), and a 403 for a token not renewable; the OpenAPI document and the reference page for anyone; building a server leaves log4net's appenders alone | `ServiceApiServer.Build` over a lobby container with in-memory DAOs (`LobbyServices.Activate`), with a route of the test's own per scope and one with nothing said, started on `127.0.0.1:0` and called with an `HttpClient` |
| `LobbyShutdownTest` | `WaitForGamesToEnd` pauses matchmaking and custom games and `None` resumes them (not after another kind of shutdown); `Now` stops the directory server, the games, the sessions and the app in that order, and a step that throws is logged and the others still run; the last session ending, or the last running game unregistered (lobby-phase and stopped games do not count), stops the server; the stop queued when the last session ends does nothing if the shutdown was called off or a player came back before it ran; a wait requested with nobody online, or with no game running (after pausing the queue), stops at once; stopping the games does not start the stop again | own instance over `FakeSessionRegistry` (it counts `NotifyServerShutdown`), a Moq game registry the test raises `OnGameUnregistered` on, a Moq matchmaking manager, recording host callbacks; `HoldQueuedWork` replaces the internal `RunLater` hook so that a test runs the queued stop when it chooses; in `ClientNotifierSeam` because it switches the static `CustomGameManager.Enabled` |
| `GameManagerTest` | `CollectMetrics` sets the per-sub-type and `Total` children of the games gauge without throwing | own `GameManager` over Moq pool and penalty manager, one registered `PvpGame` test subclass with a selected sub type |
| `PeriodicServiceTest` | a `PeriodicService` runs at start and once per period, keeps running after a run throws (and logs it), and stops when the host stops it | counting subclass on a `FakeTimeProvider`; each run releases a semaphore the test waits on |
| `LobbyBackgroundServicesTest` | one run of `MatchmakingService` updates the queues; one of `ServerStatisticsService` counts logins in the last day, week, month and ever | Moq matchmaking manager; an in-memory `AccountDao` with accounts at different `LastLogin`s and a `FakeTimeProvider` (the group request expiry service is in `GroupManagerTest`) |
| `GameServerKeyManagerTest` | approve completes a held-pending connection, reject declines or revokes (and disconnects the servers on the key through the pool), a key in use while pending or by another server in the pool, address pinning; the admin messages (a new key pending, an approved key from another address held pending again, none for a known approved key); `FirstSeenAt`, `LastConnectedAt` and `ApprovedAt` from the clock | own instance over `FakeServerPool` (it answers `HasOtherServerWithFingerprint` and records `DisconnectByFingerprint`), an in-memory `GameServerKeyDao` and a `FakeTimeProvider` |
| `BridgeRegistrationTest` | a game server connection joins the pool once however many times its registration completes, and its close takes it out of the pool and the pending keys | `BridgeServerProtocol` without a socket over a `ServerManager` of its own and a Moq `IGameServerKeys`; the close through `RunConnection` over a `ClosingWebSocket` |
| `ConcreteConnectionUsageTest` | no field, property, parameter or return type outside `LobbyServer/Session` mentions `LobbyServerProtocol` (doc 12, B4); locals are not visible to it | reflection over the `CentralServer` assembly, with a fixture type that proves each kind of mention is found |
| `StaticStateRatchetTest` | no new static state in `CentralServer`: every static field (constants, loggers, Prometheus metrics and readonly fields of primitive, enum, `string`, `decimal`, `DateTime`, `TimeSpan`, `Guid`, `Regex` and delegate types aside; auto-properties and field-like events under their own names) and every static `Instance`, `Get()` or `GetInstance()` | reflection; compiler-generated and source-generated types skipped |
| `AsyncVoidRatchetTest` | no new `async void` method, lambda or local function in `CentralServer` (the last two listed under the method they are written in) | reflection (`AsyncStateMachineAttribute`) over `IlCalls.MethodsOf` |
| `InjectedClassPurityTest` | the implementation types `AddLobbyServices` registers and every `ILobbyModule` call no `DB.Get()`, `DateTime`/`DateTimeOffset` `Now`/`UtcNow` or `Task.Delay`, in their own code, lambdas and nested types; static constructors (the pre-initialized `Instance`s) exempt; the allowlist names the classes not yet clean | IL scan over the descriptors of a fresh `ServiceCollection().AddLobbyServices()` that have an implementation type |
| `ConstructorSubscriberTest` | a `CentralServer` class whose constructor subscribes to an event declared in `CentralServer` or `EvoS.Framework` (directly or through its own methods the constructor calls; not in the handlers it passes) is a singleton in `AddLobbyServices`; none listed | IL scan following `call`/`callvirt`, not `ldftn`; checks that `GroupManager`'s two subscriptions are seen |
| `MetricsCallbackTest` | only `LobbyMetrics` calls `AddBeforeCollectCallback`, in `CentralServer`, `EvoS.Framework` and `EvoS.DirectoryServer` | IL scan, lambdas included |
| `NamespaceRatchetTest` | `EvoS.Framework` declares no type under `CentralServer` or `EvoS.DirectoryServer` (the types listed are in doc 08), `CentralServer` none under `EvoS` (`LobbyConfiguration`); the global namespace and the game's own namespaces are left alone | reflection, one line per type |
| `IlCallsTest`, `RatchetTest` | the IL reader: each kind of use, lambda and async bodies in nested types, static initializers, a call told from a delegate creation, operands of every size (constants made of bytes that are no opcode, so a wrong size fails instead of drifting back into step), every method of `CentralServer` and `EvoS.Framework` read without error; the allowlist comparison and its message | fixture types |
| `InviteRulesTest` | checks shared by group and custom game invites | static rules, `RecordingClientConnection` |
| `CustomGameInvitesTest` | pending invite bookkeeping | plain instance class |
| `CustomGameManagerTest` | joining as invitee / spectator fallback, invite cleanup | static manager, `ClientNotifierScope` |
| `CustomGameLeaveTest` | a player leaving a custom game through `LeaveGameRequest` (`DisconnectPlayer`) or a closing socket: in character select, loadout selection or launching the game is cancelled (the leaver stays in the roster, the others are unassigned with no result, `OnGameFinished` once), the owner included; a spectator, the owner too, is taken out of the roster, the others get the game info without them and the game goes on; in its lobby a player is taken out and the owner disperses it (`OwnerLeft`, no `OnGameFinished`); once launched nothing changes | a 1v1 `CustomGame` with a spectator and no server, its status set by hand, the others added with `Join` (an owner who spectates moved to `Team.Spectator` first); players logged in to the global session registry with `CurrentGame` set, accounts in `DB.Get()`, the owner's group in the global group registry; `ClientNotifierScope` |
| `CustomGameDraftTest` | a custom game's draft slots (`IDraftHost.Roster`): team A's, then team B's, no spectator, from a roster that lists the humans first (team A, team B, the spectator), then the bots | a `CustomGame` set up through `UpdateGameInfo` as the owner's client sends it; accounts in `DB.Get()`, the owner's group in the global group registry; `ClientNotifierScope` |
| `PracticeManagerTest` | character checks before a practice game starts | static manager, mock DAO mode |
| `DraftPhasesTest` | draft phase order for regular, no-ban and multilancer rosters | pure static `DraftController.GetDraftPhases` |
| `DraftBotPickTest`, `DraftTradeTest` | bot picks on deck, trading slot resolution | `DraftController` over `FakeDraftHost` with hand-built roster and draft state |
| `DraftControllerTest` | sub-phase timing (full timeout for humans, 5 s for bots, lock-in and match cancellation end the wait, time left in snapshots); `Hover`/`Ban`/`Select`/`Trade` cases; full runs (everyone locks in, only bots, no bans, `ControlAllBots`, AFK pick, hover auto-locked, hover auto-locked for the right slot when `PlayerId`s do not follow positions, as in a custom game, disconnect, unknown bot); concurrency: requests after a sub-phase closed (the draft held between sub-phases by a `FakeDraftHost` hook), two lock-ins of one character at once, hovers while the draft moves on; a few tests pin current behavior that may be wrong (see doc 12, B9) | `DraftController` over `FakeDraftHost` and a `FakeTimeProvider` that counts the draft's waits, so a test knows when the draft has set up the next sub-phase |
| `DraftModuleTest` | draft requests: response type and content per result, not drafting, wrong phase | module from `TestLobby` over `RecordingClientConnection` + `TestGame : PvpGame(null)` with a controller attached (the module needs a `Game` for `CurrentGame`) |
| `CharacterSelectionTest` | `CharacterRules`, character updates per game status | `TestGame : PvpGame(null)` |
| `QueuePenaltyManagerTest` | penalty escalation, parole and pardon arithmetic, the enforcement grace | pure `internal static` `EvaluatePenalty`/`IsQueueBlocked` |
| `QueuePenaltyClockTest` | a block runs out at its timeout; the remaining time in the blocked message; a second offense escalates only while the first is on parole; `QueueBlockApplied` raised for a block, not for a pardon; `IsBlockedFromQueue` for the blocked game type only, until the timeout | own `QueuePenaltyManager` per test on a `FakeTimeProvider`, an in-memory `AccountDao` of its own (`DB.CreateInMemory()`), a mocked group registry (no groups) and a `RecordingClientNotifier`; a `LeftMatch : PvpGame(null)`; no collection |
| `QueuePriorityManagerTest` | credits: group queue time, missing member, expiry after the requeue window, consume | own `QueuePriorityManager` per test on a `FakeTimeProvider` |
| `GameRegistryReconnectTest` | a reconnecting game server re-attaches to its game; first connections and unknown process codes leave games alone | fresh `ServerManager` + `GameManager(pool, mocked penalties)` pair, `BridgeServerProtocol` without a socket |
| `QueuePenaltyIssueTest` | when leavers are penalized and pardoned | `TestGame : PvpGame(null)` driven through protected members (`OnStatusUpdate`, `CancelMatch`, setters), the global penalty manager through `TestLobby.Penalties`, mock DAO mode, `ClientNotifierScope` |
| `TrustWarManagerTest` | who earns points (proxies, bots) | `TestGame : PvpGame`, `ClientNotifierScope` |
| `GroupManagerTest` | session start (one solo group; a reconnect leaves the old group), session end (the player leaves the group, the others are told, the requested sub types are forgotten; a second end does nothing), create/join/leave/kick/promote with the system messages each member gets, leader succession, disbanding, a kick into a solo group with the group's game type (and not from a group the player has left), joining a full group or one disbanded after the invite; `OnMembersChanged` raised once per join (and once for the group left), session end (including the one that empties the group) and promotion; group requests: pop once, expiry on pop and through `PingGroupRequests` with each message, a request still valid at the end of the 10 s padding after its expiration time and expired one tick later; `GetGroupInfo` solo, as a member (ready and in-game flags) and without a group; broadcast fan-out | own `GroupManager` per test over `FakeSessionRegistry`, `RecordingClientNotifier`, a `FakeTimeProvider` and an in-memory `AccountDao` of its own (`DB.CreateInMemory()`); no collection. Messages are checked by term, because `GroupMessages` looks handles up in the global DB |
| `GroupManagerConnectionTest` | group changes with real connection callbacks: join, leave to a solo group, kick, a session starting while the previous connection is still registered, the last but one member leaving, a member leaving a group whose others are ready (each of them is last told that no one is ready), a player still logging in joining a group (no group update until `OnPlayerReady`, then one with the group as it is then), a disconnect (the player leaves the group), and the socket of a replaced connection closing (the player stays in their group; the game that connection was in is still told they left the lobby, and the account's custom game invites are dropped). After each: no exception, no error logged about the test's players, every online player in exactly one group, `GetGroupID` agreeing with the groups' members. The only test that runs `LobbyServerProtocol`'s group callbacks (its group refresh looks the group up again) | own `GroupManager` per test over `FakeSessionRegistry`, the real `SessionManagerClientNotifier`, and real `LobbyServerProtocol`s without a socket (Moq game registry, matchmaking manager and penalty manager), made ready with `FakeSessionRegistry.OnPlayerReady` once registered, as a login does. A test that checks what the connections send runs them over `RecordingWebSocket`s, closed in `DisposeAsync`. A disconnect runs `RunConnection` over a `ClosingWebSocket`, so `HandleClose` runs as in production. Accounts in the global DB with ids from `TestIds`, so the logged-error check sees only its own players. Setup groups are formed offline and the connections attached afterwards, so each test fails at its own action, not in setup |
| `GroupManagerInvariantTest` | with a notifier that looks the player's group up from every method (the worst case for re-entry): join, leave to a solo group, kick, a failed join (full group, disbanded group), a session starting in a group. Each throws nothing, the fallback in `GetPlayerGroup` never runs, every lookup finds a group the player is still in when the change is complete, and the groups are consistent. The fallback itself: an online player without a group gets a solo group with the default game type, once. Lookups from another thread during 2000 moves never need the fallback | own `GroupManager` per test over `FakeSessionRegistry` and a private lookup notifier; the concurrency test uses its own manager with a `RecordingClientNotifier`. Accounts in the global DB with ids from `TestIds`; the log check looks only for the fallback's message, because a failed join logs an error about the player too. Run the concurrency test many times after changing the group manager's locking (it caught the old gap in `CreateGroup` between leaving and joining) |
| `LobbyServicesTest` | the container builds `LobbyServerProtocol` (so everything a connection needs) and the queue priority manager, and a login through the container's session registry creates exactly one group, in the container's group registry; after `LobbyServices.Activate`, a login before anything resolved the group registry gets a group, and without it gets none; `AddLobbyServicesFrom` hands out the lobby's instances, registered as instances (no factory, so a second container never disposes them) | own `ServiceCollection().AddLobbyServices()`, static instances not bound. Its `MatchmakingManager` loads sub types while other test classes build the static one, which is how the `GameModeManager` race below was found |
| `ClientNotifierTest` | `ClientNotifier.Ambient` reaches the notifier a `ClientNotifierScope` installed after it was captured, and the default one after the scope; the default notifier is a no-op for offline accounts | `ClientNotifierScope`; `SessionManagerClientNotifier` over `TestLobby.Sessions` |
| `MatchmakingQueueTest` | `AddGroup` stamps the clock's time, or the credited one when every member holds a priority credit (consuming them; a partial set is left alone), asks the host to filter sub types, and keeps the time of a group already queued; `RemoveGroup`/`IsQueued`/player counts per sub type, and the host told once per removed group; `Update` starts one game for the group that queued first and dequeues only it, telling the host it left the queue before asking it to start the game, and starts nothing with no server or a disabled host, or when the matched group is disbanded while the matchmakers work (a one-shot hook on the next account read disbands it after the queue has read the queued groups), when a group of the match leaves the queue just before it starts (the other stays queued, not told it left; a hook on the match start's server check) or when a player in it is blocked from games or the queue (the host's `BlockedFromMatch`); a sub type without a matchmaker is skipped with one error over two updates while the others still match (the matchmaker removed by reflection); `FilterSubTypeMask` for groups (sub types not allowed for groups, the Coop fallback keeping the play-alone choice) and asymmetric sub types (VIP only, read through the injected `AccountDao`); `Update` hands the host each team shuffled; `FindAsymmetricDescriptor` by base sub type and character count, none for other counts, bases or queues; `RegisterAsymmetricSubType` ignores an entry named like its base or another sub type, based on an asymmetric sub type or on one with bots, with the base and number of characters of one before it, controlling fewer than 2 characters or more than a team holds, or with no name (a null entry too), with one error when registered twice, and registers one controlling a whole team; `CollectMetrics` sets the queue size gauge per sub type and in total | own queue per test with a private recording `IQueueHost`, a real `GroupManager` over `FakeSessionRegistry`, `FakeServerPool`, a real `QueuePriorityManager`, an in-memory `AccountDao` of its own (`DB.CreateInMemory()`, behind the read hook) and a `FakeTimeProvider`; the repository's sub type files (copied to the test output), looked up by name; no collection |
| `MatchmakingManagerTest` | `AddGroupToQueue` with a member who has a queue penalty or is blocked from games, the leader or another (only the leader is told, with a ready reset), or who gets a queue block while the group is added (it leaves the queue, the members told as on an unqueue), for a game type with no queue (not queued, ready reset) and without (assignment and `QueueConfirmed` with the group's filtered sub types to every member, friend lists marked); `RemoveGroupFromQueue` (cleared assignment, refresh, friend lists; nothing when not queued); a queued group leaves the queue when a player joins, a member leaves, the leader promotes a member (which also resets the ready state), a member gets a queue penalty block or a Games block (not a GroupManagement one), or its game type changes; `IQueueHost.IsBlockedFromMatch` for a Games block or a queue block for the game type, not a GroupManagement block; `Update` goes on to the other queue when one fails (the server pool fails its first check), logging the failure; `StartGame` with no game server free is null | own manager per test over a real `GroupManager` and a `FakeSessionRegistry` with every player online, an in-memory `AccountDao` (accounts only where the queues update), a Moq `IQueuePenaltyManager` (its `QueueBlockApplied` raised by the test), its own `GameTypeAvailabilityManager`, `FakeServerPool`, `RecordingClientNotifier`; no collection |
| `QueueSelectionStateTest` | game type, ready flags and requested sub type masks kept by the group registry: a member's mask survives being in a group, and one leaving into the group's game type gets their selection for that game type; a game type change applies the leader's selection for it and tells the members once, whether or not the mask changes; the leader's game type is every member's (a member cannot set it) and stays with a player who leaves or is kicked, a session starts with the defaults; ready flags queue and dequeue the group and are cleared by joining, leaving and disconnecting, for online players too and when rejoining the same group; a request to join another game type's queue gives the group that game type (and the sub types selected for it), one for a game type with no queue is rejected without changing it; readying up for Practice, as the client does through `CharacterModule`, leaves the player ready and the group unqueued | global `GroupManager`/`MatchmakingManager`/`SessionManager` through `TestLobby`; players log in with a `RecordingClientConnection` where the leader must be online |
| `SessionManagerTest` | `HasActiveSession`; login: solo group, `OnSessionStarting` before the session is registered, no error logged, relogin leaves the previous group; `CreateSession` keeps the token only with a live game; `OnSessionEnded` on a disconnect, once for a relogin (not again when the old socket closes), once for a reconnect into a live game (same token; the old socket's close keeps the new session and writes no `LastLogout`) and once for `KillSession`, and a handler that throws is logged without stopping the teardown (the other handlers, `LastLogout`, closing the connection, the relogin); `OnSessionStarted` once per login with the connection already registered, raised outside the session lock (a login from another thread completes while a handler runs), not for a rejected login; a handler of it that throws is logged, and the other handlers run and the player is online; `OnSessionReady` once per login, after the connection is made ready, not for a connection a newer login has replaced, and a handler of it that throws is logged without stopping the others; a disconnected session kept for 10 minutes and not a tick longer; a login that never connects stops counting as active after 30 s; `LastLogout` is the clock's time; a ban is enforced until the clock passes it; `CollectMetrics` counts connected players (not those still logging in) per client branch and zeroes a branch nobody uses any more | own instance over an in-memory `AccountDao` and a `FakeTimeProvider` for everything but session starts with groups; the global instance (`TestLobby.Sessions`) for those, because the global `GroupManager` listens to its `OnSessionStarting` |
| `AccountPenaltyExpiryTest` | a ban and a mute cleared when they run out and not a tick before, both by `Refresh`; an unknown account warns and changes nothing; an account without penalties is not saved | own instance over an in-memory `AccountDao` and a `FakeTimeProvider` |
| `EloTest` | `Elo`; confidence and elo changes are both saved through the account updater; a key's confidence counts only the matches played as its sub type (an asymmetric one or its base, whatever the game was recorded as) | delegate-based providers (`EvosDelegates`); the history of the role tests through a `DB.CreateInMemory()` match history |
| `MatchmakerTest` | `MatchmakerRanked` | ctor-injected `AccountDao` + config `Func` |
| `AsymmetricSubTypeTest`, `GameSubTypeJsonTest`, `QueueRequirementMinClientVersionTest`, `QueueRequirementProtocolDependentTest` | sub type config loading, queue requirements | pure / JSON round trips |
| `ProtocolPatcherTest` | every message carrying requirements is patched; shared objects are not mutated | pure, reflection over message types |
| `LoginManagerTest`, `PatchAccountDataTest`, `InventoryManagerTest` | registration/login rules, account patching on login, unlock lists | mock DAO mode |
| `EvosAuthTest`, `AuthTicketTest`, `GameServerAuthTest` | JWT/ticket/game-server auth | mostly pure crypto/logic |
| `EvosConfigurationTest` | startup validation | internal overloads taking values |
| `LogRedactionTest` | log masking | pure |
| `LobbyServerUtilsTest`, `PersistedAccountDataTest` | the user name in a handle; a character's info from the account (last character by default, or the one given) | pure |
| `Tests/DataAccess/*` | Mongo DAOs (`GameServerKeyMongoDaoTest`, `UserMetadataMongoDaoTest`, `ServiceTokenMongoDaoTest` with its scopes stored by name and its conditional revoke and renew, and the ones below), cached decorators (`MatchHistoryDaoCachedTest`) | `DbTestFramework` |
| `InMemoryDaoTest` | the no-database DAOs keep an account through cache eviction (5,000 others), hand back the instance they were given, count users, find saved matches before and after a time (the admin API's lookup); two `DB.CreateInMemory()` sets and `DB.Get()` share nothing | a set of its own per test |
| `MatchHistoryFindBySubTypeTest` | `MatchHistoryDao.FindBySubType` (the history Elo confidence reads): only the game type and the sub type played asked for (`MatchEntry.SubType`, not the one recorded: an asymmetric match recorded as its base is found for the asymmetric sub type only), newest first, limited; a match behind more than the latest 100 of any kind is found | each case on the Mongo DAO (Mongo2Go) and on a `DB.CreateInMemory()` set; accounts of its own, as the Mongo collection is shared |
| `MongoDaoIndexTest` | a Mongo DAO starting on a collection that exists already creates the indexes it is missing and keeps the ones there, and a second start changes nothing; an index on the same keys under another name fails the start (`IndexOptionsConflict`); `DropIndexIfExists` drops the index on those keys, created by the driver or from the shell (`1.0`) under any name, and leaves the others (the same fields in other directions), and drops nothing when there is no such index | a test DAO on a collection of its own per test (Mongo2Go) |
| `MatchHistoryBackfillTest` | `MatchHistoryMongoDao`'s `MatchEntry.SubType`: filled in at the start for entries saved without it (a PvP match recorded as an asymmetric sub type's base, Deathmatch or ranked custom, or as one of its asymmetric sub types, as a game could be until 2026-11-28, gets the sub type for the player's characters, the base for one character or no actors, and is then recorded as the base; a ControlAllBots sub type or a custom game keep the one recorded; `FindBySubType` then finds them); with none to fill, the start's check scans the `FindBySubType` index and reads no entries, and skips on the index the ones filled in with null (PvP matches from before `SubTypesRecordedSince`, custom games), reading fewer keys than there are of them; `FindBySubType` for an asymmetric sub type rare among the account's matches recorded as its base reads only its own (explain, `executionStats`) | Mongo2Go only; accounts of its own; the only class that leaves entries without the field in the shared collection, its tests one after another |

## What is not covered (and why)

- A game start run end to end: the start flows (`PvpGame.StartGameAsync`,
  `CustomGame.StartCustomGameAsync`) wait on real `Task.Delay`s. `StartFlowTest` covers
  only a flow that throws before the draft and one called off as the teams are filled. A match
  event's match is started on a stand-in game (`EventGame`), never a real start flow.
- `Game` team assembly beyond the characters `FillTeam` gives (bots, anti-social and
  control-all-bots sub types), duplicate resolution, cancellation and finalization beyond
  what the penalty tests and `GameEndedTest` reach.
- Matchmaking beyond the queue and manager tests: ranked PvP and asymmetric matches formed
  through a queue, `MatchmakingManager.StartGameAsync` and `StartGame` beyond no game server
  (they start a `PvpGame`; that a direct call keeps the order of the teams is not tested),
  `MatchParameters.PreselectedMap`.
- `ChatManager`, `ServerManager`/`GameManager` beyond server reconnection,
  `BridgeServerProtocol`, the API controllers but the status, block, event, service token
  and service API handlers (called directly; only the service API's also through their
  routes, by `ServiceApiServerTest`), Discord.
- The admin UI (`evos.admin`), the Events and Service Tokens pages included.
- `SessionManager` beyond the narrow cases above.
- Managers against a real connection, beyond `GroupManagerConnectionTest`. Manager tests
  use `RecordingClientNotifier`, module tests use `RecordingClientConnection`; neither
  calls back into the managers the way `LobbyServerProtocol` does (its group refresh looks
  the group up again), which is how a defect in group joins and leaves (the refresh created
  a second group mid-move) once passed the suite.
  Only group changes are covered with real connections; the matchmaking manager's
  refreshes are not.
- Concurrency of the group manager beyond lookups during moves
  (`GroupManagerInvariantTest`).

## Notes on shared static state in tests

Every `MatchmakingQueue` constructor loads sub types through
`GameModeManager.LoadGameSubTypes`, which records each sub type's bans setting in a static
map (`LocalizedNameToBans`, a `ConcurrentDictionary`: parallel test classes build queues at
the same time, and a plain dictionary once failed `MatchmakingManager`'s type initializer
for the rest of the run). A queue constructor also publishes its labeled metric children in
Prometheus' default registry, which is thread-safe. Tests register no before-collect callbacks (only `LobbyMetrics.Register`
does, at startup). The gauges are process-wide, so a test that reads one calls
`CollectMetrics()` on its own instance, and only one test class collects each gauge
(`SessionManagerTest` the lobby ones, `MatchmakingQueueTest` the Coop queue sizes,
`GameManagerTest` the games gauge, `LobbyBackgroundServicesTest` the audience gauge).

## Known weaknesses of the infrastructure

From reading; none has been seen to fail a run. Most go away with the per-test graph (doc
12, Stage 3).

- **The `ClientNotifierSeam` collection** serializes those classes against
  each other only. A class outside it that makes the shared services notify writes into
  whatever recorder a `ClientNotifierScope` has installed; `RecordingClientNotifier`
  keeps plain lists.
- **Global state changed outside any collection**: `LoginManagerTest` sets the password
  salt in `EvosConfiguration`; `GameLifecycleModuleTest` leaves custom games registered
  in the static `CustomGameManager` and the shared game registry.
- **Mongo starts for every run**: `DbTestFramework` is the assembly's test framework, so
  a run of unit tests alone starts Mongo2Go too.
- **No shared fakes for most managers**: besides `FakeSessionRegistry` and
  `FakeServerPool`, tests use the real `GroupManager`, Moq, or the in-memory DAOs; there is
  no shared fake for `IGroupRegistry`, `IGameRegistry`, `IMatchmakingManager` or
  `IQueuePenaltyManager`.
- **`QueuePenaltyIssueTest.TestGame.End` re-implements `Game.OnGameEnded`** instead of
  calling it, so it can drift from the real code (its comment says so); its time checks bracket the wall clock
  because the shared penalty manager runs on the system clock. `GameEndedTest` shows the real
  method can be called for a game that ends with a summary; one that ends without (the server
  lost) still needs a server there.
- **`TestLobby` cannot be a per-test graph yet.** On a container of its own the modules
  would see the container's registries while `InviteRules`, `CustomGameManager`,
  `FriendManager`, `ChatManager` and the games see `X.Instance`. Test classes that touch
  converted services only could move today: `MatchmakingModuleTest`,
  `CharacterModuleTest`, `QueueSelectionStateTest`, `SessionManagerTest`.

## Root causes of the gaps


1. Static managers with process-wide state and cross-calls. The converted ones
   (`GroupManager`, the queue penalty and priority managers, `MatchmakingManager` with its
   queues, `ServerManager`/`GameManager` for reconnection) are built per test. The rest,
   and every test that goes through `TestLobby`, still share `X.Instance`, so state can
   leak between those tests.
2. `Game` is reachable only by subclassing it and driving protected members, with a null
   server.
3. `DB.Get()` / `EvosConfiguration` / `GameWideData` static access inside business logic.
4. Time (`DateTime.Now/UtcNow`) and `Task.Delay` used directly (start flows, server
   shutdown delays; the draft is on `TimeProvider` now).

Doc 12 addresses these in order: the game's end becomes a component reached through a host
interface (Stage 4b, next, as the draft was in 4a); constructor injection everywhere with a
per-test `TestLobby` graph replacing the shared `Instance`s continues (Stage 3), with the
game factory and the rest of the `Game` split inside it (3d, Stage 4c–4d); scenario tests
that run a whole game come after the static shims are gone (Stage 6).
