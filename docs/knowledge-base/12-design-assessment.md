# 12 – Design Assessment & Refactoring Roadmap

Goal: clearer, more modular, more testable. This doc lists the shortcomings observed in
docs 01–11, why they matter, and a staged refactoring plan that respects the constraint
that this is a live, working emulator (wire compatibility with an unmodifiable client and
game server must be preserved).

Last full review: 2026-11-16 (after Stage 4a and Stage 3a–3c through the matchmaking
manager). That review read the code against this plan; it changed the remaining steps of
Stage 3, the component list of Stage 4 and the order (section E), and added Stages 0 and 6.
Per-step logs of completed work are not kept here; they are in the git history of this
file and of `docs/plans/` (a folder that no longer exists in the working tree). What a
completed step left behind that is still worth knowing is in section G; the resulting
design is described in docs 03–06.

## A. Status at a glance

| Stage | State | What is left |
|-------|-------|--------------|
| 1 – Handler modules | Done | `LobbyServerProtocol` registers no handlers; the draft ones moved to `DraftModule` |
| 2 – `IClientNotifier` | Done | Nothing; the notifier no longer needs the concrete connection type |
| 0 – Cheap wins and test foundation | Done (plans 20–27, 2026-11-16): dead forwarders deleted; ratchet tests for section F; one id source and shared helpers in the tests; in-memory DAOs, all DAOs in the container; `SessionManager` constructor, Session ↔ Admin cut; the hosts get the lobby's services; a shutdown service; three periodic tasks are hosted services | Nothing |
| 3 – De-static the managers | 3a and 3b done; 3c done through item 5 (the matchmaking manager, then the game server key manager and `BridgeServerProtocol`, plan 28): one composition root (`LobbyServices`), no cycles between the converted managers, modules and `LobbyServerProtocol` use injected interfaces only for them, nothing outside `LobbyServer/Session` has `LobbyServerProtocol` in a signature | 85 call sites of the converted managers' static forwarders and `ClientNotifier.Get()` (36 of them in the `Game` family); the leftovers inside converted classes (B1); 3c items 6–8; 3d–3f |
| 4 – Split `Game` | 4a done: the draft is a `DraftController` (state, phase loop, requests, one lock) that reaches the game through `IDraftHost` and waits on an injected `TimeProvider` | 4b–4d, with a changed component list; `Game.cs` is 1,419 lines (was 1,997) |
| 5 – Hygiene | `PatchAccountData` and the temp-account fallback done | Everything else |
| 6 – Scenario tests | Not started | Everything; after 3f |
| `tournaments` (decision 8) | A separate branch. Its plumbing is on this branch (plan 29, part 1, 2026-11-16): `MatchParameters` and the team shuffle in the queue, `Game.OnGameFinished` and `SkipEloUpdate`, the characters a match is started with, `ISessionRegistry.OnSessionStarted`, three small hooks, the per-player blocks service and the handlers that ask it. Nothing on this branch uses them. The branch is rebuilt on top (part 2: its managers static but handed their dependencies, the admin endpoints in `TournamentAdminController`; the old history kept on `tournaments-pre-rebase`), and the five forwarders kept for it are deleted | Rebase it after each later step; convert its managers on the branch (part 3); play a match and an event with a real client on both branches |

Tests: 800 cases, all passing (run of 2026-11-27, after plan 29 part 1 and the rebase on master). New features mostly
came with tests, and the tests show where the seams are still missing: character
selection and penalty tests subclass `PvpGame(null)` to reach protected members
(`CharacterSelectionTest`, `QueuePenaltyIssueTest`), and only group changes are run
against a real connection's callbacks (doc 11); the lack of such a test is how the
join/leave defect in B9 ("Joining or leaving a group threw") got through.

## B. Shortcomings

### B1. Static singletons / global state (highest impact)

Seven managers are instance classes behind interfaces, registered in DI and built from
constructor parameters: `SessionManager`, `GroupManager`, `ServerManager`, `GameManager`,
`MatchmakingManager`, `QueuePenaltyManager`, `QueuePriorityManager`, plus the client
notifier. `GameTypeAvailabilityManager`, which came from `tournaments` as a static class, is
an instance class in the container from the start (plan 29, no interface and no `Instance`);
the other `tournaments` managers (events, the chat bots) are not on this branch and are
converted on theirs (plan 29, part 3). Modules and `LobbyServerProtocol` reach them through injected interfaces. Each
still keeps a static `Instance` and static forwarders for the callers that are not
converted. Call sites outside the tests, counted on 2026-11-16 (after plan 28): 40
`SessionManager.X`, 7 `GroupManager`, 5 `GameManager`, 3 `ServerManager`, 8
`MatchmakingManager`, 4 `QueuePenaltyManager`, 1 `QueuePriorityManager` and 17
`ClientNotifier.Get()` — 85 in all (115 before plan 25; count across line breaks:
`LobbyServerUtils` splits one call before the dot; method groups such as
`.Select(GroupManager.GetGroup)` count too). Who makes them:

- the `Game` family (`Game` 19, `CustomGame` 11, `SoloGame` 5, `CustomGameManager` 1);
- hosts: `CentralServer` 2, `AdminController` 3, `StatusController` 1 (the `Player.Of`
  overload `AdminController` uses), `FriendsTask` 2; `StatusController`'s handlers,
  `UserApiServer` and `DirectoryServer` take the services as parameters since plan 25, the
  other periodic tasks are hosted services since plan 27;
- unconverted managers: `ChatManager` 10, the Discord classes 12, `FriendManager` 4,
  `TrustWarManager` 3, `AdminManager` 2, `MapPickBanSession` 2, `CrashReportManager` 2,
  `GameModeManager` 2 (`BridgeServerProtocol` and `GameServerKeyManager` are built by the
  container since plan 28);
- static helpers, which converted classes call: `InviteRules` (session lookup),
  `LobbyServerUtils.IsVanilla`, `LobbyServerUtils.FormatMatchmakingGroups` (member
  handles for a `Matchmaker` log line), `ProxyPatcher`.

Not converted at all: `CustomGameManager`, `FriendManager` (23 and 24 call sites),
`PracticeManager`, `TutorialManager`, `CrashReportManager`,
`UsernameRequestManager`, `AdminMessageManager` (static classes); `ChatManager`,
`DiscordManager`, `AdminManager`, `StatsApi` (`Get()` singletons); `DB.Get()` (211 call
sites in 45 files); `EvosConfiguration` (68), `LobbyConfiguration` (49) and `GameData`
(static-lazy).

Converted classes are not free of statics either:

- Since plans 24 and 26, `SessionManager` and `GameManager` no longer reference
  `CentralServer`: the DAO, the clock and the penalty expiry are constructor parameters,
  and the shutdown service listens to their events.
- The modules call `DB.Get()` 54 times (`AccountModule` 16, `StoreModule` 12, ...), and
  the static managers above: `GameLifecycleModule` → `CustomGameManager` (12),
  `FriendModule` → `FriendManager` (15), `TelemetryModule` → `CrashReportManager`.
- Configuration is read statically inside `QueuePenaltyManager` (10), `ServerManager`
  (5), `MatchmakingQueue` (4), `GroupManager` and `QueuePriorityManager` (1 each).

The half-converted state costs more than either end state: a forwarded manager method is
declared four times (interface, static forwarder, explicit implementation, `*Core`; about
315 lines of pure shim in all), and production runs two generations of each manager for a
moment at startup (the pre-initialized `Instance` and the container's). 22 static
forwarders are left (51 before plan 20, 40 before plan 25, 27 before plan 29), each with a
caller: the five `GroupManager` ones only `tournaments` called (`GetGroup`, `PromoteMember`,
`CreateGroup`, `JoinGroup`, `GetGroupID`) were deleted once the rebuilt branch handed its
managers the group registry (plan 29).

Four containers run in the process: the lobby's (the only one with `AddLobbyServices`),
one per API server (`AdminApiServer`, `UserApiServer`) and the directory server's. Since
plan 25 the other three hand out the lobby's singletons (`AddLobbyServicesFrom`), so API
handlers and the directory server take the services as parameters; the controllers being
static was never the obstacle.

Two ratchet tests keep the inventory (doc 11): `StaticStateRatchetTest` lists every static
field and singleton accessor of the `CentralServer` assembly (90 entries on 2026-11-16),
`InjectedClassPurityTest` every class the container builds that calls `DB.Get()`, the
system clock or `Task.Delay` (14 entries). A step that removes statics deletes lines there.

Consequences for the unconverted part: state leaks between tests that share `X.Instance`,
hidden dependencies, initialization-order fragility.

### B2. God classes

- `Game` (1,997 lines; 1,419 after Stage 4a): server binding, roster, team assembly, bot
  filling, character validation, duplicate resolution, dodge handling, queue priority
  compensation, penalties bookkeeping (`PenalizedPlayers`), result finalization,
  Discord/Elo/TrustWar/stats integration. `SoloGame` uses almost none of it and switches
  the rest off through virtual hooks (`ShouldProcessAccolades`, `ShouldSendStats`,
  `GetFinalizeGameDelay`, `LogDodge`); `CustomGame` switches off the last two as well.
  `PvpGame` and `CustomGame` do real work (start scripts; `CustomGame` also has a lobby
  phase before the start, its own roster building and its own selection rules);
  `PracticeGame` and `TutorialGame` hold data only. Team assembly (`FillTeam`, `AddBot`)
  is used by `PvpGame` alone.
- `MatchmakingQueue` (819 lines): queue bookkeeping + sub-type mask algebra + match
  scoring orchestration + client notification composition. Its constructor takes ten
  parameters, deliberately not hidden behind a parameter object: the split in Stage 5 is
  the fix.
- `AdminController` (820 lines, static) after the admin panel rework.
- Growing: `GameLifecycleModule` (655 lines; custom game invites are ~180 of them) and
  `GroupModule` (593).

### B3. Layering violations & naming drift

- Framework hosts app-layer logic under foreign namespaces (`EvoS.DirectoryServer.Account.LoginManager`
  in `EvoS.Framework/DataAccess/`, `InventoryManager`, `CharacterManager`, lobby config
  types in `CentralServer.LobbyServer.Config`) — see doc 08.
- Folder `LobbyServer2` / project `CentralServer` / namespace `CentralServer.LobbyServer`;
  folder `GameMode` / namespace `Gamemode`.
- Two `CharacterManager`s disambiguated by using-aliases.
- `EvoS.DirectoryServer` is a 1-file project whose actual logic lives in Framework. The
  project references `CentralServer` (it calls the session and game managers), so the
  directory server depends on the lobby.
- `LobbyConfiguration` is in the `CentralServer` project under namespace `EvoS.Framework`.
- The namespaces under `CentralServer.LobbyServer` are feature folders that reference
  each other in cycles (Session ↔ BridgeServer through `IClientConnection.CurrentGame`
  and `Game` → sessions; Session ↔ Friend through `PlayerOnlineStatus`), so a rule about
  dependency direction can be checked between types (constructor parameters), not
  between namespaces, for now.

### B4. Coupling to the concrete connection

Resolved for the type: `SessionManager.GetClientConnection` returns `IClientConnection`,
and no type outside `LobbyServer/Session` has a field, property, parameter or return type
of `LobbyServerProtocol` (`ConcreteConnectionUsageTest`; it cannot see locals, and the
accept path in `CentralServer` and the registration in `LobbyServices` do name the type).
`LobbyServerProtocol`'s public surface is exactly the interface. Queue selection and ready
state are kept by the group registry, not read from connections (doc 06).

What is left: the interface has 30 members. Role interfaces (`IGameParticipant`,
`IQueueParticipant`, ...) are easier to cut once the `Game` split (Stage 4) has removed
more members from it; revisit then. Who uses what today (2026-11-16): most modules need
only `AccountId`, `UserName`/`Handle` and `Send` (plus `SendSystemMessage`, `CurrentGame`
or one refresh call); the `Game` family needs the game members (`JoinGame`, `LeaveGame`,
`OnGameAssigned`, `OnStartGame`, `SendGameUnassignmentNotification`, `IsConnected`);
`FriendManager` reads the presence flags (`Status`, `IsInGame`, `IsInGroup`, `IsInQueue`,
`IsInCharacterSelect`); `SessionManager` uses the lifecycle members (`Initialize`,
`CloseConnection`, `SessionToken`, `Broadcast`). That gives the roles: identity, outbound
messages, refresh hooks, game participation, presence, lifecycle.

The manager interfaces leak concrete types the other way: `IServerPool` exposes
`BridgeServerProtocol`, `IGameRegistry` `Game`/`PvpGame`, `IMatchmakingManager`
`MatchmakingQueue`, `IQueuePenaltyManager` the manager's nested types. A fake of one
still pulls the concrete classes in; narrow these as their consumers are converted.
`IGroupRegistry` has 25 members, of which `GroupModule` uses 9, `MatchmakingQueue` 4 and
`QueuePenaltyManager` 1.

### B5. Concurrency

- `Game.characterSelectionLock` is `public static`: character selection outside the draft
  serializes on one global lock across all games, shared with `CustomGame`. The code takes
  it again while holding it (`UpdateCharacterInfo` → `ValidateSelectedCharacter`) and
  sends to sockets and reads the DB under it. The draft writes the same roster slots under
  its own lock (`DraftController._lock`), so the slots have two guards.
- `lock (this)` in `Game.CancelMatch` is the same lock as `lock (game)` in
  `QueuePenaltyManager`, which is what guards `PenalizedPlayers`. The penalty manager
  raises `QueueBlockApplied` (reaching the matchmaking manager and the group lock) and
  sends notifications while holding it.
- Nothing serializes a game's `GameInfo`/`GameStatus` across the threads that change
  them: bridge events on the server's socket thread, the start flows on the thread pool,
  `CancelMatch` on a client's socket thread.
- `lock (SessionInfos)` around a `ConcurrentDictionary`; plain `Dictionary` + `lock` in
  `ServerManager`/`CustomGameManager`/`GroupManager`.
- `GroupInfo` is only safe by convention. `Members` is a plain `List<long>` changed by
  the public `AddPlayer`/`RemovePlayer`, which nothing but the group manager's lock
  guards, yet it is handed out live (`GetGroupMembers` returns the list itself) and
  iterated without the lock (`MatchmakingModule`, `GroupManager.GetGroupInfoCore`,
  `MatchmakingQueue`). `GetGroup`/`GetGroups` read the `ActiveGroups` dictionary without
  the lock too. Only the ready set is safe on its own (an immutable set swapped
  atomically).
- Sync-over-async (`Send` → `.GetAwaiter().GetResult()`), `async void`
  (`Game.OnServerDisconnect`, 15 in `DiscordManager`, and the `OnGameEnded` handler
  `ServerManager.AddServerCore` subscribes, which awaits `DisconnectServer`), and loops
  started with `Task.Run` and `CancellationToken.None` (`FriendsTask`,
  `AdminManager.UpdateMutedLoop`, `DiscordManager.SendServerStatusLoop`; the other periodic
  tasks are hosted services since plan 27).
- Group notifications are sent after the group lock is released (plan 17), but still
  under the session lock when a session ends, and when a session starts for a player
  still in an old group (B9); they block on socket writes. Draft snapshots are sent under
  the draft lock (B9).
- Check-then-act around the group lock: callers check being online before a join outside
  the lock (B9). `SetGameType` checks leadership under it (since 2026-11-21).
- Time and delays hard-coded (`DateTime.Now`/`UtcNow`, `Task.Delay` in the
  `PvpGame`/`CustomGame` start flows and `ServerManager.DisconnectServer`).

### B6. Shared mutable cached entities

`AccountDao` (cached) returns shared `PersistedAccountData` instances mutated in place by
many subsystems, then saved wholesale or per-component. No unit of work, no optimistic
concurrency; lost updates are possible when two handlers touch the same account.

### B7. Config sprawl

Five formats/loaders, only one hot-reloadable, all static, all CWD-relative (doc 10).
`GameModeManager` re-reads `Custom.json` on every `GetCustomGameTypeAvailability` call
(i.e. every login) and passes `Bans` through a static `LocalizedNameToBans` side
dictionary because the field is not serialized.

### B8. Smaller items

- `LobbyServerProtocol.SendImpl` looks up the session in the registry on every outgoing
  message to get the protocol version for `ProtocolPatcher`; the connection should hold it.
- `HandleClose` does cleanup for three subsystems inline (game, custom game invites,
  session; the group manager listens for the session's end). `ILobbyModule` still has no
  `OnDisconnect` hook.
- Dead code: `QuestManager` stub, disabled queue types (`Ranked`, `Custom` queues
  commented out).
- `CustomGame` carries its own near-copies of `CheckIfAllSelected` (shadowed with `new`)
  and `IsCharacterUnavailable`.
- `Game` never unsubscribes from its `BridgeServerProtocol`'s events (a TODO in the
  code), so a server connection keeps its finished games alive.
- The connection registry in `WebSocketBehaviorBase` is static, so `Broadcast` reaches
  the connections of every object graph in the process (it matters for per-test graphs).

### B9. Known defects (reviews of 2026-11-15, 2026-11-16, 2026-11-22, 2026-11-26 and 2026-11-28)

Two sources: the review of the work of plans 01–15 (2026-11-15), and the review of the
refactoring branches against master before a public beta (2026-11-16); one more was found
while writing the ratchet tests (plan 21), and one by a second review of Stage 0, before
it was rebased on master (2026-11-22). The per-player block entries come from the review
of refactor-6 (2026-11-26); client behaviour there is read from the hc client source. Entries
marked "found on 2026-11-28" come from a review of refactor-6 against master. Entries marked
"found on 2026-12-01" come from a match of 2026-11-30 that left its players on the GG
screen; "found on 2026-12-02", from a review of the commits that fixed it. Open defects first, then the fixed ones. Everything open comes from reading the code and was not
reproduced, but for the matchmaking config lists, tried in a throwaway test; nothing was run
with a live client or game server.

#### Open: sessions and groups

- **Group-leave notifications run under the session lock** (minor; new in this work; the
  one to watch under load). `OnSessionEnded` is raised under the session lock, and the
  group manager's handler (`EndSession` → `NotifyLeft`) does everything there: the
  matchmaking handlers (dequeue, sub type filtering with a DB read), a group refresh for
  each remaining member, system messages, all synchronous sends. If a remaining member's
  socket does not take data, every login, registration and disconnect on the server
  waits. (A handler that throws no longer stops the teardown; see Fixed.) Fix: remove the
  player from the group under the session lock (it keeps session end and start in order)
  and notify after releasing it.
- **Leave notifications at login run under the session lock** (minor): when a player
  registers while still in an old group (`CreateSessionGroup`, raised from
  `OnSessionStarting`), that group is told under the session lock, with the same stall as
  above. The group lock is released first (plan 17); on refactor-3 they ran under both.
  Unlike the other two session events, `OnSessionStarting` is raised with a plain
  `Invoke`, so a `NotifyLeft` that throws fails the login (doc 03). The player has left
  the old group for a new solo one by then, and stays in it, offline, until the next login
  takes them out of it. Fix: take the player out of the old group in `OnSessionStarting`
  and tell its members from `OnSessionStarted`, which is raised after the lock and calls
  each handler on its own.
- **An offline member can be left in a group** (minor; older race). `CreateGroup` and
  `JoinGroup` do not check that the player is still online, so a leader accepting a join
  request can race the joiner's session end: `GroupModule` checks that the requester is
  online and in a group, and their session can end before `JoinGroup` runs. The group can
  then never be all ready, and the leader cannot kick the member (the kick looks among
  online players) until that player logs in again. A handler already running when its
  connection's session ends can do the same (later messages are dropped; see Fixed). Fix:
  check the session registry under the group lock before adding.
- **Group messages can arrive out of order** (cosmetic; partly new): notifications are
  sent after the lock from snapshots, so when two members leave a group of three at once,
  one of them, already solo, can get "A left your group", and "group disbanded" can come
  from an old snapshot. The next refresh corrects the state.
- **The last player relogging under "wait for players to leave" stops the server**
  (minor; on master too). A login in progress is not a session, so when the relogin kills
  the old session the lobby counts as empty; requesting the wait while the only player is
  between login and websocket connect does the same. Fix: a count of logins in progress
  on `ISessionRegistry` (it can only answer `HasActiveSession` for one account), which
  "nobody online" also checks.
- **The sub type mask can differ from what the client shows** after a game type change
  the player did not make (kicked or leaving into a solo group, becoming the leader): the
  server uses mask 1 when the player selected nothing for that game type this session,
  and the client shows its saved preference without sending it. Masks per game type
  (decision 5) fixed part of it.

#### Open: matchmaking
- **Groups leave the queue for nothing when the last server is taken** between the check
  and the allocation: `StartBestMatch` checks availability, takes the groups, and the
  server is allocated after that (`MatchmakingManager.StartGameAsync`). When that fails,
  the groups are out of the queue and have lost their queue times; their members are told
  they left it (the cleared assignment, as for any removal), with no reason given. Fix:
  reserve the server first, or put the groups back with their queue times.
- **A player who is kicked, leaves or accepts an invite while their group is queued is
  not told the queue was left**: the cleared assignment goes to the group's current
  members, and nothing is sent for a solo group that was disbanded.
- **A queue size scrape can race a sub type reload**: the callback reads the number of
  sub types and then indexes while the tick swaps the list. The exception is swallowed.
  The list does not need a config edit to shrink: a load of `AsymmetricPvP.json` that
  fails, as one can while the file is being saved, leaves out every asymmetric sub type
  for that tick (`LoadAsymmetricSubTypesForGameType` returns no entries). Other threads
  can mix two loads the same way: `FilterSubTypeMaskForEligibility` takes the list once
  but reads the descriptors anew for each sub type. Fix: take the list and the
  descriptors once per call, or keep them in one object swapped as a whole.
- **`Elo.OnGameEnded` throws when an account is on both teams** (minor; the current game
  server never reports that; found on 2026-11-28). Each team is deduplicated by account
  on its own, and the confidence levels the game leaves are then collected by account
  (`ToDictionary`), which throws on the second entry. hc reports a player's proxies and
  bots under the player's team, so it cannot happen now. With a server that did, the
  confidence of the players up to the duplicate would be updated and nobody's Elo would
  change (the exception is logged by `Game.OnGameEnded`); master rated that account
  twice instead. Fix: deduplicate across both teams and log the duplicate.
- **A list in the matchmaking config adds to the defaults instead of replacing them**
  (on master too; no config sets one today; found on 2026-11-28). Json.NET fills a list
  the class already creates (`ObjectCreationHandling.Auto`), so `EloConfidenceFactor:
  [1, 0.8, 0.6]` in `PvP.json` gives `[1, 0.75, 0.5, 1, 0.8, 0.6]`, and
  `EloConfidenceUpgrade: [5, 15]` gives `[10, 25, 5, 15]`, two more levels to upgrade
  to. Confidence decays since 2026-11-28 (before, the game being rated was its player's
  last match, so it never did), and a configured `EloConfidenceRetention` would decay by
  up to five levels instead of two. Fix: `ObjectCreationHandling.Replace` on the
  serializer in `ReloadMatchmakingConfig` (or on the three lists).
- **Matchmaking can stay paused after a shutdown is called off** (minor; on master too;
  `LobbyShutdown` kept it; found on 2026-11-22). `WaitForGamesToEnd` pauses matchmaking
  and custom games, and `None` resumes them only when the state it replaces is
  `WaitForGamesToEnd`. An admin who switches the wait to `WaitForPlayersToLeave` and then
  calls the shutdown off leaves both paused until a restart. Two requests at once can do
  the same: `Request` changes the state under its lock but pauses and resumes after
  releasing it, so a `None` handled between a `WaitForGamesToEnd`'s state change and its
  pause resumes first and is then undone. `None_AfterWaitForPlayersToLeave_LeavesMatchmakingAlone`
  pins only the direct case, where nothing was paused. Fix: `LobbyShutdown` remembers that
  it paused the queue, set and cleared under its lock with the state, and `None` resumes
  whenever it did.

#### Open: per-player blocks

Nothing on the refactoring branch sets a block yet; the `tournaments` branch does (events,
the admin endpoint). See doc 05, "Per-player blocks". By design, a block does not take a
player out of a game they are already in, so that case is not a defect here. Whoever sets
the block handles it: on `tournaments`, `MatchEventManager.StartMatch` has to refuse or wait
while a player is in a game (plan 29; tournaments review, D5).

- **A blocked player can still start a custom game or the tutorial from the client, and a
  refused tutorial breaks the client** (client side; accepted for stock clients). Under
  `Games` the server refuses every game type and shows them all as inactive in the queue
  status, but the client reads that status only for the play menu's Practice, Coop, PvP
  and Ranked buttons. These still send the request:
  - the Custom button (`UIPlayCategoryMenu.SetMenuButtonsClickable` looks at the
    navigation state only);
  - the escape-menu Tutorial button (`UIMainMenu.TutorialClicked`) and the landing-page
    one (`UILandingPageScreen.TutorialBtnClicked`);
  - the new-player screen (`UITutorialInterstitial`) and the tutorial started at first
    login (`AppState_FrontendLoadingScreen`), with no click.

  A refused tutorial has no `AllowRetry`, so the client enters the landing page after the
  tutorial loading screen took the frontend UI down. Fix in `hc` (`#if EVOS`): disable
  those buttons and skip the automatic tutorials while the game type is inactive in the
  queue status. Stock clients keep the current behaviour.
- **Replays cannot be blocked** (client side). `ReplayPlayManager.StartReplay` plays the
  file without asking the lobby. Fix in `hc` (`#if EVOS`), next to its existing queue and
  game checks: refuse playback while PvP is inactive in the queue status (decided
  2026-11-27). PvP is inactive under a `Games` block and when the lobby config turns PvP
  off (`LobbyConfiguration.GetGameTypePvPAvailable`); replays are meant to be refused in
  both cases, so no new message is needed.
- **Creating a custom game reads the creator's group three times** (minor; found on
  2026-11-28). `HandleCreateCustomGameRequest` checks the members of one read (blocked
  from games, in a game already), `CustomGame`'s constructor builds the team from a
  second, and the members of a third get `JoinGame`. A player who joins the group in
  between is put on the team without those checks; one who joins after the constructor
  has the game as their current game without being on its team, and one who leaves is
  on the team without having joined it. Fix: read the members once and pass them to
  `CustomGameManager.CreateGame`.

#### Open: games and the draft

- **A failing match history save leaves the game unfinished** (found on 2026-12-02; on
  master before the fixes of 2026-12-01 too). `Game.OnGameEnded` saves the history
  (`MatchHistoryDao.Save`, which also reads the account's latest matches into
  `MatchHistoryDaoCached` when they are not cached) with no `try`, on the bridge receive
  loop. If Mongo throws (a timeout, say), nothing after the save runs: no Elo update, no
  `OnGameFinished`, the status never becomes `Stopped`, and `FinalizeGame` is never
  started, so the clients never get `Stopped` and the game is not terminated. The results
  still go out (since 2026-12-01). The game ends only if its server disconnects on its own
  (`OnServerDisconnect`, as one with no summary). "A game could stay registered for ever"
  (Fixed) covers `FinalizeGame` only. Fix: log a failed save and go on.
- **A custom game's draft can get stuck** (major for custom games; on master too). A
  player who is not the owner leaves during the draft and their roster entry is removed
  (`CustomGame.OnPlayerLeft`); the draft finds slots by index, so it reads the wrong slot
  or throws. `StartCustomGameAsync` is started without `LogError`, unlike the PvP path,
  so the exception is lost and the game stays in freelancer selection; any other
  exception in the draft loop strands a custom game the same way.
- **A player can ban twice in one ban sub-phase**: `DraftController.Ban` does not check
  that the deck entry is still `Selected`, so a second ban with another character, sent
  before the sub-phase closes, records two bans (a TODO in the code). Fix: require
  `OnDeckness == Selected`. Not pinned by a test.
- **A bot first in a double pick cancels the human as AFK** (custom games only): when
  the first player of a sub-phase with two picks is a bot and the second a human, the
  sub-phase ends after the bots' 5 s, because only the first player is looked at. PvP
  places humans before bots.
- **`Hover` has no gate** (cosmetic; a TODO in the code): a hover from a player who has
  locked in or banned rewrites their entry, and it shows in the next ban slot.
- **Draft snapshots are sent under the draft lock** (minor; new with `DraftController`):
  sends are synchronous, client after client, so one client that stops reading holds up
  the other players' draft requests and the phase loop. Master stalled on that client's
  send lock in much the same way. Fix: build the snapshots under the lock, send after it.
- `CustomGame.CheckIfAllSelected` calls `CreateTeamInfo(...)` and discards the result.
- **Bridge messages share static string buffers across threads** (minor; rare; on master
  too; found on 2026-11-16 by a trial run of `StaticStateRatchetTest`'s rule over
  `EvoS.Framework`, which the test itself does not scan).
  `NetworkReader.ReadString` copies the bytes into the static `s_StringReaderBuffer` and
  decodes them from there; `NetworkWriter.Write(string)` encodes into the static
  `s_StringWriteBuffer`, and `Write(float)`/`Write(double)` go through the static
  `s_FloatConverter`. Unity's code assumed one thread; here `BridgeMessageSerializer` uses
  them for every game server, each on its own socket thread, so two messages handled at
  once can swap or garble a string or a float. The first use can also see `s_Encoding`
  set before `s_StringWriteBuffer` and throw. Fix: a buffer per call (or per thread) and
  `BitConverter.SingleToInt32Bits`.

#### Changed on purpose, visible to players

- A ban, trade or lock-in that arrives after its sub-phase closed, or outside the draft,
  now fails with a response the client matches to the request, so the client prints
  "UnknownErrorTryAgain" (ban, trade) or "CannotReady@Global" (select) in chat. Master
  answered a ban with a response type the client ignored.
- A promotion takes a queued group out of the queue and resets every member's ready
  state (G); before, the group stayed queued.
- A solo player who changes game type can lose their ready state; a player who leaves or
  is kicked keeps the group's game type in their solo group; "kicked" is shown once.

#### Fixed

- **The fill-in's check would have read most of the match history on every start**
  (found on 2026-12-02 after the fill-in's first run on production, fixed the same day,
  before the next start). The check looked for any entry missing `MatchEntry.SubType` on the
  index's null keys, and so read every entry filled in with null, recorded with no sub
  type, which doc 07 took to be rare: on production, the history before 2025-09-03, about
  393,000 of 529,000 entries. It now looks only for PvP matches since 2025-09-04, which
  skips them on the index (doc 07). `MatchHistoryBackfillTest`.
- **The match history fill-in took the wrong sub type for asymmetric games played before
  2026-11-28** (minor; found on 2026-12-02 and fixed the same day, before its first run).
  Until 2026-11-28 `SendGameInfo` set the sub type bit on the game's own config (the
  `GameInfo` clone shared it), so an asymmetric game was recorded as the sub type of the
  player told last: its `MatchComponent.SubTypeLocTag` could name an asymmetric sub type in
  every player's entry, one-character players' included. The fill-in went by the characters
  controlled only for a match recorded as the base, and gave one recorded as an asymmetric
  sub type that name: a one-character player's entry would have counted for that key's
  confidence instead of the base's, and so would a two-character player's in the same game.
  A filled entry is never filled again. It now goes by the characters controlled for a PvP
  match recorded as a base or any of its asymmetric sub types (one character: the base),
  and records such a match as the base, as a game is recorded now (doc 07).
  `MatchHistoryBackfillTest`.
- **The Elo confidence lookup read every match of the sub type** (found on 2026-12-01, fixed
  the same day; new since 2026-11-29). `MatchHistoryDao.FindBySubType` matched the
  characters a player controlled with a `$expr` over `Data.MatchComponent.Actors`, which no
  index serves, so Mongo loaded the account's matches of the sub type in the window, newest
  first, until enough passed. A role the player rarely plays among the sub type's matches
  was the worst case: the asymmetric draft sub types are recorded as `RankedCustom@SubTypes`,
  so a player controlling three characters had their history of one-character ranked custom
  games read. It runs under the global Elo lock on the game server's bridge receive loop, so
  it held up another game ending at the same time, whose Elo was then written later, and
  the results (fixed below). Each entry now keeps the sub type the player played the match
  as (`MatchEntry.SubType`, the one they queued for, which their Elo key rates), which the
  `FindBySubType` index leads with, so the lookup reads only the role's matches, up to its
  limit, and the role is no longer told by the characters controlled. The DAO fills it in at
  its start for entries saved without it, from the sub type recorded and the characters
  controlled, and drops the index it replaces (doc 07). `MatchHistoryBackfillTest`,
  `GameEndedTest`.
- **A game could stay registered for ever** (fixed 2026-12-01). `FinalizeGame` ran Trust
  War, the stats and the Discord reports between the results and the shutdown wait, with
  no `try`: if `TrustWarManager.CalculateTrustWar` or `StatsApi` threw, `Terminate()` never
  ran and the clients never got `Stopped`, and a stats API slow to answer delayed both. The
  reports now run on their own (`Game.SendReports`, off the bridge receive loop), each
  failure logged, and nothing in the end of the game waits for them. They go out at the end
  of the game instead of after the results, so a Trust War level-up popup can show during
  the GG window. `GameEndedTest`.
- **The results waited for the Elo update** (major: players stuck on the GG screen; found
  on 2026-12-01, fixed the same day). `FinalizeGame`, which sends `MatchResultsNotification`
  after the GG window, was started only once `OnGameEnded` had saved the match history and
  updated Elo, so a slow Elo update (the confidence lookup above) held up the results. The
  client waits for them on the GG screen and gives up 15 s after its GG-pack timer
  ("TimeoutWaitingForMatchResult", press OK to exit). The results are now started on a
  timer before the save (`SendMatchResultsAfterGG`), so they go out when the GG window ends,
  counted from the end of the game; `FinalizeGame` waits for them before the shutdown wait.
  `Game.StopTime`, until which a player leaving gets a short block, is counted from the end
  too: a slow Elo update pushed it back. `GameEndedTest`.
- **Elo confidence looked for a role only among the latest 100 matches of any kind**
  (minor; found in the review of 2026-11-28, fixed 2026-11-29). Since confidence is judged
  by the matches of the role a key rates (the sub type, the characters controlled), a role
  played rarely, an asymmetric one say, could have all its matches behind 100 others and
  was then reset as never played. `Elo.UpdateConfidence` now asks the match history for the
  role (`MatchHistoryDao.FindBySubType`, on the database past the cache), as many matches as
  an upgrade can need, and only as far back as the longest retention step, through an index
  of its own: a role last played before that counts as never played (doc 05). At first, a
  longest step reaching back past the earliest date (`TimeSpan.MaxValue`, which worked
  before) overflowed the window's dates and failed every Elo update; it now has the whole
  history looked at (found in the review of 2026-11-29 and fixed the same day).
  `MatchHistoryFindBySubTypeTest`, `EloTest`.
- **An index added to a Mongo DAO never reached an existing database** (minor; found in the
  review of 2026-11-29, fixed the same day). `MongoDao` created a DAO's indexes only along
  with its collection, so the match history's index for `FindBySubType` was missing wherever
  the collection existed already, and each confidence query, under the Elo lock, read every
  match of the account in the window. The indexes are now created on every start, and one
  that conflicts with an index there fails it (doc 07). `MongoDaoIndexTest`.
- **`Game.OnGameFinished` missed the ends of games that were not reported** (minor; nothing
  subscribes on this branch; found in the review of 2026-11-28, fixed 2026-11-29). It was
  raised only from `OnGameEnded`, so a cancelled match (`CancelMatch`: a dodge or AFK in the
  draft, a player or the server lost before launch) and the lobby shutting down
  (`GameManager.StopAllGames`) ended games without it, and its doc comment left out the games
  `OnServerDisconnect` ends before they are set up. It is now raised once for every end, with
  no summary for those two. A custom game that ends in its lobby does not count, however
  it ends (`Game.HasBegun`): the shutdown raised it for one at first (found in the review of
  2026-11-29 and fixed the same day). `GameEndedTest`.
- **A cancelled game ended a second time** when its server disconnected (fixed 2026-11-29):
  `OnServerDisconnect` called `OnGameEnded(null)` for a game cancelled outside freelancer
  selection to launch (while assembling, e.g. a player offline when the teams were filled).
  The game was recorded as a tie, queue priority was granted with no culprit, the dodger
  included, and `Terminate` ran twice; with `GameInfo` null, `MatchmakingManager.OnGameEnded`
  threw (caught and logged). `OnServerDisconnect` now leaves a cancelled game alone. Not
  pinned by a test: the method waits for `ServerReconnectionTimeout` first.
- **A match could start with a group that had left the queue, or with a blocked player**
  (minor; found in the review of 2026-11-28, fixed the same day). `StartBestMatch` checked
  that the match's groups were still queued under the group lock, released it, and
  `StartMatch` then removed the groups one by one, ignoring a removal that failed. A group
  that left in between, by a leave request or the unqueue of a block from games
  (`GamesBlocked`) or a queue penalty block (`QueueBlockApplied`), was in the game anyway;
  and dropping the match there would have stranded the groups removed before it, already
  told they had left. `TryTakeGroups` now takes them all or none under a lock that every
  removal takes, and none when a player is blocked from games or has a queue block, checked
  just before: a block is stored before its unqueue runs, so one stored before the check
  always stops the match (doc 05, "Per-player blocks"). `MatchmakingQueueTest`,
  `MatchmakingManagerTest`, `QueuePenaltyClockTest`.
- **A block that landed while `AddGroupToQueue` was running could be missed** (minor;
  found in the review of 2026-11-26, fixed 2026-11-28). This applied to a `Games` block
  (`GamesBlocked`) and a queue penalty block (`QueueBlockApplied`) alike: the check
  passed, the block was set and its unqueue found nothing to remove, and then the group
  was added. It stayed queued until it was matched or changed. `AddGroupToQueue` now
  checks every member again after the add, telling no one, and takes the group out as the
  unqueue would have; the block is stored before its unqueue runs, so one the unqueue
  missed is found. A match taken from the queue is checked the same way (above).
  `MatchmakingManagerTest`. Until 2026-11-29 a group taken out this way was not refused
  like one the checks before the add caught: its leader was not told why, its ready state
  was not reset, and the join request still got a success, so the client believed it was
  queued. It is now (`MatchmakingManagerTest`, `MatchmakingModuleTest`); a queue priority
  credit the group requeued with is still used up, which is accepted.
- **A failing `OnSessionStarted` handler failed the login** (minor; found in the review of
  2026-11-26, fixed 2026-11-27). The event was raised with a plain `Invoke` after the session
  was registered, so a handler that threw left the player registered while their login
  failed, and the remaining handlers did not run. `SessionManager` now calls each handler on
  its own, logs a failure and goes on, as it does for `OnSessionEnded`
  (`SessionManagerTest`). The loop is `Extensions.InvokeEach` in `EvoS.Framework`, which
  `Game.OnGameFinished` uses too: it had one `try` around all its handlers, so one that
  threw skipped the rest (`GameEndedTest`).
- **A `Games` block did not keep a player out of matchmade games** (major on
  `tournaments`; found in the review of 2026-11-26, fixed 2026-11-27). Blocks were
  checked only in the request handlers, and only for the player sending the request, so a
  blocked player was still matched in three cases:
  - their group was already queued. On `tournaments`, activation left a 1v1 player or a
    premade team queued, because `FormTeamGroup` keeps a group that already has exactly
    the team's members (review D5);
  - their ready state predated the block, and the last other member readied up;
  - their leader, who wasn't blocked, joined the queue.

  `GameTypeAvailabilityManager.Block` now raises `GamesBlocked`, which `MatchmakingManager`
  handles with `UnqueueBlockedPlayer`, as for a queue penalty block. `AddGroupToQueue`
  refuses a group with a member blocked from games and resets the group's ready state,
  telling the leader who is blocked and why. The queue join handler checks every member.
  Tests: `MatchmakingManagerTest` (a queued group leaves the queue on a `Games` block but
  not on a `GroupManagement` one; a blocked leader or member keeps the group out),
  `MatchmakingModuleTest` (a member's block fails the leader's join request) and
  `GameTypeAvailabilityManagerTest` (when `GamesBlocked` is raised).

- **A group-leave handler that threw broke the session teardown** (part of "Group-leave
  notifications run under the session lock"; fixed 2026-11-21 on master, `580739b`). If
  anything in `NotifyLeft` threw, `LastLogout` was not saved, and when the session ended
  because of a new login, that login failed and the old socket was not closed.
  `SessionManager` now calls each `OnSessionEnded` handler in a `try`, logs a failure and
  goes on with the teardown; `SessionManagerTest` pins it for a disconnect, a relogin and
  `KillSession`.
- **A member who was not the leader could change the group's game type** (narrow race;
  new since the game type is the group's; fixed 2026-11-21 on master, `61dfdc9`).
  `CharacterModule` checked `IsSolo()` and `GroupModule` `IsLeader` before calling
  `SetGameType`, not under the lock, so a solo player whose join request a leader accepted
  meanwhile changed that group's game type, sub types and ready flags. `SetGameType` now
  checks under the lock that the player leads their group, and returns false otherwise
  (`QueueSelectionStateTest`).
- **A killed socket still handled the group messages in flight** (the new variant of "An
  offline member can be left in a group"; fixed 2026-11-21 on master, `51381e3`): a socket
  whose close no longer cleans up acted for an account it no longer held the session of.
  `LobbyServerProtocol` now drops every message but registration unless the connection
  holds its account's session (`LobbyServerProtocolSessionGuardTest`).

- **Changing sub type files while the server ran stopped all matchmaking** (major if
  done; on master too; fixed 2026-11-16, plan 27). A queue builds its matchmakers once,
  while every tick reloads the sub types, so a new or renamed sub type threw on every tick,
  and the queues were updated without a `try` per queue, Coop first, so PvP stopped too.
  Each queue is now updated on its own, and a sub type without a matchmaker is skipped with
  one error. Rebuilding the missing matchmakers is left to Stage 5.
- **`evos_lobby_games{gameType="Total"}` was never published** (fixed 2026-11-16, plan
  26): `GameManager` passed one label to a gauge with two, the scrape callback threw and
  the exception was swallowed. `GameManagerTest` pins it.
- **The server shut down twice when "wait for games to end" ended** (found and fixed
  2026-11-16, plan 26; from reading, not reproduced): the old setter assigned the state
  after `Stop()` returned, so the last game unregistered by `StopAllGames` still saw "wait
  for games to end" and requested "now" again, nested: the directory server and the app
  stopped twice, every client got the shutdown notification twice. `LobbyShutdown` sets
  the state first and ignores requests during a stop.
- **A shutdown step that threw left the server stuck** (regression of plan 26; found by
  the review of plans 20–28, fixed 2026-11-16, plan 28a). With the state set first, a
  throwing step (stopping the directory server or the games) skipped the steps after it:
  the clients were not told, the app kept running, and every later request, `None`
  included, was ignored. Each step is now caught and logged, and the next ones run; the
  state stays `Now`.
- **A shutdown called off after the last player left could still stop the server**
  (regression of plan 26; same review; fixed 2026-11-16, plan 28a). The last session's
  end queues the stop on the thread pool, and the queued stop ran whatever happened in
  between: `None`, or a player logging in. It now checks the state and "nobody online"
  again under the shutdown's lock; `OnGameUnregistered` checks and stops the same way.
- **A wait whose condition already held never stopped the server** (on master too, where
  any socket close or game unregistration re-ran the check; changed 2026-11-16, plan
  28a): "wait for players to leave" with nobody online, or "wait for games to end" with
  no game running, only set the state. Both now stop at once (for games, after pausing
  the queue and custom games); `Pending` reads `Now` afterwards.
- **A reconnect into a live game could end the new session** (major; on master too;
  fixed 2026-11-16, plan 24; not checked with a real client). `OnPlayerDisconnect` told an
  old connection from the current one by session token, and a login with `hasLiveGame`
  keeps the token, so a half-open old socket closing after the reconnect ended the new
  session (the client connected but unregistered, out of its group). It compares the
  connection itself now.
- **Not a defect: the old socket's `HandleClose` acts for an account whose new session
  is alive** (decided 2026-11-16; plan 24 skipped it, plan 28a took that back). The rule:
  a closing socket is a disconnected player. The old connection's state is cleaned up
  when it closes, whatever happened since: the game that connection was in is told the
  player left the lobby (a match before launch is cancelled and the dodge penalized, as
  it cannot be rejoined; a game past launch ignores it), and the account's custom game
  invites are dropped. The new session is guarded where the cleanup can tell old from new
  (the session ends only for the connection that holds it, plan 24; the group is left
  once, when the session ends, plan 17). The invites cannot: a late close drops the new
  session's too. Accepted for now; dropping a session's invites when it ends would fix it.
- **Players were not told they left the queue when their match started** (regression of
  the Group ↔ Matchmaking cut, commit `2afb735`; fixed 2026-11-16; not yet checked with a
  real client). `StartMatch` removed the matched groups from the queue directly, past the
  notification the manager sends, so after every matchmade game the client still believed
  it was queued. The queue now tells its host of every removal
  (`IQueueHost.OnGroupLeftQueue`, doc 05); `MatchmakingQueueTest` and
  `MatchmakingManagerTest` cover removal and match start.

- **Joining or leaving a group threw** (regression, commit `e401304`; fixed 2026-11-15,
  plan 16). `GroupManager.OnLeaveGroup` refreshed the leaving player with
  `IClientNotifier.BroadcastRefreshGroup`, which looks their group up through
  `GetPlayerGroup`; that created a solo group for an online player who had none, and the
  join or leave in progress then added the player a second time (`ArgumentException`, and
  the player was left in two groups). It now uses `IClientNotifier.RefreshGroup`, which
  refreshes only that player and creates nothing. `GroupManagerConnectionTest` runs group
  changes through real connections to catch this kind of re-entry.
- **A kicked player had no group** (fixed 2026-11-15, plan 17) until something looked it
  up and the fallback in `GetPlayerGroup` created one, logging an error. `KickMember` now
  moves them into a solo group with the group's game type, and only if they are still in
  the group the leader kicked them from. The remaining members no longer get the "kicked"
  message twice (`GroupModule` sent it again since 2024).
- **An old socket closing after a reconnect removed the player from their group** (fixed
  2026-11-15, plan 17): `HandleClose` called `LeaveGroup` even when the session belonged
  to a newer connection. A player now leaves their group only when their session ends
  (`ISessionRegistry.OnSessionEnded`), and the public `LeaveGroup` is gone. Two cases
  remain open (first two items above).
- **Group changes notified in the middle of the change** (fixed 2026-11-15, plan 17),
  which is what made the create-on-read fallback dangerous. Moves are now atomic under the
  group lock and notify afterwards; the fallback stays, and runs only on a state that is
  really broken. `GroupManagerInvariantTest` checks this with a notifier that looks the
  group up from every method.
- **Leftovers in converted managers** (fixed 2026-11-15, plan 18), which tests could not
  observe or control: `MatchmakingManager.UpdateSelectedSubTypes` refreshed through the
  leader's connection, `GroupManager` asked the notifier whether a player is online and
  read `DateTime.UtcNow` for request expiry, and `Elo.UpdateConfidence` wrote through
  `DB.Get()`. They now use the notifier, the session registry, the injected clock and the
  account updater `Elo` is given.
- **Startup depended on resolution order** (fixed 2026-11-15, plan 19): managers
  subscribe to each other's events in their constructors, which worked only because
  `BindStaticInstances` resolves them all. `LobbyServices.Activate` now creates them right
  after the container is built.
- **Metric callbacks were registered per instance** (fixed 2026-11-15, plan 19):
  `SessionManager` and `MatchmakingQueue` each added a Prometheus callback per instance,
  so the discarded pre-initialized instances also set the lobby size and queue size gauges,
  and every test that built a queue added one for the rest of the run. `LobbyMetrics`
  now registers one callback per service, once, for the container's instances.

## C. What already points the right way (build on these)

- The module pattern: per-connection `ILobbyModule`s composed in the connection
  constructor, tested against `RecordingClientConnection`, with
  `LobbyHandlerRegistrationTest` locking the set of handled message types. New handlers
  have been landing in modules without prompting.
- `IClientNotifier` + `RecordingClientNotifier`.
- `CustomGameInvites`: a small instance class with its own lock and its own tests. This is
  the shape new stateful code should have (it only needs to stop hanging off a static).
- `CharacterRules`, `InviteRules.ResolveInvitee`, `DraftController.GetDraftPhases`,
  `Game.PickCharacter(teammates, unavailable, forBot)`: rules extracted as pure functions.
- `ProtocolPatcher`: outbound patching as a table of pure functions that never mutate
  shared objects.
- `MatchmakerRanked(AccountDao, ..., Func<Config>)`, `Elo` parameterized by providers.
- `BridgeServerProtocol` ↔ `Game` decoupled via events; `IGameServerConnection`.
- DAO interface / impl / cached-decorator / mock structure; `PeriodicRunner`,
  `ReloadableConfig`.

## D. How the new features fit

| Feature | Where it landed | Fit | Follow-up |
|---------|-----------------|-----|-----------|
| Practice, Tutorial (`SoloGame`) | `Game` subclass + static `PracticeManager`/`TutorialManager` + static `SoloGame.Start` | Reuses lifecycle well; exposes that base `Game` carries PvP-only behavior | Stage 4 (composition), Stage 3 (game factory replaces the static managers) |
| Custom game invites | `CustomGameInvites` + handlers in `GameLifecycleModule` | Good | Own module once `CustomGameManager` is an instance (Stage 3) |
| Group invite rework, `InviteRules` | `GroupModule`, shared static rules | Good | Done: hands out `IClientConnection` |
| Multilancer / procedural draft, bot picks | `Game` + handlers on the connection | Worst fit: grew both halves of the split draft | Done: Stage 4a moved it into `DraftController` + `DraftModule` |
| Queue requirements, `ProtocolPatcher` | Framework types + patch step in `SendImpl` | Good | B8 (cache protocol version) |
| Asymmetric sub types | `AsymmetricSubType`, `MatchmakingQueue`, `GameModeManager` | OK; adds to `MatchmakingQueue` and config sprawl | Stage 5 |
| Queue penalties (leave time, pardons) | `QueuePenaltyManager` (an instance), state on `Game.PenalizedPlayers` | Well tested through `TestGame`; state lives in the wrong class | Stage 4c |
| Admin panel | `AdminController` | Works; one 820-line static class | Split by area when controllers move to DI (Stage 3) |

## E. Roadmap

Decisions taken on 2026-11-13:

1. **Stage 3 goes all the way**: constructor injection everywhere, then the static
   `Instance`s, forwarders and `*Core` methods are deleted. No ambient singletons as an
   end state.
2. **Draft becomes a `DraftController`** owned by the game, with a thin `DraftModule` on
   the connection. Code is moved, not rewritten into an event-emitting state machine.
3. **The `Game` hierarchy stays** (`PvpGame`, `CustomGame`, `SoloGame` are the start-flow
   scripts); shared behavior moves into components that only the subclasses that need them
   create.

Order (revised 2026-11-16): 4a (draft) → 3a–3c items 1–4 (DI foundation and managers) →
0 (cheap wins, test foundation) → 3c item 5 → `tournaments`' plumbing lands here and the
branch is rebuilt on top (plan 29) — done so far — → 3c items 6–8 (leaves first) → 3d (game
factory) → 4b–4d (rest of `Game`) → 3e (hosts) → 3f (delete shims) → 6 (scenario tests) → 5.
`tournaments` is rebased after each step (or a few) and its managers are converted on it in
parallel (plan 29, part 3). Every step is one reviewable change with no behavior change
unless stated.

Plans 01–29 (Stage 4a, Stage 3a, 3b and 3c through item 5, Stage 0, the fixes for B9 and
`tournaments`' plumbing) have been carried out; they are in the git history of
`docs/plans/`. Plan 29 moved the work on `tournaments` earlier than the first version of
decision 8: after plan 28, before 3d, Stage 4 and 3e, because those move the code in the
files `tournaments` changes most (`AdminController`, `Game`, `GroupModule`), and because
`tournaments` brings the game-end event 3d needs.

Decisions taken on 2026-11-14 and 2026-11-15:

4. **`TimeProvider`** is the clock abstraction for converted classes; no project-defined
   `IClock`.
5. **Queue selection state is split by owner**: game type and per-member ready state on
   `GroupInfo`; each player's requested sub type mask kept per player for the life of the
   session and game type, because the client never re-sends it after leaving a group.
   (Per game type was added during the work: the client keeps one selection per game
   type and names the game type when it sends one.)
6. **`QueuePenaltyManager` is converted as is**; splitting account-level blocks from
   game-level policy waits for Stage 4c.
7. **A kick leaving the player without a group is a bug.** The create-on-read fallback in
   `GetPlayerGroup` stays, for states that should not happen; group moves become atomic
   with notifications sent afterwards, so that the fallback cannot run mid-move (plan 17).

Decisions taken on 2026-11-16:

8. **`tournaments` stays a separate branch** (changed on 2026-11-16; the first version
   had the refactoring land first and `tournaments` rebased onto it as the base of the
   rest). `tournaments` (44 commits, about 5,200 lines, not on master; reviewed in
   `docs/tournaments-branch-review.md`) adds static managers (`MatchEventManager`,
   `GameTypeAvailabilityManager`, the chat bot managers) and touches many files this work
   touches too. Unfinished tournament features must not reach prod with the refactoring,
   so: what it added to shared files as plumbing landed on the refactoring branch, each
   piece doing nothing until something calls it (plan 29, part 1: `MatchParameters`,
   `Game.OnGameFinished`, the characters a match is started with, `OnSessionStarted`,
   three hooks, and `GameTypeAvailabilityManager` as a service with the module checks that
   ask it, without a way to set a block); the branch is rebuilt on top with its managers
   handed their dependencies (part 2), rebased after each later step, and its managers
   converted to instance classes with tests there (part 3). The five forwarders kept for
   it were deleted after part 2. Its defect D2 (a late
   disconnect of the old connection ending the new session's bots) is fixed by its base:
   `OnSessionEnded` is not raised for a connection that no longer holds the session
   (plan 24). L7 (the blocks race) is gone by construction. Its other defects are fixed on
   the branch.
9. **Testability target: every class can be built alone with fakes now; scenario tests
   after 3f** (Stage 6). No end-to-end harness is built over the shared `X.Instance`s.
10. **Games get narrow constructor parameters from a factory**, not a `GameServices`
    bundle: after the split `Game` needs about six services, the hierarchy is three
    levels deep at most, and tests subclass only `PvpGame`. Practice and tutorial games
    differ in data only and become parameters of the factory.

### Stage 0 — Cheap wins and test foundation

Small steps that need nothing else and make the rest cheaper. In any order.

Shims and hosts:

- Done (plan 20, 2026-11-16): the 11 forwarders nothing called are deleted
  (`SessionManager.GetOnlinePlayerByHandle`; `GroupManager.CreateGroupRequest`,
  `PopGroupRequest`, `Broadcast`, `BroadcastSystemMessage`, both `GetGroupSubTypeMask`;
  `GameManager.CreatePvpGame`, both `GetRunningGamesNum`;
  `ServerManager.IsAnyServerAvailable`), each one's explicit implementation and `*Core`
  merged into one public method, and the tests call `TestLobby.Groups` instead of the
  `GroupManager` statics. Kept: the five that `tournaments` called (deleted after plan 29,
  B1), and `GroupManager.GetGroupMembers`, first counted as dead, which
  `LobbyServerUtils.FormatMatchmakingGroups` calls (3c item 8).
- Done (plan 23, 2026-11-16): all 12 DAOs registered in `AddLobbyServices`, from the `DB`
  it is given (`DB.Get()` by default; the same instances).
- Done (plan 24, 2026-11-16): `SessionManager` takes an `AccountDao`, a `TimeProvider` and
  an `AccountPenaltyExpiry`, a class below sessions and admin that clears bans and mutes
  that have run out (moved out of `AdminManager`, which uses it too). The Session ↔ Admin
  cycle is cut. One reconnect defect fixed on the way (B9); a second change, a replaced
  connection's close leaving the game and invites alone, was taken back by plan 28a.
- Done (plan 26, 2026-11-16): `LobbyShutdown` owns the pending shutdown state and
  listens to the session and game registries (`OnSessionEnded`, the new
  `OnGameUnregistered`); `CentralServer.PendingShutdown` forwards to it for
  `AdminController`. A session ended by `KillSession` now counts for "wait for players to
  leave". Two defects fixed on the way (B9). Plan 28a, after the review of plans 20–28,
  fixed two regressions in it (B9) and made a wait whose condition already holds stop at
  once.
- Done (plan 25, 2026-11-16): the API servers' and the directory server's containers hand
  out the lobby's singletons (`LobbyServices.AddLobbyServicesFrom`); `StatusController`'s
  handlers, `UserApiServer`'s and the directory server take them as parameters
  (`HasActiveSession` joined `ISessionRegistry`), and the seven forwarders that lost their
  last caller are deleted. `AdminController` waits for 3e.
- Done (plan 27, 2026-11-16): `GroupsTask`, `MatchmakingTask` and `ServerStatisticsTask`
  are hosted services on `PeriodicService` (`GroupRequestExpiryService`,
  `MatchmakingService`, `ServerStatisticsService`), registered by
  `AddLobbyBackgroundServices` in the host only; the forwarders `GroupManager.PingGroupRequests`
  and `MatchmakingManager.Update` are deleted. One matchmaking defect fixed on the way (B9).

Test foundation (details in doc 11):

- Done (plan 23, 2026-11-16): the mock DAOs store what they are given, so the no-database
  mode keeps its data for the life of the process (before, it was only the cached
  decorators' LRU caches, and an account not read for a while disappeared); the plan's
  claim that eight of them already kept collections was wrong, only `GameServerKeyMockDao`
  did. `DB.CreateInMemory()` builds a DAO set of its own; the four Moq `AccountDao` copies
  in the tests use it.
- Done (plan 22, 2026-11-16): one account id source for tests (`TestIds`, a counter
  above `int.MaxValue`; `SessionManagerTest`'s fixed ids too, which the plan missed), and
  shared helpers instead of copies: `CapturingRegistry` (10 copies), `TestLobby.LogIn`
  (3), `TestGames` for the `GameInfo`/proxy/bot setup of the `PvpGame` test subclasses
  (4; `DraftModuleTest`'s game sets only a status and keeps its own). The dictionary-backed
  `AccountDao` mock (4 copies) goes with plan 23.
- Done (plan 21, 2026-11-16): ratchet tests for the rules in F, in `Tests/Architecture/`
  (doc 11), each with today's violations as a list that may only shrink. Where they
  differ from the plan:
  - The static-state rule counts every static field, not only collections (constants,
    loggers, Prometheus metrics and readonly fields of immutable types aside), so static
    events, flags such as `CustomGameManager.Enabled` and `CentralServer._pendingShutdown`,
    and static locks are on its list too. `CentralServer` only: in `EvoS.Framework` the
    same rule finds about 100 fields, mostly protocol leftovers (`Maps.*` strings that
    are not `const`, `LogData` flags).
  - `DateTimeOffset.Now`/`UtcNow` are checked with `DateTime`'s. `LoginModule` reads
    `DateTime.UtcNow` for the server time it sends the client.
  - The constructor-subscriber rule counts events declared in `CentralServer` and
    `EvoS.Framework`. The Discord wrappers subscribe in their constructors to the
    Discord client objects they create, which is not what the rule is about; with that
    left out nothing violates it. `DiscordManager` and `Game` subscribe outside their
    constructors (`Start`, `AssignServer`).
  - The namespace rule lists types, not namespaces, and looks only for the other
    assembly's names. Types in the global namespace or in the game's own namespaces
    (`LobbyGameClientMessages`, `I2.Loc`) are left alone: most are protocol classes named
    as in the game (the bridge messages, `GameType`, `LocalizationPayload`).

### Stage 4a — `DraftController` (also finishes Stage 1)

Done 2026-11-14; doc 04 describes the result: `DraftController` owns the draft state and
the phase loop behind one per-draft lock, reaches its game through `IDraftHost`, waits on
a `TimeProvider`, and takes client requests from `DraftModule`.

Behavior that `DraftControllerTest` pins down and that may be wrong, kept as is for now:

- A `Select` that fails because the player is not on deck (or the character is taken)
  still sets the player's intention to that character and marks it `Selected` in
  `UnselectedPlayerStates`.
- The trade sub-phase is monitored with an empty placeholder slot, which counts as
  human-controlled, so it always lasts its full timeout, even with only bots drafting.

Not pinned by a test: a possible double ban in one sub-phase (B9).

### Stage 3 — Finish dependency injection

Target dependency direction (arrows point at what a class may take in its constructor):

```
Session ← ClientNotifier ← Group ← QueuePenalty/Priority ← Matchmaking
Session, ClientNotifier ← Friend, Chat (Chat also takes Group), TrustWar, Admin
ServerPool ← GameRegistry ← GameFactory ← Matchmaking, CustomGames, SoloGameLauncher
QueuePenalty ← GameRegistry (as today), GameFactory
Shutdown → Matchmaking, CustomGames, GameRegistry, Session
Discord → any of the above, through their events
modules, API controllers, the directory server, periodic tasks → any of the above
```

Signals in the other direction are events, not references. Cycles in today's code that
this diagram forbids and that are not cut yet:

| Cycle | Today | Cut |
|-------|-------|-----|
| Matchmaking ↔ Game | `Game.OnGameEnded` → `MatchmakingManager.OnGameEnded` (the Elo update); matchmaking creates the game through `IGameRegistry.CreatePvpGame` | 3d: an event on the game or the registry that matchmaking subscribes to; `CreatePvpGame` moves to the factory |
| `GameModeManager` ↔ Matchmaking | `MatchmakingQueue` loads sub types through `GameModeManager`, which calls `MatchmakingManager.GetQueue` | 3c item 8 |
| Discord ↔ `UsernameRequestManager` | each calls the other; Discord also subscribes to static events of `AdminController` and `CrashReportManager` | 3c item 7 |

**3a. Composition root.** Done. The API servers and the directory server have containers
of their own (B1), which hand out the lobby's services (`AddLobbyServicesFrom`).
`LobbyServices.AddLobbyServices` holds the registrations, `LobbyServices.Activate`
creates every singleton it registers (some subscribe to events in their constructors), and
`LobbyServices.BindStaticInstances` holds the transitional `X.Instance` assignments, which
3f deletes. Tests build modules, connections and the protocol through `TestLobby`; it still
hands out the shared `X.Instance`s and becomes a per-test graph when the remaining
managers are converted. Tests of a converted manager already build their own.

**3b. Break the cycles.** Done; G describes the pattern.

| Cycle | Was | Now |
|-------|-----|-----|
| Server ↔ Game | `ServerManager.AddServer` called `GameManager.ReconnectServer` | `IServerPool.OnServerReconnected`; the game registry subscribes |
| Session ↔ Group | `SessionManager` created the solo group on connect | `ISessionRegistry.OnSessionStarting`; the group registry subscribes |
| Group ↔ Matchmaking | `GroupManager` removed groups from the queue | `IGroupRegistry.OnMembersChanged` and `OnGameTypeChanged`; the matchmaking manager subscribes and owns `UpdateSelectedSubTypes` |
| Penalty ↔ Matchmaking | `QueuePenaltyManager` removed the group from the queue | `IQueuePenaltyManager.QueueBlockApplied`; the matchmaking manager subscribes |
| Session → Game | `CreateSession` asked `GameManager`; shutdown called `StopAllGames` | `CreateSession(..., hasLiveGame)`, answered by the directory server; `LobbyShutdown` stops the games first |
| Shutdown | the `PendingShutdown` setter called the managers, which set it (cut by plan 26) | `LobbyShutdown` above them, listening to `OnSessionEnded` and `OnGameUnregistered` |

**3c. Convert consumers, bottom-up.** For each class: add constructor parameters for
what it uses, replace static calls, give it tests that build it directly. Order:

1. Modules and `LobbyServerProtocol`. Done for the managers that have interfaces; calls
   to managers that are still static (`CustomGameManager`, `FriendManager`,
   `ChatManager`, ...) move when those are converted.
2. Nothing needs the concrete connection type; queue selection and ready state are owned
   by the group registry. Done.
3. `ClientNotifier` is an injected service. Done. The static `ClientNotifier.Get()`
   remains for the 17 call sites in classes not converted yet.
4. `GroupManager`, `QueuePenaltyManager`/`QueuePriorityManager`, `MatchmakingManager` with
   `MatchmakingQueue`. Done, with the leftovers and defects listed in B9. Static
   forwarders stay for the callers listed in B1. Still static inside them besides
   configuration: `GroupMessages` and log lines look handles up through
   `LobbyServerUtils.GetHandle` (`DB.Get()`), and `Game.StopTime`, which the penalty
   manager compares with its own clock, is set from `DateTime.UtcNow` until `Game` gets
   the clock (3d).
5. Done (plan 28, 2026-11-16): `GameServerKeyManager` is a container singleton (behind
   `IGameServerKeys` for the connection) whose admin log is the `AdminAttentionNeeded`
   event Discord subscribes to, and `BridgeServerProtocol` is resolved from the container
   like `LobbyServerProtocol`. `IServerPool.AddServer` still names the concrete
   `BridgeServerProtocol` (B4), because `Game` uses its events.
6. `CustomGameManager` (static → instance, owning `CustomGameInvites`); custom game
   handlers split out of `GameLifecycleModule` into a `CustomGameModule`. Together with
   3d: `CustomGame` calls the manager back 7 times.
7. The rest, leaves first, each a step of its own: `StatsApi` (DAOs and configuration
   only) → `TrustWarManager` → `ChatManager` (with `MapPickBanSession`) → `FriendManager`
   (with `FriendsTask`) → `AdminMessageManager`, `CrashReportManager` → `AdminManager` →
   `UsernameRequestManager` and the Discord classes last. Discord consumes nearly
   everything and nothing but the game family and `DiscordLogAppender` consumes it; the
   appender is created by log4net and keeps a static hook.
8. Static helpers that converted classes call, which would otherwise keep forwarders
   alive past 3f: the session lookup in `InviteRules` (the caller passes the registry or
   the connection), `LobbyServerUtils.IsVanilla` (onto the session registry),
   `LobbyServerUtils.FormatMatchmakingGroups` (`GroupManager.GetGroupMembers`, for member
   handles in a `Matchmaker` log line; `Matchmaker` has no group registry),
   `ProxyPatcher` (`FindServerByAddress`), `GameModeManager`'s use of
   `MatchmakingManager.GetQueue` (also reached from `LoginModule` and `CharacterRules`).

When moving a caller from a static forwarder to the interface, check the return type:
the static `SessionManager.GetOnlinePlayers` returns a `HashSet` copy and the interface
an `IEnumerable`, so a caller that does `.Contains` (`FriendsTask`) gets slower.

Modules and `SessionManager` take the DAOs they use through their constructors as they
are touched; `LobbyServerUtils.GetHandle` (84 call sites) gets an injected equivalent
when the scenario tests need per-test DAOs (Stage 6), not before.

**3d. Game family** (before Stage 4b–4d; decision 10). An `IGameFactory`, which takes the
game registry, creates the games and passes each the services it uses; `CreatePvpGame`
leaves `IGameRegistry`. `PracticeGame` and `TutorialGame` become parameters of one solo
game; `PracticeManager`, `TutorialManager` and `SoloGame.Start` fold into a
`SoloGameLauncher` service that uses the factory. The game reports its end with an event
instead of calling the matchmaking manager. To keep working: practice and tutorial games
call `DB.Get()` while their base constructor runs, and `CustomGame`'s constructor reaches
the group registry, a DAO and the notifier, and calls a virtual send method.

Without subclassing, tests reach a game once the setters of `GameInfo`, `TeamInfo`,
`Map`, `GameSummary`, `StopTime` and `GameSubType`, and `OnStatusUpdate` and
`CancelMatch`, are `protected internal`; the five test subclasses override nothing.

**3e. Hosts.** API controllers become classes with injected dependencies
(`AdminController` split by area: players, games, servers, moderation). The remaining
periodic work becomes hosted services with a cancellation token tied to shutdown:
`FriendsTask`, `AdminManager.UpdateMutedLoop`, `DiscordManager.SendServerStatusLoop`
(the other three in Stage 0). The API apps are kept and stopped at shutdown (today they
are started and forgotten).

**3f. Delete the shims.** Independent of `tournaments`, which uses none of them once it is
rebuilt (decision 8). Remove static
forwarders, `Instance` and
`BindStaticInstances`, rename `*Core` back, drop the explicit interface implementations;
`ClientNotifier.Ambient`, `Get`/`Set`/`Reset` and `ClientNotifierScope` go with them.
`TestLobby` becomes a per-test graph here at the latest.
`LobbyServices.Activate` stays: it, not `BindStaticInstances`, is what creates the services
that subscribe in their constructors before any event is raised (with 3e it becomes a
hosted service's `StartAsync`). Prometheus metric objects stay static (they cannot be
registered twice); their before-collect callbacks are registered in `LobbyMetrics`, for
the container's instances, so they do not depend on `Instance`.

Scope notes:
- `DB.Get()`: a class converted in 3c/3d takes the DAOs it uses through its constructor.
  Static helpers that remain static (`LobbyServerUtils.GetHandle` and the like) keep
  calling `DB.Get()` until Stage 5.
- Static configuration getters stay until Stage 5.
- Pure rule classes (`CharacterRules`, `InviteRules.ResolveInvitee`, `ProtocolPatcher`,
  `AccoladeUtils`) stay static.

### Stage 4b–4d — Rest of the `Game` split

Revised on 2026-11-16 after reading the code: the components are the same in spirit, but
the cuts and the order changed. Cleanest cut first. Each component reaches its game
through a narrow host interface, as `DraftController` does through `IDraftHost`.

- **4b. `MatchFinalizer`** (about 130 lines). `OnGameEnded` + `FinalizeGame` (history,
  accolades, TrustWar, stats, Discord, delays) driven by a `FinalizationPolicy`
  (accolades on/off, stats on/off, GG delay) that each subclass supplies, replacing the
  virtual hooks. Waits on the `TimeProvider`. Has to handle a game that was cancelled or
  never assembled (B9), and to terminate the game whatever throws (the reports run apart
  from it since 2026-12-01).
  `GameManager.StopAllGames` is a third way a game ends and goes through it too. Do not
  hang it on `Terminate`: `CustomGame` calls `Terminate` to unlist itself when it starts.
- **4c. `MatchCancellation`** (about 165 lines). `CancelMatch`, the connectivity checks,
  dodge logging (a cancellation policy: off for solo and custom games; the
  `DodgeReported` flag is redundant). Decide first:
  - who owns the lock that guards `PenalizedPlayers`. Today it is the game object,
    locked by both `CancelMatch` and the penalty manager (B5). Recommended: the penalty
    state becomes an object of its own, held by the game, with its own lock, and the
    penalty manager raises its events after releasing it (rule F);
  - queue priority compensation runs on cancellation and on an ending without a result,
    so it is a small component both 4b and 4c call, not part of either.
- **4d. Roster and character selection**, last, because the cut is the least clean:
  - `PvpRosterBuilder`: `FillTeam`, `AddBot`, controlling-player resolution. Only
    `PvpGame` uses it. It is not pure (it looks connections up and cancels the match when
    a player is offline), so it returns a result and the start flow cancels; randomness
    is injected. The static `PickCharacter` stays a pure function (the draft uses it).
  - `CharacterSelection`: `UpdateCharacterInfo`, `ValidateSelectedCharacter`,
    `CheckDuplicatedAndFill`, `CheckIfAllSelected`, `AssignRandomCharacter*`, for
    `PvpGame`. One lock per game guards the roster slots, shared with the draft
    (replacing the static `characterSelectionLock`); it is not held while sending or
    reading the DB, and is not taken again while held.
  - `CustomGame`'s versions stay its own (`CustomGameSelection`) and stop shadowing the
    base ones. They differ in which slots they visit, what they do to a slot, the
    duplicate rules and when they validate; a rule parameter would not cover that.
    Shared pieces are pure functions (`CharacterRules`).
- What stays in `Game` (about 600 lines): server binding and bridge events, roster
  queries, status, game info building and sending, reconnection.
- Not solved by the split: nothing serializes a game's state across threads (B5). Decide
  with 4c whether a game gets one lock or a queue of its own.
- The start flows (`PvpGame.StartGameAsync`, `CustomGame.StartCustomGameAsync`,
  `SoloGame.Launch`) stay in the subclasses and read as scripts over the components.

### Stage 5 — Consistency & hygiene

- `ILobbyModule.OnDisconnect`; `HandleClose` cleanup moves to the owning modules.
- Connection holds its protocol version (B8).
- `TimeProvider` in the remaining time-dependent code (session expiry, start-flow delays);
  replace `async void`.
- One concurrency idiom per structure; document the `SessionManager` invariant.
- Configs: cache game sub types, make `Bans` a real field of the server-side sub type
  model, migrate loaders onto `ReloadableConfig`, inject config objects.
- Move misnamespaced Framework code to real homes; align folder/project/namespace names
  (`LobbyServer2` → `CentralServer`, `Gamemode` → `GameMode`); delete dead code.
- `PatchAccountData` → versioned migrations.
- Account mutation discipline (B6): at least per-account serialization of handlers.
- Split `MatchmakingQueue` (bookkeeping / mask algebra / notification composition).

### Stage 6 — Scenario tests

After 3f (decision 9). The target: a test in which two players log in, form a group and
queue, a fake game server registers, the game starts and ends, and the result is stored —
client messages in, client messages out, on a container of its own. What it needs, beyond
a per-test graph:

- A scripted websocket for client and game server connections (`Send` drops messages
  unless the socket is open; outgoing messages are fragmented), and the endpoint mapping
  out of the static `CentralServer.Init`.
- A fake game server that answers the key challenge, with its key approved in the test's
  `GameServerKeyDao`.
- A login without the directory server (`ISessionRegistry.CreateSession`, as
  `LobbyServicesTest` does) and without `LoginModule`'s HTTP request for patch notes
  (`PatchNotesCommitsUrl` is set in the `lobby.yaml` the tests run with).
- The `TimeProvider` in the start flows (30 s selection and loadout timeouts), in the
  draft the game creates (`new DraftController(this)` falls back to the system clock), in
  finalization and in `ServerManager.DisconnectServer`; a way to await a game start,
  which the queue fires and forgets.
- Per-test DAOs everywhere on the path, including `LobbyServerUtils.GetHandle`, and
  configuration that a test can set (`LobbyConfiguration`, sub types).
- A connection registry per graph instead of the static one in `WebSocketBehaviorBase`.
- A server pool fake that can go into the container: `FakeServerPool` throws on
  `OnServerReconnected`, which `GameManager` subscribes to in its constructor.

## F. Rules for new code until the roadmap is done

- The ratchet tests in `Tests/Architecture/` (doc 11) enforce the rules below that a test
  can check; each rule names its test. Adding to one of their lists needs a reason in the
  review. A change that removes a violation also removes its line: the test fails until
  it does.
- New stateful logic is an instance class with constructor parameters, registered in
  `LobbyServices.AddLobbyServices`; no new static managers, `Get()` singletons or other
  static state (`StaticStateRatchetTest`). It takes its DAOs and a `TimeProvider` as
  parameters rather than calling `DB.Get()`, the system clock or `Task.Delay`
  (`InjectedClassPurityTest`, for the classes the container builds and the modules).
- No new `async void`: an exception in one ends the process, and nothing can wait for it
  (`AsyncVoidRatchetTest`).
- New handlers go into a module; modules take interfaces, not `X.Instance`.
- Do not hand out or accept `LobbyServerProtocol` outside `LobbyServer/Session`; grow
  `IClientConnection` or use `IClientNotifier`. `ConcreteConnectionUsageTest` fails on
  signatures that do; locals are on the reviewer.
- New draft or character-selection rules are written as pure functions with their own
  tests (as `GetDraftPhases` and `PickCharacter` were), so they move cleanly in Stage 4.
- A manager changes its state under its lock and notifies (events, `IClientNotifier`)
  after releasing it, once the change is complete. A notification runs code that may call
  back into the manager, and it must not find the state half-changed (plan 16's defect).
- A service that subscribes to another service's events in its constructor is registered
  as a singleton in `LobbyServices.AddLobbyServices`, so that `LobbyServices.Activate`
  creates it; otherwise it misses every event raised before something first resolves it
  (`ConstructorSubscriberTest`, for events declared in `CentralServer` and
  `EvoS.Framework`).
- Nothing but `LobbyMetrics.Register` calls `AddBeforeCollectCallback` (a callback cannot
  be removed). A class with metrics to refresh before a scrape gets an `internal
  CollectMetrics()`, which `LobbyMetrics` calls on the container's instance and tests call
  directly (`MetricsCallbackTest`).
- A type goes under its own assembly's namespace: nothing new under `CentralServer` or
  `EvoS.DirectoryServer` in `EvoS.Framework`, nor under `EvoS` in `CentralServer`
  (`NamespaceRatchetTest`).

## G. Decisions from completed stages still worth knowing

- Modules that need other modules get them through their constructor from the composition
  root (`CharacterModule` takes `MatchmakingModule` and `GameLifecycleModule`), not
  through `IClientConnection`.
- `Status` (`PlayerOnlineStatus`) and the game callbacks (`OnStartGame`, `OnGameAssigned`,
  `SendGameUnassignmentNotification`) deliberately live on the connection, not in
  `GameLifecycleModule`.
- `IClientNotifier` methods are no-ops for offline accounts, mirroring the old
  `?.Send(...)` call sites.
- `IHandlerRegistry.Register` throws on a duplicate message type; two modules cannot
  claim the same message.
- Manager `Instance`s are pre-initialized so that tests work without `CentralServer.Init`;
  `TestLobby` hands them out until 3c gives it a per-test graph.
- How a cycle between managers is broken: the lower service exposes an instance event on
  its interface; the higher one takes the lower one in its constructor and subscribes
  there. No static events — during startup two generations of instances exist, and a
  static event would be handled by both. The pre-initialized `Instance` is built the same
  way from the other managers' `Instance`s, so each generation is wired only to itself.
- `BindStaticInstances` runs every manager's static initializer
  (`RuntimeHelpers.RunClassConstructor`) before replacing any `Instance`: an initializer
  must see the other managers' pre-initialized instances, and the runtime may otherwise
  run it as late as the first `Instance` assignment.
- Shared objects that take a notifier while tests still swap the global one (the
  pre-initialized `Instance`s, `TestLobby`) get `ClientNotifier.Ambient`, which forwards
  each call to the current `ClientNotifier.Get()`, so a `ClientNotifierScope` reaches them.
- `DiscordManager.Start` receives the container's penalty manager, so the penalty audit
  does not depend on starting after `BindStaticInstances`; `AdminManager.Start` receives the
  container's `AccountPenaltyExpiry` the same way. Unconverted singletons get container
  services as `Start` parameters until they are converted.
- Matchmaking lock order: `Update` takes `_queueUpdateRunning`, then the group lock twice,
  releasing it before the host starts the game; the group and penalty event handlers never
  take `_queueUpdateRunning`.
- Static on purpose in matchmaking: `MatchmakingQueue.SelectMap` (also used by `PvpGame`),
  the Prometheus metric objects, sub type loading through `GameModeManager`
  (configuration, Stage 5).
- A promotion raises `OnMembersChanged` like a join or a leave, so a queued group leaves
  the queue when its leader changes.
- A session's solo group is created without the join side effects (no notifications, no
  sub type filtering): the player is not online yet.
