# 12 – Design Assessment & Refactoring Roadmap

Goal: clearer, more modular, more testable. This doc lists the shortcomings observed in
docs 01–11, why they matter, and a staged refactoring plan that respects the constraint
that this is a live, working emulator (wire compatibility with an unmodifiable client and
game server must be preserved).

Last full review: 2026-12-03, against master at `ff14f2a`. The refactoring branches are
merged into master; `tournaments` stays a separate branch (decision 8). Completed steps are
described by the design in docs 03–07, and their history is in git; section G keeps the
decisions from them that are still worth knowing. The review changed the order of the
remaining steps (section E).

## A. Status at a glance

| Stage | State | What is left |
|-------|-------|--------------|
| 0 – Cheap wins and test foundation | Done: ratchet tests for section F, shared test helpers, in-memory DAOs, all DAOs in the container, the hosts get the lobby's services, a shutdown service, hosted periodic services | — |
| 1 – Handler modules | Done | — |
| 2 – `IClientNotifier` | Done | — |
| 3 – De-static the managers | 3a, 3b; 3c items 1–6: one composition root (`LobbyServices`), no cycles between the converted managers, modules and `LobbyServerProtocol` use injected interfaces only for them, nothing outside `LobbyServer/Session` has `LobbyServerProtocol` in a signature | The callers of the converted managers' static forwarders and of `ClientNotifier.Get()`, and the statics left inside converted classes (B1); 3c items 7–8; 3d–3f |
| 4 – Split `Game` | 4a: the draft is a `DraftController` behind `IDraftHost`; 4b: the end of the game is a `MatchFinalizer` behind `IFinalizationHost` | 4c, 4d |
| 5 – Hygiene | `PatchAccountData` writes only on change; the sub type catalog, pulled forward (E): the sub types and the matchmaking config are reloaded when their files change, and a match keeps the ones it was made with | Everything else |
| 6 – Scenario tests | Not started | Everything; after 3f |
| `tournaments` (decision 8) | A separate branch, frozen on master's `506d750` and ported to master by parts (`docs/tournaments-branch-review.md`). On master: the admin controls for blocks (P1), the lobby-ready signal (P2), match events run from the admin panel (P3a; doc 05, "Match events"), the service API with its tokens and read-only routes (P4; doc 09, "Service API"), webhooks to the tokens' receivers (P5), match events in the service API with their webhooks (P3c), confirmation prompts from the admin panel (P6a; doc 06, "Confirmation prompts") and in the service API with their webhook (P6b), map pick/ban sessions from the admin panel (P7a; doc 06, "Map pick/ban") and in the service API with their webhooks (P7b), and tournament registration through the `Tournament` chat bot, whose commands go to the tournament's service as calls to its webhook (P8; doc 06, "Tournament registration"), with the plumbing they use (`MatchParameters`, `Game.OnGameFinished`, `GameTypeAvailabilityManager`, `ISessionRegistry.OnSessionReady`). `OnSessionStarted` has no listener on master. Reconnecting into an event's match needs nothing of its own (P3b, closed; doc 05, "Match events") | Delete the branch and its backups: every part is on master. Play an event's match with a real client, a reconnect into it included |

New features mostly come with tests, and the tests show where the seams are still
missing: character selection and penalty tests subclass `PvpGame(null)` to reach protected
members (`CharacterSelectionTest`, `QueuePenaltyIssueTest`; `GameEndedTest` for the game's
side of its end, while the end itself is tested over a fake host), and only group changes are
run against a real connection's callbacks (doc 11).

## B. Shortcomings

### B1. Static singletons / global state (highest impact)

Seven managers are instance classes behind interfaces, registered in DI and built from
constructor parameters: `SessionManager`, `GroupManager`, `ServerManager`, `GameManager`,
`MatchmakingManager`, `QueuePenaltyManager`, `QueuePriorityManager`, plus the client
notifier. `GameTypeAvailabilityManager`, `SubTypeCatalog`, `GameServerKeyManager` and
`CustomGameManager` are container singletons with no static `Instance`. Modules and
`LobbyServerProtocol` reach them through injected
interfaces. Each of the seven still keeps a static `Instance` and static forwarders for the
callers that are not converted, and `ClientNotifier.Get()` hands the notifier out the same
way. The callers outside the tests, by the step that converts them:

- the `Game` family (`Game`, `CustomGame`, `SoloGame`): 3d;
- unconverted managers (the Discord classes, `ChatManager`, `FriendManager` with
  `FriendsTask`, `TrustWarManager`, `AdminManager`, `CrashReportManager`): 3c item 7;
- hosts (`AdminController`, and `StatusController` for the `Player.Of` overload
  `AdminController` uses): 3e;
- static helpers, which converted classes call: `InviteRules` (session lookup),
  `LobbyServerUtils.IsVanilla`, `LobbyServerUtils.FormatMatchmakingGroups` (member
  handles for a `Matchmaker` log line), `ProxyPatcher`: 3c item 8.

To size a step, count the calls it removes with a search across line breaks
(`rg -U "SessionManager\s*\.\s*\w+"`): `LobbyServerUtils` splits a call before the dot,
method groups such as `.Select(GroupManager.GetGroup)` count, nested types such as
`QueuePenaltyManager.PardonReason` don't.

Not converted at all: `FriendManager`, `PracticeManager`,
`TutorialManager`, `CrashReportManager`, `UsernameRequestManager`, `AdminMessageManager`
(static classes); `ChatManager`, `DiscordManager`, `AdminManager`, `StatsApi` (`Get()`
singletons; the container hands `ChatManager.Get()` out as `IChatBotPlatform`, its chat bots' side); `DB.Get()`, used throughout; `EvosConfiguration`, `LobbyConfiguration` and
`GameData` (static-lazy).

Converted classes are not free of statics either:

- Most modules call `DB.Get()`, and some call the static managers above:
  `GameLifecycleModule` → `PracticeManager`, `TutorialManager`, `FriendModule` → `FriendManager`,
  `TelemetryModule` → `CrashReportManager`.
- Configuration is read statically inside `QueuePenaltyManager`, `ServerManager`,
  `MatchmakingQueue`, `GroupManager`, `QueuePriorityManager` and
  `ConfirmationPromptManager`.

The half-converted state costs more than either end state: a forwarded manager method is
declared four times (interface, static forwarder, explicit implementation, `*Core`), and
production runs two generations of each manager for a moment at startup (the
pre-initialized `Instance` and the container's).

Four containers run in the process: the lobby's (the only one with `AddLobbyServices`),
one per API server (`AdminApiServer`, `UserApiServer`) and the directory server's. The
other three hand out the lobby's singletons (`AddLobbyServicesFrom`), so API handlers and
the directory server take the services as parameters; the controllers being static is not
the obstacle.

Two ratchet tests keep the inventory (doc 11): `StaticStateRatchetTest` lists every static
field and singleton accessor of the `CentralServer` assembly, `InjectedClassPurityTest`
every class the container builds that calls `DB.Get()`, the system clock or `Task.Delay`.
Their allowlists are the current state; a step that removes statics deletes lines there.

Consequences for the unconverted part: state leaks between tests that share `X.Instance`,
hidden dependencies, initialization-order fragility.

### B2. God classes

- `Game`, the largest class: server binding, roster, team assembly, bot filling,
  character validation, duplicate resolution, dodge handling, queue priority
  compensation, penalties bookkeeping (`PenalizedPlayers`). Its draft and its end are
  components (`DraftController`, `MatchFinalizer`). `SoloGame` uses almost none of the rest and
  switches dodge logging off through a virtual hook (`LogDodge`), as `CustomGame` does; their
  ends differ by the `FinalizationPolicy` they pass. `PvpGame` and `CustomGame` do real work
  (start scripts; `CustomGame` also has a lobby phase before the start, its own roster
  building and its own selection rules); `PracticeGame` and `TutorialGame` hold data only.
  Team assembly (`FillTeam`, `AddBot`) is used by `PvpGame` alone.
- `MatchmakingQueue`: queue bookkeeping + sub-type mask algebra + the asymmetric sub types'
  shared pool + match scoring orchestration + client notification composition. Its long
  constructor parameter list is
  deliberately not hidden behind a parameter object: the split is the fix.
- `AdminController` (static), which the admin panel rework made large.
- Growing: `GroupModule`.

### B3. Layering violations & naming drift

- Framework hosts app-layer logic under foreign namespaces (`EvoS.DirectoryServer.Account.LoginManager`
  in `EvoS.Framework/DataAccess/`, `InventoryManager`, `CharacterManager`, lobby config
  types in `CentralServer.LobbyServer.Config`) — see doc 08.
- Folder `LobbyServer2` / project `CentralServer` / namespace `CentralServer.LobbyServer`;
  folder `GameMode` / namespace `Gamemode`.
- Two `CharacterManager`s disambiguated by using-aliases.
- `EvoS.DirectoryServer` is a 1-file project whose actual logic lives in Framework. The
  project references `CentralServer` (it calls the session and game registries), so the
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

What is left: the interface is wide. Role interfaces (`IGameParticipant`,
`IQueueParticipant`, ...) are easier to cut once the `Game` split (Stage 4) has removed
more members from it; revisit then. Who uses what: most modules need only `AccountId`,
`UserName`/`Handle` and `Send` (plus `SendSystemMessage`, `CurrentGame` or one refresh
call); the `Game` family needs the game members (`JoinGame`, `LeaveGame`,
`OnGameAssigned`, `OnStartGame`, `SendGameUnassignmentNotification`, `IsConnected`);
`FriendManager` reads the presence flags (`Status`, `IsInGame`, `IsInGroup`, `IsInQueue`,
`IsInCharacterSelect`); `SessionManager` uses the lifecycle members (`Initialize`,
`CloseConnection`, `SessionToken`, `Broadcast`). That gives the roles: identity, outbound
messages, refresh hooks, game participation, presence, lifecycle.

The manager interfaces leak concrete types the other way: `IServerPool` exposes
`BridgeServerProtocol`, `IGameRegistry` `Game`/`PvpGame`, `IMatchmakingManager`
`MatchmakingQueue`, `IQueuePenaltyManager` the manager's nested types. A fake of one
still pulls the concrete classes in; narrow these as their consumers are converted.
`IGroupRegistry` is wide too, and `GroupModule` uses a small part of it.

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
- The end of a game runs on the game server's bridge receive loop: the match history save
  and the Elo update (under the global `Elo.EloLock`, with a database query per player) hold
  up that server's other messages and every other game's Elo update. The results and the
  reports do not wait for them. They stay on the loop (decided with 4b): the game server sends
  `Stopped` right after the summary on the same connection, and `OnStatusUpdate` takes the
  players out of the game on it, so off the loop the status could overtake the Elo update
  (players free to queue before their Elo is updated, `OnGameFinished` after `Stopped`). The
  wait costs that server's few later messages; games waiting on each other's Elo update is
  `Elo.EloLock`, which leaving the loop would not change. Revisit once a game's state changes
  are serialized (the bullet above; decided with 4c).
- `lock (SessionInfos)` around a `ConcurrentDictionary`; plain `Dictionary` + `lock` in
  `ServerManager`/`CustomGameManager`, a mix in `GroupManager`.
- `GroupInfo`'s member list and ready set are immutable snapshots, so readers need no
  lock; `AddPlayer`/`RemovePlayer`/`SetLeader` are public but only the group manager calls
  them, under its lock. `SubTypeMask` is a plain property that
  `MatchmakingManager.UpdateSelectedSubTypes` reads and writes outside the group lock, so
  two updates of one group can race (the last write wins; the next update corrects it).
- Sync-over-async (`Send` → `.GetAwaiter().GetResult()`), `async void`
  (`Game.OnServerDisconnect`, many in `DiscordManager`, and the `OnGameEnded` handler
  `ServerManager.AddServerCore` subscribes, which awaits `DisconnectServer`), and loops
  started with `Task.Run` and `CancellationToken.None` (`FriendsTask`,
  `AdminManager.UpdateMutedLoop`, `DiscordManager.SendServerStatusLoop`).
- Group notifications are sent after the group lock is released, but still under the
  session lock when a session ends, and when a session starts for a player still in an old
  group (B9); they block on socket writes. Draft snapshots are sent under the draft lock
  (B9).
- Check-then-act around the group lock: callers check being online before a join outside
  the lock (B9). `SetGameType` checks leadership under it.
- Time and delays hard-coded (`DateTime.Now`/`UtcNow`, `Task.Delay` in the
  `PvpGame`/`CustomGame` start flows and `ServerManager.DisconnectServer`; the draft and the
  end of the game wait on a `TimeProvider`, which `Game` gives the system clock until 3d).

### B6. Shared mutable objects

Accounts are changed only by replacing them (doc 07, "Changing an account"). Their classes are
the client's, so nothing but convention, `AccountChangeRatchetTest` and the review keeps code
from changing one it was handed; a collection changed in place (`UnlockedTitleIDs.Add`) is not
seen by the test. The other cached entities (`LoginEntry`, registration codes, `misc` entries)
are changed in place and then saved, so a failed save leaves the change in memory.

Most `Clone()`s of the framework's classes are shallow: the copy shares the original's lists and
objects. That is right for the patchers, which replace what they change, and wrong for a copy to
keep or to change.

The sub type catalog's snapshots (`SubTypeSnapshot`) are immutable by convention only. Their
sub types are the client's `GameSubType`, with mutable fields and lists (mods, maps,
requirements, game overrides), and their asymmetric descriptors and matchmaking config are
mutable classes too. They are handed out by reference: the queue's info sent to clients, each
queue status's availabilities, a match event's sub types, the matchmakers, and a match's
snapshot. Nothing changes them now (a game gets copies, `SubTypeSnapshot.CloneSubTypes`, and
`Game.BuildGameInfo` writes the turn time into its copy; `ProtocolPatcher` patches copies), but
one change through any of those references would change the sub type for every later reader
until the next reload, a match's snapshot included, which is meant to stay what the match was
made with. Fix: hand out copies only, or give the server side read-only types of its own.

### B7. Config sprawl

Five formats/loaders with different reload semantics, all CWD-relative (doc 10). Two
reload when their files change, on `IConfigFiles`: `ReloadableConfig` (`discordBot.yaml`)
and the sub type catalog (the sub type files and `PvP.json`). `proxy.yaml` is reloaded on an
admin's request, and the rest is read once. All but the catalog are read through static
getters.

### B8. Smaller items

- A sub type added while the lobby runs has no `PredictedChances` series until its first
  observation; the queue publishes the series at zero only for the sub types it starts with.
- `LobbyServerProtocol.SendImpl` looks up the session in the registry on every outgoing
  message to get the protocol version for `ProtocolPatcher`; the connection should hold it.
- `HandleClose` does cleanup for three subsystems inline (game, custom game invites,
  session; the group manager listens for the session's end). `ILobbyModule` still has no
  `OnDisconnect` hook.
- Dead code: `QuestManager` stub, disabled queue types (`Ranked`, `Custom` queues
  commented out).
- `CustomGame` carries its own near-copies of `CheckIfAllSelected` (shadowed with `new`)
  and `IsCharacterUnavailable`.
- `Game` unsubscribes from its `BridgeServerProtocol`'s events only when it is assigned
  another server (a TODO in the code), so a server connection keeps its finished games
  alive.
- The connection registry in `WebSocketBehaviorBase` is static, so `Broadcast` reaches
  the connections of every object graph in the process (it matters for per-test graphs).
- `ReserveForGame` has an acknowledged leak (`// TODO release if game did not start?`).

### B9. Known defects

The one list of known open defects. Everything here comes from reading the code and was not
reproduced, unless it says otherwise; client behaviour is read from the hc client source.
A defect that is fixed is deleted from this list (the fix and its test describe the
behaviour now, in docs 03–07); git history keeps the entry.

#### Sessions and groups

- **Group-leave notifications run under the session lock** (minor; the one to watch under
  load). `OnSessionEnded` is raised under the session lock, and the group manager's handler
  (`EndSession` → `NotifyLeft`) does everything there: the matchmaking handlers (dequeue,
  sub type filtering with a DB read), a group refresh for each remaining member, system
  messages, all synchronous sends. If a remaining member's socket does not take data,
  every login, registration and disconnect on the server waits. A handler that throws does
  not stop the teardown. Fix: remove the player from the group under the session lock (it
  keeps session end and start in order) and notify after releasing it.
- **Leave notifications at login run under the session lock** (minor): when a player
  registers while still in an old group (`CreateSessionGroup`, raised from
  `OnSessionStarting`; only after the race below, since a session's end takes the player
  out of their group), that group is told under the session lock, with the same stall as
  above. `OnSessionStarting` is raised with a plain `Invoke`, so a `NotifyLeft` that throws
  fails the login (doc 03). The player has left the old group for a new solo one by then,
  and stays in it, offline, until the next login takes them out of it. Fix: take the player
  out of the old group in `OnSessionStarting` and tell its members from `OnSessionStarted`,
  which is raised after the lock and calls each handler on its own.
- **An offline member can be left in a group** (minor). `CreateGroup` and `JoinGroup` do
  not check that the player is still online, so a leader accepting a join request can race
  the joiner's session end: `GroupModule` checks that the requester is online and in a
  group, and their session can end before `JoinGroup` runs. The group can then never be all
  ready, and the leader cannot kick the member (the kick looks among online players) until
  that player logs in again. A handler already running when its connection's session ends
  can do the same (later messages are dropped). Fix: check the session registry under the
  group lock before adding.
- **Group messages can arrive out of order** (cosmetic): notifications are sent after the
  lock from snapshots, so when two members leave a group of three at once, one of them,
  already solo, can get "A left your group", and "group disbanded" can come from an old
  snapshot. The next refresh corrects the state.
- **The last player relogging under "wait for players to leave" stops the server**
  (minor). A login in progress is not a session, so when the relogin kills the old session
  the lobby counts as empty; requesting the wait while the only player is between login
  and websocket connect does the same. Fix: a count of logins in progress on
  `ISessionRegistry` (it can only answer `HasActiveSession` for one account), which
  "nobody online" also checks.
- **The sub type mask can differ from what the client shows** after a game type change
  the player did not make (kicked or leaving into a solo group, becoming the leader): the
  server uses mask 1 when the player selected nothing for that game type this session,
  and the client shows its saved preference without sending it.
- **Accepted: a late close of a replaced connection drops the new session's custom game
  invites.** A closing socket is a disconnected player (doc 03): the old connection's
  game is told the player left the lobby and the account's custom game invites are
  dropped, even when a newer connection holds the session. The invites are kept by
  account, so the new session's go too. Dropping a session's invites when the session
  ends would fix it.

#### Matchmaking

- **Groups leave the queue for nothing when the last server is taken** between the check
  and the allocation: `StartBestMatch` checks availability, takes the groups, and the
  server is allocated after that (`MatchmakingManager.StartGameAsync`). When that fails,
  the groups are out of the queue and have lost their queue times; their members are told
  they left it (the cleared assignment, as for any removal), with no reason given. Fix:
  reserve the server first, or put the groups back with their queue times.
- **A group refused right after joining the queue is told it left without being told it
  joined** (minor: it takes a race, and costs the stock client an error report). In
  `AddGroupToQueue` the members' blocks are checked before the add (`RefuseBlockedGroup`)
  and again after it (`IsBlockedFromMatch`). The second check is there for a block whose
  unqueue ran before the add and found nothing to take out. Both checks read the same
  state, and time only lets a block run out. So the second finds a block only when one is
  stored between them on another thread: a queue penalty or a `Games` block, or a blocked
  player joining the group. The group then leaves the queue before its players are told
  it is queued. Either the add's own removal or, if it gets there first, the block's
  unqueue takes it out. `NotifyGroupLeftQueue` then sends them the cleared assignment.
  The stock client fails on a cleared assignment when it has no queue
  (`ClientGameManager.HandleQueueAssignmentNotification` reads the old queue's game config
  unchecked). The exception is caught and reported, and the queue state is right. Fix:
  mark a queue entry once its players are told it is queued (under the removal lock, and
  only while it is still queued), and tell only a marked entry's players that it left.
  `AddGroupToQueue_MemberBlockedWhileAdded_LeavesQueueAndLeaderToldWhy` asserts the
  message as it is now.
- **A group taken out of the queue on another thread just after it is added can be left
  queued on its clients** (minor: it takes a race). `AddGroupToQueue` tells the players
  they are queued after the add (`GetQueuedMembers`, then the sends). A removal on another
  thread in that window sends the cleared assignment through `NotifyGroupLeftQueue`. The
  likely cases:
  - two members ready up at once, and the add that fails resets the ready state, which
    takes the group out;
  - a member unreadies;
  - a group change or a block's unqueue.

  There are two outcomes:
  - **The removal comes before `GetQueuedMembers`.** The add tells nobody, and the players
    get only the cleared assignment: the stock client's error report, as in the entry
    above. A join request is still answered with success, so the client also sets its
    own in-queue flag (`AppState_GroupCharacterSelect.ForceJoinQueue`).
  - **The removal comes after `GetQueuedMembers`, but its message goes out first.** The
    players are told they left, then that they are queued. The client keeps the queue
    state, which locks its game mode selection (`UICharacterScreen.RefreshBotSkillPanel`),
    until it joins and leaves a queue or logs in again.

  Fix: send each queue entry's two messages in order. One way is a lock of the entry's own,
  taken to mark it as told and send the assignment, and again to send the cleared one only
  to a marked entry; this covers the entry above too. That puts sends under a lock, with
  the stall noted for the session lock above.
- **A queued group's sub types are not filtered again when the sub types change** (minor).
  A group's mask is filtered when it is set (`FilterSubTypeMask`): a group of two or more
  loses the sub types with `NotAllowedForGroups` (every asymmetric one has it), and a group
  whose leader is below VIP the asymmetric ones. A sub type update unqueues only the groups
  queued for a bit whose sub type it renamed, moved or removed
  (`UnqueueGroupsOfChangedSubTypes`). A group queued for a sub type that keeps its name and
  place but becomes `NotAllowedForGroups` (or asymmetric) stays queued for it, and can be
  matched there, until its mask is filtered again: while it is queued, only when its leader
  changes the selection (`SetGameSubTypeRequest`); every other path takes it out of the
  queue first. The server checks nothing else when a group queues (requirements and group
  sizes are the client's to check; `AddGroup` has a TODO for the requirements), so there is
  nothing else to check again. Fix: on `SubTypeCatalog.Changed`, filter the queued groups'
  masks again (`UpdateSelectedSubTypes`) and unqueue a group whose mask changed, as for a
  renamed sub type.
- **`Elo.OnGameEnded` throws when an account is on both teams of the summary** (minor; the
  current game server never reports that: hc reports a player's proxies and bots under the
  player's team). Each team is deduplicated by account on its own, and the confidence
  levels the game leaves are then collected by account (`ToDictionary`), which throws on
  the second entry: the confidence of the players up to the duplicate is updated and
  nobody's Elo changes (the exception is logged by the game's `MatchFinalizer`). Fix: deduplicate
  across both teams and log the duplicate.
- **Matchmaking can stay paused after a shutdown is called off** (minor). `WaitForGamesToEnd`
  pauses matchmaking and custom games, and `None` resumes them only when the state it
  replaces is `WaitForGamesToEnd`. An admin who switches the wait to
  `WaitForPlayersToLeave` and then calls the shutdown off leaves both paused until a
  restart. Two requests at once can do the same: `Request` changes the state under its lock
  but pauses and resumes after releasing it, so a `None` handled between a
  `WaitForGamesToEnd`'s state change and its pause resumes first and is then undone.
  `None_AfterWaitForPlayersToLeave_LeavesMatchmakingAlone` pins only the direct case, where
  nothing was paused. Fix: `LobbyShutdown` remembers that it paused the queue, set and
  cleared under its lock with the state, and `None` resumes whenever it did.
- **The server does not check a player's own character against the game type's
  prohibitions** (no effect today: `CharacterConfigs` prohibits no character from any game
  type, and nothing changes it at runtime). `CharacterRules.CheckCharacter`, which reads
  `CharacterConfig.GameTypesProhibitedFrom`, is called only for Practice (`PracticeManager`)
  and for the characters a match event gives (`MatchEventManager.TryMakeTeam`). A queue
  player's character, and that of an event player given none (`MatchEventManager.MatchPlayers`),
  goes into the match checked only with `CharacterRules.IsPlayable` (`Game.FillTeam`).
  Selecting a character (`CharacterModule`), joining the queue or readying up
  (`MatchmakingModule`) and selecting in a game (`Game.ValidateSelectedCharacter`,
  `CheckDuplicatedAndFill`, `CheckIfAllSelected`, `DraftController`) do not look at the
  prohibitions. Only the client does: its character screen disables a character prohibited
  from the game type it shows (hc `UICharacterPanelSelectButton.SetEnabled`), which for an
  event player is the game type they last selected, not necessarily PvP. Fix, before any
  character is prohibited: check the game type wherever the server takes a player's own
  character, for the queue and events alike.

#### Per-player blocks

Admins set blocks through the admin API (`GameTypeBlockController`); match events set them
too. See doc 05, "Per-player blocks". By design, a block does not take a player out of a game
they are already in; whoever sets the block handles that (`MatchEventManager.StartMatch`
refuses while a player of the event is in a game).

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
- **The play menu can stay on the hidden Solo button after a `Games` block is lifted**
  (client side; minor). When the selected button turns grey, `UIPlayCategoryMenu.SetMenuButtonsClickable`
  selects the first clickable one other than Custom, in the order Practice, Solo, Coop, PvP,
  Ranked. Under the block every game type is inactive, and the Solo button counts as clickable
  for a player who is not in a group (the queue status does not set it; `IsClickable` reads
  `m_isVisible`, not whether it shows), so Solo gets selected. The queue status carries a Solo
  entry with nothing to play so that the client does not throw on it
  (`GameTypeAvailabilityManager.GetSoloGameTypeAvailability`). Once the block is lifted, Solo stays
  selected: the menu moves only off a button that turns grey. Readying up then makes the
  client send `CreateGameRequest` for Solo with no sub types (`AppState_GroupCharacterSelect.CreateGame`).
  The lobby takes it for a custom game (`CustomGameModule.CreateGame`), whose constructor
  fails on the missing sub types: an error in the log ("Failed to create a custom game") and
  an "unknown error" popup. Picking any mode in the play menu gets the player out of it. Fix
  in `hc` (`#if EVOS`): skip Solo in that fallback.

#### Match events

See doc 05, "Match events".

- **An event's characters can be pushed to a client that is still logging in** (minor). At
  activation and at each start, `MatchEventManager.SelectCharacters` sends
  `ForcedCharacterChangeFromServerNotification` to the player's connection if the session
  registry has one, and it has one from `OnPlayerConnect` on, before
  `LobbyServerReadyNotification`. The client sets its group info only on that notification,
  and throws on a forced character change that comes before it (hc
  `ClientGameManager.HandleForcedCharacterChangeFromServerNotification`). Only an activation or
  a start in those few milliseconds of a player's login hits it, and the characters are saved
  to the account, so the login shows them. Fix: send it only to a connection that is ready
  (`SetLobbyReady`), as the group refresh waits for it.
- **A service token learns the names of events it cannot see** (minor). A token sees only the
  events it created (doc 09, "Service API"), but `MatchEventManager.CreateEvent`'s
  `PlayerInAnotherEvent` refusal names the event each busy player is in, whoever created it,
  and the service API answers that message as it is. That a player is in another event is
  what the refusal is for; the name of an admin's or another token's event is more than the
  token needs. Fix: name the other event only to an admin, or only if the caller owns it.

#### Games and the draft

- **The lobby does not check that a draft game is 4v4** (minor: the client fixes a draft
  custom game at 4v4, and every draft sub type in the config is 4v4). The phase table
  (`DraftController.DraftPhases`) gives its turns to positions 0–3 (team A) and 4–7 (team
  B) of `IDraftHost.Roster`. A custom game's team sizes are what its owner's client sends
  (`GameInfoUpdateRequest`); the client fixes both at 4 for a draft sub type (hc
  `UIGameSettingsPanel.SetupOptionRestrictions`), and the lobby takes whatever comes. A
  queue's come from its sub type's config, which is not checked when it is loaded. With
  smaller teams, team B's slots draft in team A's turns, a turn at a position past the
  roster waits its full timeout for nobody, and a ban turn there throws, which cancels the
  match; with larger ones, the slots past a team's fourth never draft. Fix: refuse a draft
  sub type with other team sizes, when the config is loaded (`SubTypeLoader`) and in
  `CustomGame.UpdateGameInfo`.
- **A custom game's player cannot rejoin it** (major for custom games).
  `Game.ReconnectPlayer` requires the player's `MatchPlayerData` (`Players`), which only
  `FillTeam` fills, and only `PvpGame` calls it. A player who comes back to a launched
  custom game (after a client crash, say) is found by `GetGameWithPlayer`;
  `HandlePreviousGameInfoRequest` has the game server disconnect them (a bot takes over),
  `HandleRejoinGameRequest` answers `Success = true`, and `ReconnectPlayer` logs "Cannot
  reconnect player" and does nothing. The same for a custom game's spectators. Fix: send
  the assignment through the account id overload of `SendGameAssignmentNotification`
  (which `CustomGame` overrides) instead of requiring `MatchPlayerData`. Games with one
  human stay unrejoinable after it (doc 04, "Solo games").
- **The custom game browser can show a stale list** (minor: until the next change).
  `CustomGameManager` builds the list before taking the subscribers' lock (`NotifyUpdate`,
  `Subscribe`): building it under that lock would take the games' lock inside it, while
  `CreateGame` notifies, through `DeleteGame`, with the games' lock held. Two changes at once
  can reach a subscriber in the wrong order, and a player who subscribes while a game is
  created can miss it. Fix: `CreateGame` notifies after releasing the games' lock, as rule F
  asks; then the list can be built under the subscribers' lock.
- **A PvP match cancelled before it has a `GameInfo` stays registered** (minor). `FillTeam`
  cancels when a player is offline; `Terminate` unregisters by `ProcessCode`
  (`GameInfo?.GameServerProcessCode`), which is null then, so the game stays in
  `GameManager` under its server's process code (`CreatePvpGame`) until the lobby stops.
- **A cancellation that throws leaves the match unended** (minor: it takes a database read or
  write failing). Before its end (`MatchFinalizer.EndCancelled`: the event, the termination),
  `CancelMatch` tells the players, reports the dodge to Discord, penalizes the dodger and gives
  the others their queue priority back. A throw in any of these skips the end: `OnGameFinished`
  is not raised (a match event stays in its match), and the game is not terminated (it stays
  registered, its game server is not told to shut down). Fix: with 4c, `MatchCancellation`
  ends the match whatever throws, as the finalizer does (a guard per step that can fail).
- **A pardon pass that throws at shutdown stops the games after it** (minor: it takes the
  database failing, and the process is exiting). In `MatchFinalizer.StopForShutdown` it skips
  that game's termination, and in `GameManager.StopAllGames`'s loop the games after it (the
  shutdown step logs the exception): their game servers are not told to shut down. Fix: a
  guard in `StopForShutdown` and one per game in the loop; probably not worth it.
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
- **Draft snapshots are sent under the draft lock** (minor): sends are synchronous, client
  after client, so one client that stops reading holds up the other players' draft
  requests and the phase loop. Fix: build the snapshots under the lock, send after it.
- **Draft behaviour that `DraftControllerTest` pins and that may be wrong** (kept as is): a
  `Select` that fails because the player is not on deck (or the character is taken) still
  sets the player's intention to that character and marks it `Selected` in
  `UnselectedPlayerStates`; the trade sub-phase is monitored with an empty placeholder
  slot, which counts as human-controlled, so it always lasts its full timeout, even with
  only bots drafting.
- `CustomGame.CheckIfAllSelected` calls `CreateTeamInfo(...)` and discards the result.
- **Bridge messages share static string buffers across threads** (minor; rare; found by
  running `StaticStateRatchetTest`'s rule over `EvoS.Framework`, which the test itself
  does not scan). `NetworkReader.ReadString` copies the bytes into the static
  `s_StringReaderBuffer` and decodes them from there; `NetworkWriter.Write(string)` encodes
  into the static `s_StringWriteBuffer`, and `Write(float)`/`Write(double)` go through the
  static `s_FloatConverter`. Unity's code assumed one thread; here `BridgeMessageSerializer`
  uses them for every game server, each on its own socket thread, so two messages handled
  at once can swap or garble a string or a float. The first use can also see `s_Encoding`
  set before `s_StringWriteBuffer` and throw. Fix: a buffer per call (or per thread) and
  `BitConverter.SingleToInt32Bits`.

#### Service API and webhooks

See doc 09, "Service API".

- **A ping asked for again can wait hours behind a failed one's retries.** `WebhookSender.Ping`
  answers the id of any ping pending for the token, including one that failed and waits for
  its next attempt (10 s, 1 min, 5 min, 30 min, 2 h). A service that fixes its receiver
  after a failed ping and calls `POST /api/service/webhook/ping` again gets the old id back,
  and nothing is sent until that ping's next attempt, up to 2 h later. That defeats the
  route's purpose, checking the receiver. Fix: answer the pending ping only while it has not
  been attempted (`Attempts == 0`), or make it due at once when it is asked for again.
- **A few dead receivers can hold up every other token's webhooks** (minor: it takes four
  tokens whose receivers hang, each with more webhooks due than it may attempt at once, such
  as the webhooks of a token's events piling up while its receiver is down). Each tick,
  `WebhookSender.DeliverDueAsync` walks the tokens in `_pending`'s order, starting at most
  8 attempts in all and 2 per token. Four tokens with a backlog of due webhooks whose
  receivers hang until the timeouts (5 s to connect, 10 s to the answer's headers) take all
  8 slots on every tick, and the tokens after them in the dictionary get none. "One dead
  receiver holds up no other" holds for up to three. Fix: start each tick's walk at the next
  token (round robin).
- **The OpenAPI document leaves out the items of each `teamB`** (minor).
  Microsoft.AspNetCore.OpenApi 9.0.6 writes the second list property of the same element
  type in a class as a list of anything (`"items": {}`):
  `MatchEventController.CreateEventRequest.teamB` and `EventModel.teamB`, which the service
  API's event routes take and answer, and `StatusController.Game.teamB`, in its lobby
  status. Each is a list of the same items as the `teamA` beside it, and a client generated
  from the document gets untyped objects there. Not fixed upstream through 9.0.9
  (dotnet/aspnetcore #63096 and #63460, microsoft/OpenAPI.NET #2496). The document's
  description says so (`ServiceApiServer.Introduction`). Fix: a schema transformer that
  gives those properties their items' schema, or a version of the library with the fix;
  then drop that paragraph of the description.
- **A scope's implied scopes are given on the admin page only** (minor). `Events`, `Prompts`
  and `MapPickBan` bring `Players` with them, and `Tournament` brings all four (doc 09,
  "Service API"), through the Service Tokens page's form (`IMPLIED_SCOPES`), which ticks
  them for the admin. `ServiceTokenManager.Create` takes any known scopes, so a token
  created over the admin API with one of them alone lacks the routes it brings, which a
  service using that feature needs. Fix: one table of implied scopes in the backend, which
  `ServiceTokenManager.Create` applies (or refuses a token without them) and the page reads
  from the token list's response instead of its own.
- **A tournament outlives its owner's token** (minor: tournament services are trusted and
  their tokens are the admins'). A tournament whose token is revoked or expires, or whose
  webhook is cleared, stays: every command is answered that the organizers could not be
  reached, every service's create is refused (`TournamentExists`), and the service's new
  token cannot see or end it, as it is another token's; only an admin can (doc 06,
  "Tournament registration"). An admin's tryout tournament left running blocks services the
  same way, and they cannot see it either. Fix: end a token's tournament when the token is
  revoked, and tell a refused create whose tournament is in the way, or let several
  tournaments run at once.
- **The tournament's calls are not limited** (minor, for the same trust). A player has one
  command with the organizers at a time, but can send the next the moment an answer comes,
  and calls do not count against the attempts in flight per token
  (`WebhookSender.MaxInFlightPerToken`), so a burst of players, or a script whispering the
  bot, reaches the receiver all at once. Fix: a cooldown per player, and a cap on a token's
  calls in flight, beyond which the bot answers that the organizers are busy.

#### Discord

- **What the lobby sends to Discord is not fitted to Discord's limits** (minor each time: an
  error in the log, and the message missing from its channel). Discord refuses a message
  whose content is over 2000 characters, and an embed whose title is over 256, description
  over 4096, footer over 2048, field value over 1024, or all of whose text is over 6000.
  Discord.Net throws on some as the message is built (`EmbedBuilder.Title`'s setter), the API
  refuses the rest; either way the send's `catch` logs it and the message is lost.
  `DiscordManager` cuts only descriptions and footers (`description`, `footer`), each to its
  own limit and not the embed to its total; titles, contents and fields go out as they are.
  It shows already: the chat audit's embed title is the message's text
  (`SendChatMessageAudit`), so a `Confirm` prompt over about 200 characters (500 are allowed,
  and the reply hint adds 57) is never audited, nor the bot's re-ask, which quotes the
  player's answer before the prompt. Also unbounded: lobby chat and broadcasts sent as content
  (`SendGlobalChatMessage`, `SendBroadcastToLobbyChannel`), admin log messages
  (`SendAdminLogMessage`), the Discord bot's replies (`DiscordBotWrapper`). Fix: one place
  every outgoing message goes through that fits it to the limits (each part, then the embed
  to its total; split or cut content), instead of each send fitting its own parts.

## C. What already points the right way (build on these)

- The module pattern: per-connection `ILobbyModule`s composed in the connection
  constructor, tested against `RecordingClientConnection`, with
  `LobbyHandlerRegistrationTest` locking the set of handled message types.
- `IClientNotifier` + `RecordingClientNotifier`.
- `CustomGameInvites`: a small instance class with its own lock and its own tests, owned by
  the custom game manager. This is the shape new stateful code should have.
- `GameTypeAvailabilityManager`: a container singleton from the start, with events for
  the services that act on a block.
- `CharacterRules`, `InviteRules.ResolveInvitee`, `DraftController.GetDraftPhases`,
  `Game.PickCharacter(teammates, unavailable, forBot)`: rules extracted as pure functions.
- `ProtocolPatcher`: outbound patching as a table of pure functions that never mutate
  shared objects.
- `MatchmakerRanked(AccountDao, ..., Func<Config>)`, `Elo` parameterized by providers.
- `BridgeServerProtocol` ↔ `Game` decoupled via events; `IGameServerConnection`;
  `DraftController` behind `IDraftHost`; `MatchFinalizer` behind `IFinalizationHost`, with a
  `FinalizationPolicy` per kind of game instead of virtual hooks.
- DAO interface / impl / cached-decorator / in-memory structure; `PeriodicService`,
  `ReloadableConfig` and `SubTypeCatalog` on `IConfigFiles`.

## D. How the features fit

Only features with a follow-up left.

| Feature | Where it landed | Fit | Follow-up |
|---------|-----------------|-----|-----------|
| Practice, Tutorial (`SoloGame`) | `Game` subclass + static `PracticeManager`/`TutorialManager` + static `SoloGame.Start` | Reuses lifecycle well; exposes that base `Game` carries PvP-only behavior | Stage 4 (composition), 3d (a `SoloGameLauncher` replaces the static managers) |
| Queue requirements, `ProtocolPatcher` | Framework types + patch step in `SendImpl` | Good | B8 (cache protocol version) |
| Asymmetric sub types, Elo per role | `AsymmetricSubType`, `SubTypeLoader` (validation), `MatchmakingQueue` (the shared pool), `Elo`, `MatchEntry.SubType` | OK; the queue computes the pool twice (`GetAndConvertQueuedGroups`, `GetEffectiveQueuedGroups`, kept in sync by hand) | Stage 5 (the rest of `MatchmakingQueue`) |
| Queue penalties (leave time, pardons) | `QueuePenaltyManager` (an instance), state on `Game.PenalizedPlayers` | Well tested through `TestGame`; state lives in the wrong class | Stage 4c |
| Admin panel | `AdminController` | Works; one large static class | Split by area when controllers move to DI (3e) |
| Match events | `MatchEventManager` and `MatchEventWebhooks` (container singletons), `MatchEventController`, `ServiceApiEventController`, the admin page's Events | Good; in memory only, as blocks are (decided); the manager raises the ends of matches and events, and the service API's webhooks listen | Persisting events and blocks later (`docs/tournaments-branch-review.md`) |
| Confirmation prompts | `ConfirmationPromptManager` and `ConfirmationPromptWebhooks` (container singletons) with `ConfirmationPromptService`, `ConfirmationPromptController`, `ServiceApiPromptController`, the admin page's Events; whispers through `IChatBotPlatform` | Good; stored, a finished prompt deleted a day later; the manager raises each finish, and the service API's webhook listens | `ChatManager` into the container (3c item 7) |
| Map pick/ban | `MapPickBanManager` and `MapPickBanWebhooks` (container singletons) with `MapPickBanService`, `MapPickBanController`, `ServiceApiMapPickBanController`, the admin page's Events; whispers through `IChatBotPlatform`, announcements through `IClientNotifier` | Good; in memory only, a finished session dropped a day later; a turn not taken in time is taken at random, so every session ends; the manager raises each choice and each end, and the service API's webhooks listen | `ChatManager` into the container (3c item 7) |
| Tournament registration | `TournamentManager`, `TournamentBot`, `TournamentCalls` and `TournamentWebhooks` (container singletons), `TournamentController`, `ServiceApiTournamentController`, the admin page's Events; whispers through `IChatBotPlatform`, commands to the service as calls (`WebhookSender.CallAsync`) | Good; the lobby keeps the tournament only (stored, one at a time) and the service the teams; each command is a call off the receive loop, whose answer the bot whispers; the manager raises the end, and the service API's webhook listens | `ChatManager` into the container (3c item 7); an orphaned tournament and unlimited calls (B9); several tournaments at once (`docs/tournaments-branch-review.md`) |
| Service API | `ServiceApiServer`, `ServiceTokenManager` and `WebhookSender` (container singletons), the admin page's Service Tokens | Good; each feature maps its own routes under a scope of its own and sends its webhooks through the sender to the URLs admins set; pending webhooks in memory, as events are (decided) | The scopes a scope brings, in the backend (B9) |
| Spectators | Custom games only (`Team.Spectator` slots) | Piecemeal: the end of the game, the draft and leaving a started custom game leave them out, rejoining does not (B9) | PvP spectators (e.g. tournament casters) need the changes doc 04, "Spectators", lists |

## E. Roadmap

Decisions (2026-11-13 to 2026-11-16):

1. **Stage 3 goes all the way**: constructor injection everywhere, then the static
   `Instance`s, forwarders and `*Core` methods are deleted. No ambient singletons as an
   end state.
2. **Draft becomes a `DraftController`** owned by the game, with a thin `DraftModule` on
   the connection. Code is moved, not rewritten into an event-emitting state machine.
   (Done.)
3. **The `Game` hierarchy stays** (`PvpGame`, `CustomGame`, `SoloGame` are the start-flow
   scripts); shared behavior moves into components that only the subclasses that need them
   create.
4. **`TimeProvider`** is the clock abstraction for converted classes; no project-defined
   `IClock`.
5. **Queue selection state is split by owner**: game type and per-member ready state on
   `GroupInfo`; each player's requested sub type mask kept per player for the life of the
   session and per game type, because the client never re-sends it after leaving a group,
   and keeps one selection per game type.
6. **`QueuePenaltyManager` is converted as is**; splitting account-level blocks from
   game-level policy waits for Stage 4c.
7. **A kick leaving the player without a group is a bug.** The create-on-read fallback in
   `GetPlayerGroup` stays, for states that should not happen; group moves are atomic with
   notifications sent afterwards, so that the fallback cannot run mid-move.
8. **`tournaments` stays a separate branch.** Unfinished tournament features must not reach
   prod with the refactoring. Its features come to master in parts, each finished when it
   lands: its findings fixed, its managers instance classes in the container, with tests and
   docs (`docs/tournaments-branch-review.md`). Each part is written fresh from the branch as
   it is; since P3c the branch is frozen on master's `506d750`, not rebased.
   What else it needs in shared files lands on master as plumbing that does nothing until
   something calls it. It no longer changes `Game`, `AdminController` or `GroupModule`; its shared-file
   changes are small (`GameModeManager`, `LobbyServerProtocol`, `IClientConnection`,
   `CentralServer`, `LobbyServices`). Every part is on master now (P8 the last); the branch
   waits to be deleted.
9. **Testability target: every class can be built alone with fakes now; scenario tests
   after 3f** (Stage 6). No end-to-end harness is built over the shared `X.Instance`s.
10. **Games get narrow constructor parameters from a factory**, not a `GameServices`
    bundle: after the split `Game` needs about six services, the hierarchy is three
    levels deep at most, and tests subclass only `PvpGame`. Practice and tutorial games
    differ in data only and become parameters of the factory.

Order (revised 2026-12-03). Every step is one reviewable change with no behavior change
unless stated.

1. **3c items 7–8** (leaves first).
2. **3d**, the game factory.
3. **4c, 4d**, the rest of `Game`.
4. **3e** (hosts), then **3f** (delete the shims).
5. **Stage 6** (scenario tests), then the rest of **Stage 5**.

### Stage 3 — Finish dependency injection

Target dependency direction (arrows point at what a class may take in its constructor):

```
Session ← ClientNotifier ← Group ← QueuePenalty/Priority ← Matchmaking
Session, ClientNotifier ← Friend, Chat (Chat also takes Group), TrustWar, Admin
SubTypeCatalog ← Matchmaking, GameMode
ServerPool ← GameRegistry ← GameFactory ← Matchmaking, CustomGames, SoloGameLauncher
QueuePenalty ← GameFactory
Shutdown → Matchmaking, CustomGames, GameRegistry, Session
Discord → any of the above, through their events
modules, API controllers, the directory server, periodic tasks → any of the above
```

Signals in the other direction are events, not references. Cycles in today's code that
this diagram forbids and that are not cut yet:

| Cycle | Today | Cut |
|-------|-------|-----|
| Matchmaking ↔ Game | the game's `MatchFinalizer` → `IMatchmakingManager.OnGameEnded` (the Elo update); matchmaking creates the game through `IGameRegistry.CreatePvpGame` | 3d: matchmaking subscribes to `Game.OnGameFinished` (or the registry's event); `CreatePvpGame` moves to the factory |
| Discord ↔ `UsernameRequestManager` | each calls the other; Discord also subscribes to static events of `AdminController` and `CrashReportManager` | 3c item 7 |

**3a. Composition root** and **3b. Break the cycles**: done. `LobbyServices.AddLobbyServices`
holds the registrations, `LobbyServices.Activate` creates every singleton it registers (some
subscribe to events in their constructors), and `LobbyServices.BindStaticInstances` holds the
transitional `X.Instance` assignments, which 3f deletes. The API servers and the directory
server have containers of their own, which hand out the lobby's services
(`AddLobbyServicesFrom`). Tests build modules, connections and the protocol through
`TestLobby`; it still hands out the shared `X.Instance`s and becomes a per-test graph when
the remaining managers are converted. Tests of a converted manager already build their own.
G describes how the cycles were broken.

**3c. Convert consumers, bottom-up.** For each class: add constructor parameters for
what it uses, replace static calls, give it tests that build it directly. Items 1–6 are
done (modules and `LobbyServerProtocol`, the concrete connection type, the notifier, the
group, penalty, priority and matchmaking managers, `GameServerKeyManager` and
`BridgeServerProtocol`, `CustomGameManager` with its `CustomGameModule`). Still static
inside the converted managers besides
configuration: `GroupMessages` and log lines look handles up through
`LobbyServerUtils.GetHandle` (`DB.Get()`), and `Game.StopTime`, which the penalty manager
compares with its own clock, is set from the clock `Game` gives its `MatchFinalizer`, the
system clock until 3d.
`IServerPool.AddServer` still names the concrete `BridgeServerProtocol` (B4), because
`Game` uses its events. Left:

7. The rest, leaves first, each a step of its own: `StatsApi` (DAOs and configuration
   only) → `TrustWarManager` → `ChatManager` → `FriendManager` (with `FriendsTask`) →
   `AdminMessageManager`, `CrashReportManager` → `AdminManager` →
   `UsernameRequestManager` and the Discord classes last. Discord consumes nearly
   everything and nothing but the game family (with `GameReports`) and `DiscordLogAppender`
   consumes it; the
   appender is created by log4net and keeps a static hook. `ChatManager`'s bots (`Confirm`,
   `Maps`, `Tournament`) take its bots' side, `IChatBotPlatform`, from the container
   already.
8. Static helpers that converted classes call, which would otherwise keep forwarders
   alive past 3f: the session lookup in `InviteRules` (the caller passes the registry or
   the connection), `LobbyServerUtils.IsVanilla` (onto the session registry),
   `LobbyServerUtils.FormatMatchmakingGroups` (`GroupManager.GetGroupMembers`, for member
   handles in a `Matchmaker` log line; `Matchmaker` has no group registry),
   `ProxyPatcher` (`FindServerByAddress`).

When moving a caller from a static forwarder to the interface, check the return type:
the static `SessionManager.GetOnlinePlayers` returns a `HashSet` copy and the interface
an `IEnumerable`, so a caller that does `.Contains` (`FriendsTask`) gets slower.

Modules and `SessionManager` take the DAOs they use through their constructors as they
are touched; `LobbyServerUtils.GetHandle` (called all over) gets an injected equivalent
when the scenario tests need per-test DAOs (Stage 6), not before.

**3d. Game family** (decision 10). An `IGameFactory`, which takes the game registry,
creates the games and passes each the services it uses; `CreatePvpGame` leaves
`IGameRegistry`. `PracticeGame` and `TutorialGame` become parameters of one solo game;
`PracticeManager`, `TutorialManager` and `SoloGame.Start` fold into a `SoloGameLauncher`
service that uses the factory. The Elo update subscribes to the game's end instead of
being called by it, so the finalizer stops taking `IMatchmakingManager` (check then that no
`OnGameFinished` handler needs Elo updated first). The factory passes `MatchFinalizer` its
services (the match history DAO, the reports, the clock), which `Game`'s constructor builds
from statics until then; `IFinalizationHost` itself is unchanged by 3d. To keep
working: practice and tutorial games call `DB.Get()` while their base constructor runs, and
`CustomGame`'s constructor reaches a DAO and the notifier, and calls a virtual send method.
A `CustomGame` reaches its manager through `ICustomGameHost`, which the manager, the one that
creates custom games, passes the factory.

Without subclassing, tests reach a game once the setters of `GameInfo`, `TeamInfo`,
`Map`, `GameSummary`, `StopTime` and `GameSubType`, and `OnStatusUpdate` and
`CancelMatch`, are `protected internal`; the test subclasses override nothing but
`LogDodge` (until 4c's cancellation policy), and give their finalizer fakes through
`Game.Finalizer` until the factory takes them.

**3e. Hosts.** API controllers become classes with injected dependencies
(`AdminController` split by area: players, games, servers, moderation). The remaining
periodic work becomes hosted services with a cancellation token tied to shutdown:
`FriendsTask`, `AdminManager.UpdateMutedLoop`, `DiscordManager.SendServerStatusLoop`.
The API apps are kept and stopped at shutdown (today they are started and forgotten).

**3f. Delete the shims.** Independent of `tournaments`, which uses none of them. Remove
static forwarders, `Instance` and `BindStaticInstances`, rename `*Core` back, drop the
explicit interface implementations; `ClientNotifier.Ambient`, `Get`/`Set`/`Reset` and
`ClientNotifierScope` go with them. `TestLobby` becomes a per-test graph here at the
latest. `LobbyServices.Activate` stays: it, not `BindStaticInstances`, is what creates the
services that subscribe in their constructors before any event is raised (with 3e it
becomes a hosted service's `StartAsync`). Prometheus metric objects stay static (they
cannot be registered twice); their before-collect callbacks are registered in
`LobbyMetrics`, for the container's instances, so they do not depend on `Instance`.

Scope notes:
- `DB.Get()`: a class converted in 3c/3d takes the DAOs it uses through its constructor.
  Static helpers that remain static (`LobbyServerUtils.GetHandle` and the like) keep
  calling `DB.Get()` until Stage 5.
- Static configuration getters stay until Stage 5. The sub types and the matchmaking
  config are the exception: they come from the injected `SubTypeCatalog`.
- Pure rule classes (`CharacterRules`, `InviteRules.ResolveInvitee`, `ProtocolPatcher`,
  `AccoladeUtils`) stay static.

### Stage 4c–4d — Rest of the `Game` split

Each component reaches its game through a narrow host interface, as `DraftController` and
`MatchFinalizer` do through `IDraftHost` and `IFinalizationHost`. Cleanest cut first.

- **4c. `MatchCancellation`** (about 165 lines). `CancelMatch`, the connectivity checks,
  dodge logging (a cancellation policy: off for solo and custom games; the
  `DodgeReported` flag is redundant). It ends the match through
  `MatchFinalizer.EndCancelled`, as `CancelMatch` does, and gets there whatever throws
  (B9). Decide first:
  - who owns the lock that guards `PenalizedPlayers`. Today it is the game object,
    locked by both `CancelMatch` and the penalty manager (B5). Recommended: the penalty
    state becomes an object of its own, held by the game, with its own lock, and the
    penalty manager raises its events after releasing it (rule F). The finalizer then
    takes the penalty manager and hands it that state and the match facts (`MatchStarted`,
    `HasResult`, `EndedNaturally`), and `IFinalizationHost.PardonQueuePenalties` goes;
  - queue priority compensation runs on cancellation and on an ending without a result,
    so it is a small component both `MatchCancellation` and the finalizer call, not part of
    either; `IFinalizationHost.GrantQueuePriorityToInnocents` goes.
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
  with 4c whether a game gets one lock or a queue of its own, and with it whether the match
  history save and the Elo update can leave the bridge receive loop (B5).
- The start flows (`PvpGame.StartGameAsync`, `CustomGame.StartCustomGameAsync`,
  `SoloGame.Launch`) stay in the subclasses and read as scripts over the components.

### Stage 5 — Consistency & hygiene

- `ILobbyModule.OnDisconnect`; `HandleClose` cleanup moves to the owning modules.
- Connection holds its protocol version (B8).
- `TimeProvider` in the remaining time-dependent code (session expiry, start-flow delays);
  replace `async void`.
- One concurrency idiom per structure; document the `SessionManager` invariant.
- Configs: move the other loaders onto `IConfigFiles` (`ReloadableConfig` for one file, or a
  catalog of their own) and inject them, as the sub type catalog is. Server-side sub type
  types of their own would make the snapshots immutable (B6) and could hold `Bans`, which
  `SubTypeLoader` reads from the files apart, as the client's `GameSubType` has no such field;
  not a goal in itself.
- Move misnamespaced Framework code to real homes; align folder/project/namespace names
  (`LobbyServer2` → `CentralServer`, `Gamemode` → `GameMode`); delete dead code.
- `PatchAccountData` → versioned migrations.
- Split the rest of `MatchmakingQueue` (bookkeeping / mask algebra / notification
  composition).

### Stage 6 — Scenario tests

After 3f (decision 9). The target: a test in which two players log in, form a group and
queue, a fake game server registers, the game starts and ends, and the result is stored —
client messages in, client messages out, on a container of its own. What it needs, beyond
a per-test graph:

- A scripted websocket for client and game server connections (`ScriptedWebSocket` and
  `RecordingWebSocket` exist for a single connection), and the endpoint mapping out of the
  static `CentralServer.Init`.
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
  configuration that a test can set (`LobbyConfiguration`; the sub types can be, through
  the catalog's `IConfigFiles`).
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
- An object that other threads can read is replaced, not changed: build the new list or object and
  swap it in (`GroupInfo.Members`, `CustomGame`'s roster). An account is changed only through
  `AccountDao.Update` or `TryUpdate` (`AccountChangeRatchetTest`), and what was read before the
  change is out of date after it.
- A manager changes its state under its lock and notifies (events, `IClientNotifier`)
  after releasing it, once the change is complete. A notification runs code that may call
  back into the manager, and it must not find the state half-changed.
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
- Work that can fail or be slow and that nothing has to wait for (reports, notifications
  to external services) does not run inline on a bridge or client receive loop, and its
  failure is logged without stopping what follows (the end of a game, a session teardown).

## G. Decisions from completed stages still worth knowing

- Modules that need other modules get them through their constructor from the composition
  root (`CharacterModule` takes `MatchmakingModule` and `GameLifecycleModule`,
  `GameLifecycleModule` takes `CustomGameModule`), not through `IClientConnection`. The
  player's current game is the exception: `CustomGameModule` reaches it through the connection
  (`CurrentGame`, `JoinGame`), which forwards to `GameLifecycleModule`, so that the two modules
  do not take each other.
- `Status` (`PlayerOnlineStatus`) and the game callbacks (`OnStartGame`, `OnGameAssigned`,
  `SendGameUnassignmentNotification`) deliberately live on the connection, not in
  `GameLifecycleModule`.
- `IClientNotifier` methods are no-ops for offline accounts, mirroring the old
  `?.Send(...)` call sites.
- `IHandlerRegistry.Register` throws on a duplicate message type; two modules cannot
  claim the same message.
- Manager `Instance`s are pre-initialized so that tests work without `CentralServer.Init`;
  `TestLobby` hands them out until it becomes a per-test graph.
- How a cycle between managers is broken: the lower service exposes an instance event on
  its interface; the higher one takes the lower one in its constructor and subscribes
  there. No static events — during startup two generations of instances exist, and a
  static event would be handled by both. The pre-initialized `Instance` is built the same
  way from the other managers' `Instance`s, so each generation is wired only to itself.
  Cut so far: Server → Game (`IServerPool.OnServerReconnected`), Session → Group
  (`ISessionRegistry.OnSessionStarting`/`OnSessionEnded`), Group → Matchmaking
  (`IGroupRegistry.OnMembersChanged`/`OnGameTypeChanged`), Penalty → Matchmaking
  (`IQueuePenaltyManager.QueueBlockApplied`), Session → Game (`CreateSession(...,
  hasLiveGame)`, answered by the directory server), and the shutdown (`LobbyShutdown` above
  the managers, listening to `OnSessionEnded` and `OnGameUnregistered`).
- `BindStaticInstances` runs every manager's static initializer
  (`RuntimeHelpers.RunClassConstructor`) before replacing any `Instance`: an initializer
  must see the other managers' pre-initialized instances, and the runtime may otherwise
  run it as late as the first `Instance` assignment.
- Shared objects that take a notifier while tests still swap the global one (the
  pre-initialized `Instance`s, `TestLobby`) get `ClientNotifier.Ambient`, which forwards
  each call to the current `ClientNotifier.Get()`, so a `ClientNotifierScope` reaches them.
- Unconverted singletons get container services as `Start` parameters until they are
  converted: `DiscordManager.Start` receives the penalty manager and the key manager,
  `AdminManager.Start` the `AccountPenaltyExpiry`.
- Matchmaking lock order: `Update` takes `_queueUpdateRunning`, then the group lock twice,
  releasing it before the host starts the game; the group and penalty event handlers never
  take `_queueUpdateRunning`. A match's groups are taken from the queue all at once or not
  at all, under a lock every removal takes (`TryTakeGroups`).
- Static on purpose in matchmaking: `MatchmakingQueue.SelectMap` (also used by `PvpGame`)
  and the Prometheus metric objects.
- The sub types are a `SubTypeSnapshot` per game type (PvP, Coop, Custom), each from its own
  files, which `SubTypeCatalog` replaces whole when one of them changes; a change never
  rebuilds another game type's. An operation reads one snapshot and keeps to it. A match
  keeps the snapshot it was made with (`Game.SubTypeSnapshot`): its draft's bans and its Elo
  update's config come from it however the files change during the match. A custom game
  keeps the one it was created with. The pre-initialized `MatchmakingManager.Instance` has a
  catalog of its own that does not watch the files, so only the container's reloads and
  raises `Changed`.
- A sub type update does not translate the queued groups' masks by name: the client keeps
  its own bits for a solo player or a group's leader and would not follow. The update
  unqueues only the groups queued for a bit whose sub type it renamed, moved or removed
  (`SubTypeChange.ChangedBits`), and tells their members why; every online player gets the
  new queue status (`QueueStatusUpdates`).
- `SubTypeCatalog` raises `Changed` under its reload lock, an exception to F's notification
  rule: nothing but a reload takes that lock, so a handler can read the catalog and take its
  own locks, and the events come in the order of the snapshots.
- Config files are read and watched through `IConfigFiles` (`ConfigFiles`: a watcher per
  file, debounced, a locked file read again a few times), which `ReloadableConfig` and the
  catalog share. Tests use `FakeConfigFiles`, which reports a change on the test's thread.
- A promotion raises `OnMembersChanged` like a join or a leave, so a queued group leaves
  the queue when its leader changes.
- A session's solo group is created without the join side effects (no notifications, no
  sub type filtering): the player is not online yet.
- A closing socket is a disconnected player: the game reacts to it however the player
  reconnects, and the session ends only for the connection that holds it (doc 03).
- A component cut out of `Game` (`DraftController`, `MatchFinalizer`) reaches its game
  through a host interface that `Game` implements, explicitly where it has no public member
  of its own for it. A member that is there only because another service still takes the
  `Game` itself is a host callback, and the interface's comment says which step removes it
  (`IFinalizationHost`: 4c). `Game` builds the component, with its services from the statics
  until 3d; a test's game gives it fakes (`Game.Finalizer`, set in the test game's
  constructor).
- What differs between the ends of kinds of games is data, not overrides: each subclass
  passes a `FinalizationPolicy` to `Game`'s constructor. The `OnGameFinished` event and its
  guard (once, not before the game has begun) stay on `Game`; the finalizer decides when it
  is raised. The end is not hung on `Terminate`: `CustomGame` calls `Terminate` to unlist
  itself when it starts.
