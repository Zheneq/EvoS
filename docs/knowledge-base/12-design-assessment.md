# 12 – Design Assessment & Refactoring Roadmap

Goal: clearer, more modular, more testable. This doc lists the shortcomings observed in
docs 01–11, why they matter, and a staged refactoring plan that respects the constraint
that this is a live, working emulator (wire compatibility with an unmodifiable client and
game server must be preserved).

Last full review: 2026-11-15 (after Stage 4a and Stage 3a–3c through the matchmaking
manager). Per-step logs of completed work are not kept here; they are in the git history
of this file and of `docs/plans/`. What a completed step left behind that is still worth
knowing is in section G; the resulting design is described in docs 03–06.

## A. Status at a glance

| Stage | State | What is left |
|-------|-------|--------------|
| 1 – Handler modules | Done | `LobbyServerProtocol` registers no handlers; the draft ones moved to `DraftModule` |
| 2 – `IClientNotifier` | Done | Nothing; the notifier no longer needs the concrete connection type |
| 3 – De-static the managers | 3a and 3b done; 3c done through the matchmaking manager (items 1–4): one composition root (`LobbyServices`), no cycles between the converted managers, modules and `LobbyServerProtocol` use injected interfaces only for them, nothing outside `LobbyServer/Session` has `LobbyServerProtocol` in a signature | ~120 static manager and notifier call sites, all in classes not converted yet; 3c items 5–7; 3d–3f; the defects in B9 |
| 4 – Split `Game` | 4a done: the draft is a `DraftController` (state, phase loop, requests, one lock) that reaches the game through `IDraftHost` and waits on an injected `TimeProvider` | 4b–4d; `Game.cs` is 1,419 lines (was 1,997) |
| 5 – Hygiene | `PatchAccountData` and the temp-account fallback done | Everything else |

Tests: 597, all passing. New features mostly came with tests, and the tests show where the
seams are still missing: character selection and penalty tests subclass `PvpGame(null)` or
`Game` to reach protected members (`CharacterSelectionTest`, `QueuePenaltyIssueTest`), and
no test runs a manager against a real connection's callbacks (doc 11), which is how the
first defect in B9 got through.

## B. Shortcomings

### B1. Static singletons / global state (highest impact)

Seven managers are instance classes behind interfaces, registered in DI and built from
constructor parameters: `SessionManager`, `GroupManager`, `ServerManager`, `GameManager`,
`MatchmakingManager`, `QueuePenaltyManager`, `QueuePriorityManager`, plus the client
notifier. Modules and `LobbyServerProtocol` reach them through injected interfaces. Each
still keeps a static `Instance` and static forwarders for the callers that are not
converted: ~55 `SessionManager.X`, ~10 each for `GroupManager`, `GameManager`,
`ServerManager`, `MatchmakingManager` and `QueuePenaltyManager`, and 17
`ClientNotifier.Get()` call sites — in `Game` and its subclasses, the managers below,
Discord, the API controllers and the periodic tasks.

Not converted at all: `CustomGameManager`, `FriendManager` (~25 call sites each),
`GameServerKeyManager`, `PracticeManager`, `TutorialManager` (static classes);
`ChatManager`, `DiscordManager`, `AdminManager`, `StatsApi` (`Get()` singletons);
`DB.Get()` (~210 call sites); `EvosConfiguration`, `LobbyConfiguration` and `GameData`
(static-lazy).

The half-converted state costs more than either end state: a forwarded manager method is
declared four times (interface, static forwarder, explicit implementation, `*Core`), and
production runs two generations of each manager for a moment at startup (the
pre-initialized `Instance` and the container's).

Consequences for the unconverted part: state leaks between tests that share `X.Instance`,
hidden dependencies, initialization-order fragility.

### B2. God classes

- `Game` (1,997 lines; 1,410 after Stage 4a): server binding, roster, team assembly, bot
  filling, character validation, duplicate resolution, dodge handling, queue priority
  compensation, penalties bookkeeping (`PenalizedPlayers`), result finalization,
  Discord/Elo/TrustWar/stats integration. `SoloGame` uses almost none of it and switches
  the rest off through virtual hooks (`ShouldProcessAccolades`, `ShouldSendStats`,
  `GetFinalizeGameDelay`, `LogDodge`).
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
- `EvoS.DirectoryServer` is a 1-file project whose actual logic lives in Framework.

### B4. Coupling to the concrete connection

Resolved for the type: `SessionManager.GetClientConnection` returns `IClientConnection`,
and no type outside `LobbyServer/Session` has a field, property, parameter or return type
of `LobbyServerProtocol` (`ConcreteConnectionUsageTest`; it cannot see locals, and the
accept path in `CentralServer` and the registration in `LobbyServices` do name the type).
`LobbyServerProtocol`'s public surface is exactly the interface. Queue selection and ready
state are kept by the group registry, not read from connections (doc 06).

What is left: the interface has 31 members. Role interfaces (`IGameParticipant`,
`IQueueParticipant`, ...) are easier to cut once the `Game` split (Stage 4) has removed
more members from it; revisit then.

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
  atomically).
- Sync-over-async (`Send` → `.GetAwaiter().GetResult()`), `async void`
  (`Game.OnServerDisconnect`, 15 in `DiscordManager`), periodic tasks started with
  `Task.Run` and `CancellationToken.None`.
- Group notifications are sent while the group lock is held when the change comes through
  a join (the leave half notifies inside the join's lock), and they block on socket
  writes.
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

### B9. Known defects (review of 2026-11-15)

Found when the work of plans 01–15 was reviewed. Plans for them are in
[`docs/plans/`](../plans/), 16–19.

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
  (`ISessionRegistry.OnSessionEnded`), and the public `LeaveGroup` is gone.
  Still open, from reading, not reproduced:
  - the old socket's `HandleClose` still notifies the current game
    (`OnPlayerDisconnectedFromLobby`) and clears custom game invites for an account whose
    new session is alive;
  - `OnPlayerDisconnect` tells an old connection from the current one by session token,
    and a login with `hasLiveGame` keeps the token. If the old socket's close arrives
    after the new connection has registered, it ends the new session. Comparing the
    connection itself would be exact.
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
- **A player may be able to ban twice in one ban sub-phase** (from reading; not
  reproduced; see the TODO in `DraftController.Ban`). No plan yet.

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

Order: 4a (draft) → 3a–3c (DI foundation and managers) → 4b–4d with 3d (rest of `Game`,
game factory) → 3e–3f (hosts, delete shims) → 5. Draft goes first because it is the most
actively changed code and needs almost nothing from the managers. Every step is one
reviewable change with no behavior change unless stated.

Plans 01–15 (Stage 4a, then Stage 3a, 3b and 3c through the matchmaking manager) have
been carried out and removed; they are in the git history of `docs/plans/`. That folder
now holds the open plans, numbered in execution order: 16–19, the fixes for B9.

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
ServerPool ← GameRegistry ← GameFactory          Matchmaking → GameRegistry
modules, API controllers, periodic tasks → any of the above
```

Signals in the other direction are events, not references.

**3a. Composition root.** Done, except for the API servers, which move to 3e (their
controllers are static classes that cannot consume registrations yet).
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
| Session → Game | `CreateSession` asked `GameManager`; shutdown called `StopAllGames` | `CreateSession(..., hasLiveGame)`, answered by the directory server; `CentralServer.Stop` stops the games first |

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
   forwarders stay for `Game`, `CustomGame`, `SoloGame`, `ChatManager`,
   `MapPickBanSession`, `GameModeManager`, Discord, `StatusController`, `AdminController`,
   `CentralServer` and the periodic tasks. Still static inside them besides
   configuration: `GroupMessages` and log lines look handles up through
   `LobbyServerUtils.GetHandle` (`DB.Get()`), and `Game.StopTime`, which the penalty
   manager compares with its own clock, is set from `DateTime.UtcNow` until `Game` gets
   the clock (3d).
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

**3f. Delete the shims.** Remove static forwarders, `Instance` and
`BindStaticInstances`, rename `*Core` back, drop the explicit interface implementations;
`ClientNotifier.Ambient`, `Get`/`Set`/`Reset` and `ClientNotifierScope` go with them.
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

## F. Rules for new code until the roadmap is done

- New stateful logic is an instance class with constructor parameters, registered in
  `LobbyServices.AddLobbyServices`; no new static managers and no new `Get()` singletons.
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
  creates it; otherwise it misses every event raised before something first resolves it.
- Nothing but `LobbyMetrics.Register` calls `AddBeforeCollectCallback` (a callback cannot
  be removed). A class with metrics to refresh before a scrape gets an `internal
  CollectMetrics()`, which `LobbyMetrics` calls on the container's instance and tests call
  directly.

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
  does not depend on starting after `BindStaticInstances`.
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
