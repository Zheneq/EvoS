# 12 – Design Assessment & Refactoring Roadmap

Goal: clearer, more modular, more testable. This doc lists the shortcomings observed in
docs 01–11, why they matter, and a staged refactoring plan that respects the constraint
that this is a live, working emulator (wire compatibility with an unmodifiable client and
game server must be preserved).

Last full review: 2026-11-13 (after the practice/tutorial, custom game invite, queue
requirement and multilancer draft features). Per-step logs of the completed work were
removed in that review; they are in the git history of this file.

## A. Status at a glance

| Stage | State | What is left |
|-------|-------|--------------|
| 1 – Handler modules | Done | `LobbyServerProtocol` registers no handlers; the draft ones moved to `DraftModule` (plan 02) |
| 2 – `IClientNotifier` | Done | Nothing; the notifier no longer needs the concrete connection type (plan 10) |
| 3 – De-static the managers | **Interfaces and shims**; one composition root (`LobbyServices`) and one test construction point (`TestLobby`) (plan 05); the server ↔ game cycle is broken (plan 06); `SessionManager` calls no other manager (plan 07); `GroupManager` calls nothing in matchmaking (plan 08); modules and `LobbyServerProtocol` reach the session, group, game and matchmaking managers only through injected interfaces (plan 09); nothing outside `LobbyServer/Session` depends on `LobbyServerProtocol` (plan 10); the client notifier is a registered service and `GameLifecycleModule` receives it (plan 12); `GroupManager` uses only what its constructor receives, apart from configuration (plan 13); `QueuePenaltyManager` and `QueuePriorityManager` are instances on an injected clock, and the penalty ↔ matchmaking cycle is broken (plan 14); `MatchmakingManager` and `MatchmakingQueue` use only what their constructors receive, apart from configuration, and a queue reaches its manager through `IQueueHost` (plan 15) | ~120 static manager and notifier call sites; the remaining cycles between managers; 3c items 5–7 (`ServerManager`/`GameManager`/bridge, `CustomGameManager`, then chat, friends, admin, Discord); several managers not converted at all (see C, Stage 3) |
| 4 – Split `Game` | 4a done: the draft is a `DraftController` (state, phase loop, requests, one lock) that reaches the game through `IDraftHost` and waits on an injected `TimeProvider` (plans 01–04) | 4b–4d; `Game.cs` is 1,410 lines (was 1,997) |
| 5 – Hygiene | `PatchAccountData` and the temp-account fallback done | Everything else |

Tests: 597, all passing. New features mostly came with tests, and the tests show where the
seams are missing: draft and character selection tests subclass `PvpGame(null)` to reach
protected members (`DraftBotPickTest`, `DraftTradeTest`, `CharacterSelectionTest`,
`QueuePenaltyIssueTest`).

## B. Shortcomings

### B1. Static singletons / global state (highest impact)

Five managers (`SessionManager`, `GroupManager`, `ServerManager`, `GameManager`,
`MatchmakingManager`) are instance classes behind interfaces, registered in DI, but each
keeps a static `Instance` and a static forwarder for every method, and that static surface
is what the code uses: ~80 `SessionManager.X`, ~45 `GroupManager.X`, ~40 `GameManager.X`,
~30 `MatchmakingManager.X` call sites. Only `GroupModule`, `MatchmakingModule` and one call
in `GameLifecycleModule` go through an injected interface; `LobbyServerProtocol` receives
`ISessionRegistry` and never uses it.

Not converted at all: `CustomGameManager`,
`FriendManager`, `GameServerKeyManager`, `PracticeManager`, `TutorialManager` (static
classes); `ChatManager`, `DiscordManager`, `AdminManager`, `StatsApi` (`Get()`
singletons); `DB.Get()` (~200 call
sites); `EvosConfiguration`, `LobbyConfiguration` and `GameData` (static-lazy).

Everything added since Stage 3 was written against the statics, including two new static
managers. The half-converted state costs more than either end state: every manager method
is declared four times (interface, static forwarder, explicit implementation, `*Core`),
and the dependency graph is still hidden.

Consequences: state leaks between tests (they share `X.Instance`), hidden dependencies,
initialization-order fragility, and no way to construct a subsystem in isolation.

### B2. God classes

- `Game` (1,997 lines; 1,410 after Stage 4a): server binding, roster, team assembly, bot
  filling, character validation, duplicate resolution, dodge handling, queue priority
  compensation, penalties bookkeeping (`PenalizedPlayers`), result finalization,
  Discord/Elo/TrustWar/stats integration. `SoloGame` uses almost none of it and switches
  the rest off through virtual hooks (`ShouldProcessAccolades`, `ShouldSendStats`,
  `GetFinalizeGameDelay`, `LogDodge`).
- `MatchmakingQueue` (791 lines): queue bookkeeping + sub-type mask algebra + match
  scoring orchestration + client notification composition. Its constructor takes ten
  parameters since plan 15, deliberately not hidden behind a parameter object: the split
  in Stage 5 is the fix.
- `AdminController` (820 lines, static) after the admin panel rework.
- Growing: `GameLifecycleModule` (644 lines; custom game invites are ~180 of them) and
  `GroupModule` (589).

### B3. Layering violations & naming drift

- Framework hosts app-layer logic under foreign namespaces (`EvoS.DirectoryServer.Account.LoginManager`
  in `EvoS.Framework/DataAccess/`, `InventoryManager`, `CharacterManager`, lobby config
  types in `CentralServer.LobbyServer.Config`) — see doc 08.
- Folder `LobbyServer2` / project `CentralServer` / namespace `CentralServer.LobbyServer`;
  folder `GameMode` / namespace `Gamemode`.
- Two `CharacterManager`s disambiguated by using-aliases.
- `EvoS.DirectoryServer` is a 1-file project whose actual logic lives in Framework.

### B4. Coupling to the concrete connection

Resolved for the type (plan 10, 2026-11-14): `SessionManager.GetClientConnection` returns
`IClientConnection` without a downcast, and no type outside `LobbyServer/Session` has a
field, property, parameter or return type of `LobbyServerProtocol`
(`ConcreteConnectionUsageTest`). `IClientConnection` grew the members the call sites used
(`LeaveGame`, `OnGameAssigned`, `IsInGame`, `IsInCharacterSelect`, `IsInGroup`,
`RefreshGroup`, `RefreshFriendList`, `SendSystemMessage(string)`, `Broadcast`);
`LobbyServerProtocol`'s public surface is now exactly the interface. The group callbacks
`OnJoinGroup`/`OnLeaveGroup`/`OnGroupDisbanded` it also gained were removed again in
plan 12: the group manager sends those refreshes through `IClientNotifier`.

Queue selection and ready state (`IsReady`, `SelectedGameType`, `GetSubTypeMask`,
`SetGameType`) used to be read from each member's connection; since plan 11 the group
registry keeps them (doc 06) and they are off the interface.

The interface has 30 members. Role interfaces (`IGameParticipant`, `IQueueParticipant`, ...)
are easier to cut once the `Game` split (Stage 4) has removed more members from it;
revisit then.

### B5. Concurrency

- `Game.characterSelectionLock` is `public static`: character selection outside the draft
  serializes on one global lock across all games, shared with `CustomGame`.
- `lock (this)` in `Game.CancelMatch`.
- `lock (SessionInfos)` around a `ConcurrentDictionary`; plain `Dictionary` + `lock` in
  `ServerManager`/`CustomGameManager`/`GroupManager`.
- `GroupInfo` is only safe by convention. `Members` is a plain `List<long>` changed by
  the public `AddPlayer`/`RemovePlayer`, which nothing but the group manager's lock
  guards, yet it is handed out live (`GetGroupMembers` returns the list itself) and
  iterated without the lock (`MatchmakingModule`, `GroupManager.GetGroupInfoCore`,
  `MatchmakingQueue`). `GetGroup`/`GetGroups` read the `ActiveGroups` dictionary without
  the lock too. Only the ready set is safe on its own (an immutable set swapped
  atomically, plan 11).
- Sync-over-async (`Send` → `.GetAwaiter().GetResult()`), `async void`
  (`Game.OnServerDisconnect`, 15 in `DiscordManager`), periodic tasks started with
  `Task.Run` and `CancellationToken.None`.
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
- `HandleClose` does cleanup for four subsystems inline (game, custom game invites,
  session, group). `ILobbyModule` still has no `OnDisconnect` hook.
- Dead code: `QuestManager` stub, disabled queue types (`Ranked`, `Custom` queues
  commented out).
- `CustomGame` carries its own near-copies of `CheckIfAllSelected` (shadowed with `new`)
  and `IsCharacterUnavailable`.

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
| Group invite rework, `InviteRules` | `GroupModule`, shared static rules | Good | Done: hands out `IClientConnection` (plan 10) |
| Multilancer / procedural draft, bot picks | `Game` + handlers on the connection | Worst fit: grew both halves of the split draft | Done: Stage 4a moved it into `DraftController` + `DraftModule` |
| Queue requirements, `ProtocolPatcher` | Framework types + patch step in `SendImpl` | Good | B8 (cache protocol version) |
| Asymmetric sub types | `AsymmetricSubType`, `MatchmakingQueue`, `GameModeManager` | OK; adds to `MatchmakingQueue` and config sprawl | Stage 5 |
| Queue penalties (leave time, pardons) | `QueuePenaltyManager` (an instance since plan 14), state on `Game.PenalizedPlayers` | Well tested through `TestGame`; state lives in the wrong class | Stage 4c |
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

Order: 4a (draft) → 3a–3c (DI foundation and managers) → 4b–4d with 3d (rest of `Game`,
game factory) → 3e–3f (hosts, delete shims) → 5. Draft goes first because it is the most
actively changed code and needs almost nothing from the managers. Every step is one
reviewable change with no behavior change unless stated.

Step-by-step plans for the first fifteen actions (Stage 4a, then Stage 3a, 3b and 3c
through the matchmaking manager) are in [`docs/plans/`](../plans/), numbered in
execution order.

Decisions taken on 2026-11-14:

4. **`TimeProvider`** is the clock abstraction for converted classes; no project-defined
   `IClock`.
5. **Queue selection state is split by owner**: game type and per-member ready state on
   `GroupInfo`; each player's requested sub type mask kept per player for the life of the
   session, because the client never re-sends it after leaving a group (plan 11).
6. **`QueuePenaltyManager` is converted as is**; splitting account-level blocks from
   game-level policy waits for Stage 4c.

### Stage 4a — `DraftController` (also finishes Stage 1)

Done 2026-11-14 (plans 01–04); doc 04 describes the result.

- `DraftController` in `BridgeServer/` owns `RankedResolutionPhaseData`, the phase list,
  the deck, sub-phase timing, bot picks and auto-lock on timeout. Created by `PvpGame` and
  `CustomGame` only when the sub type has `RankedFreelancerSelection`; `Game.Draft` is
  null otherwise.
- The request side becomes methods on it — `Hover`, `Ban`, `Select`, `Trade` — taking
  the account id and request data and returning success or a `LocalizationPayload`
  failure. The handlers move to a `DraftModule` that only resolves `CurrentGame?.Draft`,
  calls the method and sends the response.
- One private per-game lock guards all draft state, on both the request side and the
  phase loop. This is the one intended behavior change: it closes the acknowledged race.
  `GetRankedResolutionPhaseData`/`SetRankedResolutionPhaseData`, `UpdatePlayersInDeck`
  and `PlayersInDeck` stop being public.
- What the controller needs from the game goes through a narrow interface (roster lookup,
  send per-player snapshot, cancel match, connectivity check), so tests construct a
  controller with a fake instead of subclassing `PvpGame`.
- Time goes through an injected `TimeProvider` (default `TimeProvider.System`), which
  lets tests run a whole draft without waiting.
- `DraftPhasesTest`, `DraftBotPickTest`, `DraftTradeTest` move onto the controller; add
  tests for the four request methods (wrong phase, not on deck, taken character, double
  lock-in, fill roles, trade offer/accept/reject, trade with a bot).
- Current behavior found by `DraftControllerTest` (plan 03). Fixed in plan 04: `Hover`, `Ban`
  and `Select` threw `NullReferenceException` for an account with no slot in the game; they
  now fail like `Trade` does. Kept as is for now:
  - A `Select` that fails because the player is not on deck (or the character is taken)
    still sets the player's intention to that character and marks it `Selected` in
    `UnselectedPlayerStates`.
  - The trade sub-phase is monitored with an empty placeholder slot, which counts as
    human-controlled, so it always lasts its full timeout, even with only bots drafting.

### Stage 3 — Finish dependency injection

Target dependency direction (arrows point at what a class may take in its constructor):

```
Session ← ClientNotifier ← Group ← QueuePenalty/Priority ← Matchmaking
ServerPool ← GameRegistry ← GameFactory          Matchmaking → GameRegistry
modules, API controllers, periodic tasks → any of the above
```

Signals in the other direction are events, not references.

**3a. Composition root.** One `AddLobbyServices(IServiceCollection)` used by
`CentralServer.Init`. The admin and user API servers build their own `WebApplication`s,
so they register the same singleton *instances* from the main container. In `Tests/Lib`,
a `TestLobby` helper builds a fresh graph per test (mock DAOs, `RecordingClientNotifier`),
replacing the shared `X.Instance` and `ClientNotifierScope`.

Done 2026-11-14 (plan 05), except for the API servers, which move to 3e: their
controllers are static classes that cannot consume registrations yet.
`LobbyServices.AddLobbyServices` holds the registrations and
`LobbyServices.BindStaticInstances` the transitional `X.Instance` assignments (3f deletes
it). All tests build modules, connections and the protocol through `TestLobby`, which still
hands out the shared `X.Instance`s; it becomes a per-test graph as 3c converts the
managers, without the tests changing again.

**3b. Break the cycles** (each is a small change on its own). The pattern: the lower
service exposes an instance event on its interface; the higher one takes the lower one in
its constructor and subscribes there; the pre-initialized static is built the same way
(`new GameManager(ServerManager.Instance, QueuePenaltyManager.Instance)`), so each pair is
wired only to itself. No
static events. `BindStaticInstances` runs every manager's static initializer
(`RuntimeHelpers.RunClassConstructor`) before replacing any `Instance`: an initializer must
see the other managers' pre-initialized instances, and without an explicit static
constructor the runtime may run it as late as the first `Instance` assignment.

| Cycle | Today | Break |
|-------|-------|-------|
| Server ↔ Game | `ServerManager.AddServer` calls `GameManager.ReconnectServer` | Done (plan 06): `IServerPool.OnServerReconnected` event, raised still under the pool lock; `GameManager(IServerPool)` subscribes |
| Session ↔ Group | `SessionManager` creates the solo group on connect; `GroupManager` reads connections | First half done (plan 07): `ISessionRegistry.OnSessionStarting`, raised where `CreateGroup` was called; `GroupManager(ISessionRegistry)` creates the solo group without the join side effects, which also ended the "missing leader" error logged at every login. The unused static `OnPlayerConnected`/`OnPlayerDisconnected` were deleted. Second half done (plan 13): `GroupManager` reads connections through the injected `ISessionRegistry` |
| Group ↔ Matchmaking | `GroupManager` removes groups from the queue | Done (plan 08): `IGroupRegistry.OnMembersChanged`, raised where the queue removal was; `MatchmakingManager(IGroupRegistry)` dequeues the group and re-filters its sub types. `UpdateSelectedSubTypes` and the left-the-queue notifications moved to `MatchmakingManager`. A promotion now raises the event too (it used to leave a queued group in the queue when the sub-type mask did not change) |
| Penalty ↔ Matchmaking | `QueuePenaltyManager` removes the group from the queue | Done in 3c with the penalty service conversion (plan 14), not in 3b: a static event would be handled by two generations of instances during startup. `IQueuePenaltyManager.QueueBlockApplied` is raised where the queue removal was (any block but a pardon); `MatchmakingManager(IGroupRegistry, IQueuePenaltyManager)` looks up the player's group and removes it from the queue |
| Session → Game | `CreateSession` asks `GameManager` whether to keep the token; shutdown calls `StopAllGames` | Done (plan 07): `CreateSession(..., hasLiveGame)`, the directory server asks `GameManager`; `CentralServer.Stop` calls `StopAllGames` before `OnServerShutdown` |

**3c. Convert consumers, bottom-up.** For each class: add constructor parameters for
what it uses, replace static calls, update tests to `TestLobby`. Order:

1. Remaining modules and `LobbyServerProtocol` itself (`LoginModule`, `ChatModule`,
   `FriendModule`, `CharacterModule`, `AdminModule`, the static leftovers in
   `MatchmakingModule`/`GameLifecycleModule`/`GroupModule`).
   Done 2026-11-14 for the managers that have interfaces (plan 09): modules and
   `LobbyServerProtocol` take `ISessionRegistry`, `IGroupRegistry`, `IGameRegistry` and
   `IMatchmakingManager` in their constructors; `OnPlayerConnect`/`OnPlayerDisconnect` are
   on `ISessionRegistry` and `SessionToken` on `IClientConnection`. The four lines that
   still needed the static lookup moved to the injected registry in plan 10. Calls to
   managers that are still static classes (`CustomGameManager`, `FriendManager`,
   `ChatManager`, ...) move when those are converted.
2. `IClientConnection` grows the members listed in B4 so that nothing needs the concrete
   type; queue selection and ready state move from `MatchmakingModule` to group/session
   state that `GroupManager` owns, which removes its reads of member connections.
   First half done 2026-11-14 (plan 10): `GetClientConnection` returns
   `IClientConnection` everywhere, the delegating properties and other unused members of
   `LobbyServerProtocol` are gone, and `ConcreteConnectionUsageTest` keeps it that way.
   Second half done 2026-11-14 (plan 11): the game type and ready flags are on `GroupInfo`,
   each player's requested sub type mask is kept by `GroupManager`, and `GroupManager`
   reads a member's connection only for `IsInGame`/`CurrentGame` in `GetMemberData`.
3. `ClientNotifier` becomes an injected instance.
   Done 2026-11-14 (plan 12): `SessionManagerClientNotifier` takes `ISessionRegistry` and is
   registered as the `IClientNotifier` singleton; `BindStaticInstances` installs it as
   `ClientNotifier.Get()`, so the static access point and injected consumers share one
   object. `LobbyServerProtocol` passes it to `GameLifecycleModule`. The 40 other
   `ClientNotifier.Get()` calls are in classes not converted yet and move with them.
   Shared objects that take a notifier while tests still swap the global one
   (`TestLobby` now; the pre-initialized `X.Instance`s in the next steps) get
   `ClientNotifier.Ambient`, which forwards each call to the current `Get()`. 3f deletes
   `Ambient`, `Get`/`Set`/`Reset` and `ClientNotifierScope`.
   The notifier's `NotifyJoinedGroup`/`NotifyLeftGroup`/`NotifyGroupDisbanded` and the
   connection callbacks behind them are gone: `GroupManager` calls
   `MarkFriendListForUpdate` (and `BroadcastRefreshGroup` for the player who left)
   itself. The callbacks also cleared the ready flag, which `GroupInfo.RemovePlayer`
   already does.
4. `GroupManager`, then `QueuePenaltyManager`/`QueuePriorityManager` (static → instance),
   then `MatchmakingManager` with `MatchmakingQueue`.
   `GroupManager` done 2026-11-14 (plan 13), the template for the others: it takes
   `ISessionRegistry`, `IClientNotifier` and `AccountDao` (now registered in
   `AddLobbyServices`), and the pre-initialized `Instance` gets `SessionManager.Instance`,
   `ClientNotifier.Ambient` and `DB.Get().AccountDao`. `GroupManagerTest` builds one per
   test and needs no collection. The static forwarders and `*Core` methods stay until their
   callers are converted: `ChatManager`, `CustomGame`, `SoloGame`, `MapPickBanSession`,
   `StatusController`, `DiscordLobbyUtils`, `GroupsTask`, and tests
   (`QueuePenaltyManager` left the list in plan 14, `MatchmakingManager` and
   `MatchmakingQueue` in plan 15). Two static reads are left besides configuration: `GroupMessages` looks up
   handles through `LobbyServerUtils.GetHandle` (`DB.Get()`), and request expiry uses
   `DateTime.UtcNow` until `GroupsTask` becomes a hosted service (3e).
   `QueuePenaltyManager`/`QueuePriorityManager` done 2026-11-15 (plan 14), converted as
   is: `QueuePenaltyManager(AccountDao, IGroupRegistry, IClientNotifier, TimeProvider)` and
   `QueuePriorityManager(TimeProvider)` (`TimeProvider.System` is now registered), the
   pre-initialized `Instance`s built like `GroupManager`'s. Their events are instance
   events; `DiscordManager.Start` receives the container's penalty manager, so the audit
   does not depend on running after `BindStaticInstances`. `GameManager`,
   `MatchmakingModule` (through `LobbyServerProtocol`) and `MatchmakingManager` take
   `IQueuePenaltyManager`. Static forwarders stay for `Game` (penalties ×3, priority ×1) and
   `AdminController`; the two `MatchmakingQueue` used went in plan 15. `QueuePenaltyClockTest` and
   `QueuePriorityManagerTest` build one per test on a `FakeTimeProvider`. Left as is:
   handles in log lines and the groupmate message come from `LobbyServerUtils.GetHandle`,
   and `Game.StopTime`, which `IssueQueuePenalties` compares with the manager's clock, is
   still set from `DateTime.UtcNow` until `Game` gets the clock (3d).
   `MatchmakingManager`/`MatchmakingQueue` done 2026-11-15 (plan 15). The manager takes
   `ISessionRegistry` (the leader's connection, which the plan had missed), `IGroupRegistry`,
   `IQueuePenaltyManager`, `IQueuePriorityManager`, `IGameRegistry`, `IServerPool`,
   `IClientNotifier`, `AccountDao`, `MatchHistoryDao` (now registered) and `TimeProvider`,
   and creates its queues with them. A queue reaches its manager through the internal
   `IQueueHost` (`Enabled`, `StartGameAsync`, `UpdateSelectedSubTypes`) instead of the
   manager's statics, and passes its `AccountDao` to the matchmakers (their `DB.Get()`
   convenience constructors are gone, and so is the static `GroupManager.Lock`, which only
   the queue used). The lock order is
   unchanged: `Update` takes `_queueUpdateRunning`, then the group lock twice, releasing it
   before the host starts the game; the event handlers never take `_queueUpdateRunning`.
   Forwarders without callers are gone; the rest stay for `Game`, `GameModeManager`,
   `DiscordBotWrapper`, `StatusController`, `AdminController`, `CentralServer` and
   `MatchmakingTask`. Static on purpose: `MatchmakingQueue.SelectMap` (also used by
   `PvpGame`), the Prometheus metrics, sub type loading through `GameModeManager`
   (configuration, Stage 5). `MatchmakingQueueTest` and `MatchmakingManagerTest` build one
   per test with no collection; they replace `GroupMembersChangedTest` and
   `QueueBlockAppliedTest`. `TestLobby` still hands out the static `MatchmakingManager`.
5. `ServerManager`, `GameManager`, `GameServerKeyManager`, `BridgeServerProtocol`
   (resolved from DI like `LobbyServerProtocol`).
6. `CustomGameManager` (static → instance, owning `CustomGameInvites`); custom game
   handlers split out of `GameLifecycleModule` into a `CustomGameModule`.
7. `ChatManager`, `FriendManager`, `AdminManager`, `StatsApi`, `TrustWarManager`,
   `DiscordManager` and its helpers.

**3d. Game family** (together with Stage 4): `Game` takes one `GameServices` bundle
(registries, notifier, penalties, DAOs, `TimeProvider`) because the hierarchy is deep and tests
subclass it; the components extracted in Stage 4 take only the narrow dependencies they
use. An `IGameFactory` creates `PvpGame`, `CustomGame`, `PracticeGame` and
`TutorialGame`; `PracticeManager`, `TutorialManager` and `SoloGame.Start` fold into a
`SoloGameLauncher` service that uses it.

**3e. Hosts.** API controllers become classes with injected dependencies
(`AdminController` split by area: players, games, servers, moderation). The four periodic
tasks become hosted services with a cancellation token tied to shutdown.

**3f. Delete the shims.** Remove static forwarders and `Instance`, rename `*Core` back,
drop the explicit interface implementations. Prometheus metric objects stay static
(they cannot be registered twice).

Scope notes:
- `DB.Get()`: a class converted in 3c/3d takes the DAOs it uses through its constructor.
  Static helpers that remain static (`LobbyServerUtils.GetHandle` and the like) keep
  calling `DB.Get()` until Stage 5.
- Static configuration getters stay until Stage 5.
- Pure rule classes (`CharacterRules`, `InviteRules.ResolveInvitee`, `ProtocolPatcher`,
  `AccoladeUtils`) stay static.

### Stage 4b–4d — Rest of the `Game` split

- **4b. `TeamAssembler` + `CharacterSelection`.** `FillTeam`, `AddBot`, `PickCharacter`,
  controlling-player resolution → `TeamAssembler` (pure given roster inputs and an account
  lookup). `UpdateCharacterInfo`, `ValidateSelectedCharacter`, `CheckDuplicatedAndFill`,
  `CheckIfAllSelected`, `AssignRandomCharacter*` → `CharacterSelection` with a per-game
  lock replacing the static `characterSelectionLock`. `CustomGame`'s shadowed copies
  become a rule parameter. Created by `PvpGame`/`CustomGame` only.
- **4c. `MatchCancellation`.** `CancelMatch`, connectivity checks, dodge logging, queue
  priority compensation and the `PenalizedPlayers` state, behind the penalty service.
- **4d. `MatchFinalizer`.** `OnGameEnded` + `FinalizeGame` (history, Elo, accolades,
  TrustWar, stats, Discord, delays) driven by a `FinalizationPolicy` (accolades on/off,
  stats on/off, GG delay, dodge reporting) that each subclass supplies, replacing the
  virtual hooks.
- What stays in `Game`: server binding and bridge events, roster queries, status,
  game info building and sending, reconnection.
- The start flows (`PvpGame.StartGameAsync`, `CustomGame.StartCustomGameAsync`,
  `SoloGame.Launch`) stay in the subclasses and read as scripts over the components.

### Stage 5 — Consistency & hygiene

- `ILobbyModule.OnDisconnect`; `HandleClose` cleanup moves to the owning modules.
- Connection holds its protocol version (B8).
- `TimeProvider` in the remaining time-dependent code (session expiry, group request
  expiry, start-flow delays); replace `async void`.
- One concurrency idiom per structure; document the `SessionManager` invariant.
- Configs: cache game sub types, make `Bans` a real field of the server-side sub type
  model, migrate loaders onto `ReloadableConfig`, inject config objects.
- Move misnamespaced Framework code to real homes; align folder/project/namespace names
  (`LobbyServer2` → `CentralServer`, `Gamemode` → `GameMode`); delete dead code.
- `PatchAccountData` → versioned migrations.
- Account mutation discipline (B6): at least per-account serialization of handlers.
- Split `MatchmakingQueue` (bookkeeping / mask algebra / notification composition).

## F. Rules for new code until the roadmap is done

- New stateful logic is an instance class with constructor parameters, registered in
  `CentralServer.Init`; no new static managers and no new `Get()` singletons.
- New handlers go into a module; modules take interfaces, not `X.Instance`.
- Do not hand out or accept `LobbyServerProtocol` outside `LobbyServer/Session`; grow
  `IClientConnection` or use `IClientNotifier`. `ConcreteConnectionUsageTest` fails on
  signatures that do; locals are on the reviewer.
- New draft or character-selection rules are written as pure functions with their own
  tests (as `GetDraftPhases` and `PickCharacter` were), so they move cleanly in Stage 4.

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
