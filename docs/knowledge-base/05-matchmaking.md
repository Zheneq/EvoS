# 05 – Matchmaking

## Responsibilities

Queue groups per game type, periodically try to assemble balanced matches, compute/update
Elo, and apply queue penalties (dodging, leaving) and priorities.

## Key classes

| Class | Location | Notes                                                                                                                                                                                                                                                                        |
|-------|----------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `MatchmakingManager` | `Matchmaking/MatchmakingManager.cs` | Instance behind `IMatchmakingManager`: queue map (`Coop`, `PvP` active; Ranked/Custom commented out; Practice is a solo game, see doc 04), add/remove group, `StartGameAsync` and `StartGame` (through `IGameFactory`), global `Enabled` flag. Owns sub-type mask reconciliation (`UpdateSelectedSubTypes`: the leader's requested mask for the group's game type, kept by the group manager, filtered by what the group can queue for in that game type, into `GroupInfo.SubTypeMask`, outside the group lock; skipped while the leader is offline; the refresh after a change goes through the notifier). Takes the session and group registries, the penalty manager, the per-player blocks (`GameTypeAvailabilityManager`), the sub type catalog, the priority manager, the game factory, the server pool, the notifier, the account and match history DAOs and a `TimeProvider`; the catalog, the priority manager, the server pool, the DAOs and the clock only to pass on to the queues it creates, for which it is the `IQueueHost`. Subscribes to `OnMembersChanged` (a group whose members or leader changed leaves the queue), `OnGameTypeChanged` (the group's sub types are filtered again), `QueueBlockApplied` and `GamesBlocked` (the blocked player's group leaves the queue), and the catalog's `Changed` (see [Sub types](#sub-types)). Updates Elo at the end of the games it starts, as a handler of their `OnGameFinished` (doc 04) |
| `MatchmakingService` | `Matchmaking/MatchmakingService.cs` | Hosted `PeriodicService` calling `IMatchmakingManager.Update()` every 20 s (doc 01)                                                                                                                                                                                                               |
| `MatchmakingQueue` | `Matchmaking/MatchmakingQueue.cs` | Per-game-type queue: queued groups w/ timestamps, sub-type mask handling, the asymmetric sub-types' shared pool (e.g. one player controlling 3 characters while others control one each), a matchmaker per sub type of its game type's current snapshot, match scoring across sub-types, queue-status notifications to clients. Built only by `MatchmakingManager` (internal constructor: game type, ranked flag, sub type catalog, `IQueueHost`, group registry, server pool, priority manager, notifier, DAOs, `TimeProvider`). Static on purpose: `SelectMap` (also used by `PvpGame`), the Prometheus metrics, configuration getters (the game server executable) |
| `IQueueHost` | `Matchmaking/IQueueHost.cs` | Internal. What a queue needs from the manager that owns it: `Enabled`, `StartGameAsync`, `IsBlockedFromMatch` (blocked from games or queue-blocked, checked before a match is taken from the queue), `UpdateSelectedSubTypes`, `OnGroupLeftQueue` (with the players the group joined the queue with). Replaces the queue's calls to its parent's statics |
| `Matchmaker` (abstract) | `Matchmaking/Matchmaker.cs` | Contract: `GetMatchesRanked(queuedGroups)` → scored matches; defines `MatchmakingGroup`, `Match`, `ScoredMatch`                                                                                                                                                              |
| `MatchmakerBase` / `MatchmakerRanked` / `MatchmakerFifo` / `MatchmakerSingleGroup` | `Matchmaking/` | Strategies. `MatchmakerRanked` is Elo-balance-scored with many weighted criteria from `MatchmakingConfiguration`. **Each takes `AccountDao` via constructor** (the testable pattern; the queue passes its own), `MatchmakerRanked` also a config `Func` |
| `Elo` | `Matchmaking/Elo.cs` | Static, but parameterized with `IAccountProvider`/`IMatchHistoryProvider`/`IAccountUpdater` delegates (`EvoS.Framework/DataAccess/EvosDelegates.cs`) — testable                                                                                                              |
| `QueuePenaltyManager` | `Matchmaking/QueuePenaltyManager.cs` | Leave/dodge penalties and pardons (see [Queue penalties](#queue-penalties)), persisted in account admin component; raises `OnPenalty`/`OnPardon` for the Discord audit and `QueueBlockApplied`, on which `MatchmakingManager` removes the player's group from the queue. Instance behind `IQueuePenaltyManager` on an injected `TimeProvider` |
| `QueuePriorityManager` | `Matchmaking/QueuePriorityManager.cs` | Priority windows (e.g. compensating players whose match was dodged). Instance behind `IQueuePriorityManager` on an injected `TimeProvider` |
| `MatchEventManager` | `Event/MatchEventManager.cs` | Match events: two fixed teams playing unrated matches started by an admin or by external software through the service API (see [Match events](#match-events)). Container singleton; its model is in `Event/MatchEvent.cs` |
| `MatchmakingConfiguration` / `MatchmakingConfigBundle` | `Matchmaking/` | Per-sub-type tunables loaded from `LobbyServer2/Config/Matchmaking/PvP.json`, part of the PvP sub type snapshot (reloaded with it) |
| `SubTypeCatalog` / `SubTypeSnapshot` / `SubTypeLoader` | `GameMode/` | The sub types of each game type that has config files, with their asymmetric descriptors and matchmaking config, reloaded when the files change (see [Sub types](#sub-types)). The catalog is a container singleton |
| `QueueStatusUpdates` | `GameMode/QueueStatusUpdates.cs` | Sends every online player a new queue status when a game type's sub types change. Container singleton |

## Flow

1. Client ready-up → `HandleJoinMatchmakingQueueRequest` → `MatchmakingManager.AddGroupToQueue`
   (penalty check is re-done here as the single choke point) → notifications to group members.
   A group also queues when every member has set their ready flag (`SetContextualReadyState`
   → `UpdateGroupReadyState`), and leaves the queue when one unreadies. Either way it queues
   for its `SelectedGameType`, the game type its sub types are filtered for: the request's
   game type becomes the group's first (the stock client sends the game type it shows, which
   is the group's; this guards against other clients), and a request for a game type with no
   queue (e.g. Ranked, which is
   queueable) is rejected. A group whose game type changes leaves the queue, as when its
   members change. Game type, ready flags and requested masks are kept by the group manager
   (doc 06).
2. Every tick: `MatchmakingQueue.Update()` → `TryMatch`, only while the host is `Enabled`
   (otherwise the queue keeps its groups). The manager updates each queue on its own: one
   that throws is logged and the others still run. A tick reads its game type's sub type
   snapshot once (see [Sub types](#sub-types)); when it is not the one the matchmakers were
   built from, the queue builds a new set first (they keep nothing between ticks), so a sub
   type added while the lobby runs is matched like the others:
   - `GetAndConvertQueuedGroups` per sub-type (respecting each group's sub-type mask and
     asymmetric descriptors). The asymmetric sub types of a base share one pool (their groups
     plus the base's), matched by the first one in `AsymmetricPvP.json`; the others match
     nothing. An asymmetric sub type without a matchmaking config of its own (`PvP.json`)
     has its base's (`SubTypeSnapshot.GetConf`). `MatchmakerRanked` seeds each
     pooled player's Elo under the key they are rated by, their own sub type's, if the
     account has none: any sub type's from the game type's (`PvP`, the Elo from before each
     sub type had its own, 2026-07-09), and an asymmetric one from the base sub type's, or
     from the game type's while the account has no Elo for the base. With nothing to start
     from, the key stays unset, which reads as the default 1500,
   - each sub-type's `Matchmaker` scores candidate matches,
   - `StartBestMatch` picks the globally best `ScoredMatchWithSubType` whose groups are
     unchanged, checks `IServerPool` availability, takes the groups out of the queue
     (`TryTakeGroups`) and asks its host, the manager, to start the game
     (`IQueueHost.StartGameAsync`). The groups are taken all at once or not at all: not if a
     player is blocked from games or has a queue block for the game type
     (`IQueueHost.IsBlockedFromMatch`, checked first), or if one of the groups has left the
     queue since (checked and taken under a lock that every removal takes); then the next
     match is tried.
     `StartMatch` shuffles each team: the matchmaker's order says nothing about who plays
     which slot, and the manager keeps the order it is given.
3. Leaving the queue: every removal goes through `MatchmakingQueue.RemoveGroup`, which tells
   its host when the group was queued (`IQueueHost.OnGroupLeftQueue`). The manager handles it
   in `NotifyGroupLeftQueue`: it re-filters the group's sub types, sends
   `MatchmakingQueueAssignmentNotification { MatchmakingQueueInfo = null }` to the players the
   group joined the queue with, and broadcasts a group refresh. This covers every path: a leave
   request, unready, a penalty or a group change (`RemoveGroupFromQueue`), and a match start
   (`TryTakeGroups`, before the game is created).
   The client clears its queue state only on this notification or a lobby disconnect. While it is
   set, the client locks its game mode (sub type) selection (`UICharacterScreen.RefreshBotSkillPanel`).
   The queue keeps the players each group joined with (`AddGroup`). They are the ones told it is
   queued and that it left, not its members at the time. A group change takes the group out only
   after the change is made, so a player who left (or was kicked, or joined another group, or
   whose solo group is gone with them) is told too. A player who joined is not told, as they were
   never told it was queued, and the stock client fails on a cleared assignment it was not in.
4. Post-game: `MatchmakingQueue.OnGameEnded` → `Elo.OnGameEnded` updates per-character and
   composite Elo values (`ELOKeyComponent` / `EloValues` in Framework). The match is rated by the
   Elo and confidence its players had when it was made (`MatchPlayerData`). Every team average in
   the update counts a player once for each character they control (`Elo.GetTeamAverage`): the
   team's Elo, and its confidence factor in the size of the change and in each player's share of
   it. `MatchmakerRanked`'s confidence balance of a match counts levels the same way. A player
   controlling several characters (asymmetric sub types, `AsymmetricSubType.cs`) weighs as much
   as that many players; with one character each, these are plain averages. A player's
   confidence is judged by their matches in the role the key rates, which `Elo.UpdateConfidence`
   asks the match history for (`MatchHistoryDao.FindBySubType`: the game type and the sub type
   the player played as, the one they queued for, newest first; each entry keeps it,
   `MatchEntry.SubType`, as an asymmetric game is recorded as its base). The limit is just
   enough to decide an upgrade to any level (`Elo.GetHistoryLimit`), and the query is not
   bounded by the latest matches of any kind (`Find`, 100), so a role played rarely is found
   however much else came after it. It is bounded by time instead: only matches that ended within the longest
   `EloConfidenceRetention` step count (`Elo.GetOldestMatchTime`), so a role last played before
   that counts as never played and its level is reset, where it would have decayed by every
   step (the same with the default steps and levels). A longest step reaching back past the
   earliest date (`TimeSpan.MaxValue`, a level that never decays) bounds nothing: the whole
   history is looked at. The database is searched by creation date, a day further back
   (`Elo.GetHistorySince`, no earlier than the earliest date): a match is created before it
   ends, and its creation date is saved with no time zone, which Mongo reads as the server's
   local time. The Mongo DAO has an index for it (sub type played, account, game type,
   creation date; created when the lobby starts, doc 07), so the query reads only the role's
   matches of the account, newest first, and stops at the limit. The lookup runs under the
   global Elo lock on the game server's bridge receive loop, so a slow one holds up other
   games' Elo updates (not their results, doc 04). The cached DAO passes it to the database:
   its cache holds only the latest 100.

## Sub types

A game type's sub types are what its players choose from: the queues' (PvP, Coop) and the
custom games' (Custom). Each game type that has config files has a `SubTypeSnapshot`, built
from them by `SubTypeLoader` and held by `SubTypeCatalog` (`LobbyServer/GameMode`, a container
singleton):

| Game type | Files (under `Config/`) |
|-----------|-------------------------|
| PvP | `GameSubTypes/DeathMatch.json`, `GameSubTypes/AsymmetricPvP.json`, `Matchmaking/PvP.json` |
| Coop | `GameSubTypes/Coop.json` |
| Custom | `GameSubTypes/Custom.json` |

A snapshot holds the sub types in their order (a group's mask has a bit per index), the
asymmetric sub types' descriptors, which sub types have draft bans (`HasBans`: `Bans` in the
file, which the client's `GameSubType` has no field for) and the matchmaking config
(`GetConf`: a sub type's own, an asymmetric one's base's if it has none, or the defaults). A
game type's sub types file must be there; `AsymmetricPvP.json` and `PvP.json` may be missing,
which is logged as an error and taken for no asymmetric sub types and the default config. A load
throws for a sub types file that is missing, a file that cannot be read or parsed, and two sub
types of one name; at startup, that stops the lobby.

The asymmetric sub types come after the base ones, each a copy of its base (`AsymmetricSubType.cs`).
An entry named like a sub type before it (its base included) is ignored: `GetConf` would follow
one named like its base to itself until the stack overflowed, which takes the lobby down. So is
one whose base is asymmetric (the game would start as an advertised sub type, its players joining
the pool as fillers), and one with the base and number of characters of one before it
(`FindAsymmetricDescriptor` and `Elo.UpdateConfidence` tell them apart by nothing else). So are
one with no name (or a null entry in the file), one whose base has bots (its matchmaker fills each
team with players, and the game, started as the base, would add the bots on top), one controlling
fewer than 2 characters (with one, its games would be recorded like a base filler's and the two
would build each other's confidence) and one controlling more than a team of the base holds (never
matched). Such an entry is left out, as is one whose base is not found, and logged as an error on
each load.

The catalog watches each game type's files (`IConfigFiles`, doc 10) and loads the game type again
when one of them changes, replacing its snapshot whole; a change to one game type's files never
rebuilds another's. A reload that fails is logged and keeps the previous snapshot. A reload that
succeeds raises `Changed` with the old and the new snapshot, one reload at a time:

- every online player gets a new queue status (`QueueStatusUpdates`); the client takes one at
  any time and redraws character select;
- the groups queued with a bit whose sub type was renamed, moved or removed
  (`SubTypeChange.ChangedBits`) leave the queue, and their members are asked by system message
  to check their selection and queue again (`MatchmakingManager.UnqueueGroupsOfChangedSubTypes`).
  Masks are not translated by name: the client keeps its own bits for a solo player or a group's
  leader. A change that keeps every sub type at its index unqueues nobody: a sub type's contents
  edited, or one added after all the others (in PvP, a base sub type added to `DeathMatch.json`
  moves the asymmetric ones after it). The queued groups' masks are not filtered again (doc 12,
  B9).

Each operation reads one snapshot and keeps to it. A match keeps the snapshot it was made with
(`Game.SubTypeSnapshot`, passed to `StartGameAsync` by the queue or a match event): its draft's
bans come from it, and so does its Elo update's config (`MatchFinalizer` passes it to
`OnGameEnded`). A match event keeps the PvP snapshot from its creation, and a custom game the
Custom one from its own. Snapshots are immutable by convention only (doc 12, B6).

## Waiting time in ranked scoring

`MatchmakerRanked.RankMatch` has two waiting time factors, tunable side by side in `PvP.json`:

- `WaitingTimeWeight` — root mean square of seated waiters' times, capped as a whole at
  `WaitingTimeWeightCap`. Rewards seating *some* long waiter, with diminishing returns for each
  additional one; once the cap is reached, it stops telling candidates apart.
- `SeatedWaitingTimeWeight` — sum of seated waiters' times, each capped at
  `SeatedWaitingTimeWeightCap`, divided by seat count. Ranks exactly like a penalty for every
  waiter left out, so each long waiter's claim is independent of who else is seated.

`WaitingTimeGroupMemberFactor` sets a group's weight in both factors to
`1 + factor × (members − 1)`: 0 counts a group once like a solo, 1 counts every member.

## Queue penalties

`QueuePenaltyManager` penalizes wasting other players' time by leaving a PvP game (Draft is a
PvP sub-type with `RankedFreelancerSelection`). Switched by `MatchAbandoningPenalty` in
`lobby.yaml`. State lives in `AdminComponent.ActiveQueuePenalties[PvP]` (block timeout,
offense count, parole timeout); `CheckQueuePenalties` refuses queueing for the player and
tells their group. A new block takes the player's group out of the queue (`QueueBlockApplied`),
and keeps a match the player is in from being taken from the queue (`IsBlockedFromQueue`, which
tells no one; see "Per-player blocks" for the order). A block that lands while
`MatchmakingManager.AddGroupToQueue` is running is found by a second check after the add, as
with per-player blocks.

**When leaving is penalized** — `IssueQueuePenalties`, called from `Game.OnPlayerDisconnect`
(the game server reports a lost connection) and `MatchCancellation` (the player whose
disconnect/AFK cancels the match):

- Never in a match started with `MatchParameters.SkipQueuePenalties` (a match event's, see
  "Matches started outside the queue"): no block and no offense, whenever the player leaves, and
  `MatchCancellation` does not report the dodge either. Leaving such a match does not affect the
  player's queueing.

- Normal PvP: only once the match has started. `Game.MatchStarted` is set when the game server
  reports `Started`, i.e. every player has loaded or timed out loading. `GameStatus` can't be
  used for this: the lobby sets `Started` itself right after launching. Dropping while loading
  (from `Launching` on) is free — more likely a technical issue than malice.
- Normal PvP character select (`FreelancerSelecting`, i.e. duplicate freelancer resolution, and
  `LoadoutSelecting`): leaving cancels the match, which gets a flat
  `QueuePenaltyCharacterSelectDuration` (40 s) block. It isn't an offense: no escalation, the
  count and parole are untouched, a longer active block is kept, and no `OnPenalty` audit is sent
  (the dodge is already reported by `MatchCancellation`).
- Draft: also during the draft itself (`FreelancerSelecting`…`Launching`), but not while loading.
- Collapse: once `QueuePenaltyCollapseThreshold` (default 2) other players are replaced with
  bots, further leavers are not penalized.
- One offense per game: leaving the same game again (after reconnecting) re-applies the block
  recorded in the match's `LeaverPenalties`, without escalating. The record also holds when the player
  last left (`GamePenalty.LeftAt`), for the `LeftNearEnd` pardon.
- Right after the game ended (until `Game.StopTime`, 8 s after the summary, however long the
  Elo update takes, as the results are counted from it too): a short
  non-offense block of up to 30 s, only if the game has a result.

**Escalation** — `EvaluatePenalty` (pure, unit-tested): base duration
(`QueuePenaltyPvPBaseDuration` 5 min, covering the game server's reconnection period;
`QueuePenaltyDraftBaseDuration` 5 min) × `QueuePenaltyEscalationRatio` (1.2) ^ (offense − 1),
capped at `QueuePenaltyEscalationCap` (30 min). The offense count resets once
`QueuePenaltyParoleWindow` (7 days) passes without a new offense.

**Pardons** — `PardonQueuePenalties` forgives players penalized in that game (each once): the
offense no longer counts, and the block is cut to 15 s. Reasons (`PardonReason`):

- `EveryoneLeft`: every human (not bots or proxies) left a running match, so it broke rather
  than was abandoned.
- `NoResult`: a started match ended without a win or a tie (`Game.HasResult`) — the game server
  was lost (no summary, recorded as a tie), an admin ended it with no result
  (`Game.AdminEndGame(GameResult.NoResult)`, sent to the game server as a tie), or the lobby
  shut down (`IGameRegistry.StopAllGames`). Canceled matches never started, so their dodger stays
  penalized.
- `CameBack`: the game ended with a result, and the leaver had reconnected and stayed until
  the end.
- `LeftNearEnd`: the game ended naturally (`Game.EndedNaturally`: a team won by itself; ties
  and games ended by an admin don't count) within `QueuePenaltyLateLeaveWindow` (30 s, zero
  disables) after the player's latest leave. This covers quitting on the end screen: the game
  server sends the summary about 5 s after the match ends, and until then the lobby treats the
  game as running. The window counts from when the lobby learns of the leave. That is instant
  for explicit leaves (`DisconnectPlayerRequest`), but dropped connections are reported only
  after the game server's reconnect grace (`GameServerClientReconnectTimeout`, 60 s in the
  game server config), so for them the window effectively reaches back that much further.

A pardon can't restore the parole window that the pardoned offense refreshed.

The manager sees a match as `IMatchFacts`. The match holds its `LeaverPenalties`, whose lock is
held while they and the accounts' blocks change. The events are raised and the messages sent
after it is released, so their handlers may take locks of their own.

## Matches started outside the queue

`IMatchmakingManager.StartGameAsync` is public: the queue calls it through `IQueueHost` with
shuffled teams, and another caller can start a match directly. `IMatchmakingManager.StartGame`
starts one the same way without waiting for it: it returns the game once the game has taken the
players in (the start runs on the caller's thread up to its first wait, the draft or the loadout
selection), called off (`Game.IsCancelled`) if it could not start, for a player who is offline
for one, and null if no game server is free. Both take the sub type snapshot the match is made
with, which the game keeps (see [Sub types](#sub-types)). The match events (`MatchEventManager`) start their
matches with it. A direct call keeps the order of the teams it gives, and the characters in each
`MatchPlayerData.SelectedCharacters` are played (doc 04). The optional `MatchParameters` say how
such a match differs: `SkipEloUpdate` (the result changes no one's Elo or Elo confidence, doc 04;
the match is recorded in the match history as an unrated game of its sub type,
`MatchEntry.UnratedSubType`, so it does not count for the confidence of that sub type's later
rated games either), `SkipQueuePenalties` (leaving the match is not penalized nor logged as a
dodge, see "Queue penalties") and `PreselectedMap` (played instead of a map from the sub type's pool; the
caller validates it, `PvpGame` only warns when it is not in the pool). `IQueueHost` has no
parameters: a queue match always uses the defaults. `SubTypeSnapshot.FindAsymmetricDescriptor`
finds the asymmetric sub type for a base sub type and a character count, for a caller that
assigns asymmetric sub types itself.

## Per-player blocks

`GameTypeAvailabilityManager` (`LobbyServer/GameMode`, a container singleton on an
`IClientNotifier` and the sub type catalog, whose sub types the queue status lists) keeps blocks per player: each from a source (a match event, an admin)
with a reason shown to the player and `DisableFlags`: `Games` (being in the queue, readying up
outside a game, creating or joining any game; in the queue status every game type) and
`GroupManagement`. A blocked player plays nothing, the tutorial included. A player is blocked from
something while any of their blocks covers it; one lock guards the blocks, and the queue status
a block or unblock changes is sent after it is released, to an online player only. A status that
fails to be built or sent is logged, and the change stands. Blocks are in memory only. `Block`
sets a source's block, replacing the one the player had from it; `TryAddBlock` sets it only if
there is none and `TryReplaceBlock` only if there is one, so that an admin does not replace or
re-create a block by mistake. `Unblock` returns whether there was one; a missing one is not an
error, since an admin may have lifted it first. A `Games` block takes the player's group out of the queue: setting it raises
`GamesBlocked` after its lock, even if the status failed, calling each handler on its own (one
that throws is logged, and the block stays set), and `MatchmakingManager` handles it with `UnqueueBlockedPlayer`, as it
does a queue penalty block. A block that lands while `AddGroupToQueue` is running, after its
checks, can have its unqueue run before the group is added, finding nothing to remove; so
`AddGroupToQueue` checks every member again after the add (blocked from games or queue-blocked,
telling no one) and, if one is, takes the group out as the unqueue would have, then refuses it
as its checks before the add do: the leader is told why and the group's ready state is reset,
and the join request gets a failure. The block is stored before its unqueue runs, so one the
unqueue missed is found then. Queue penalty blocks are handled the same way. A queue priority
credit the group requeued with is used up by then, which is accepted.

A match is checked just before its groups are taken from the queue
(`MatchmakingQueue.TryTakeGroups`): a player blocked from games, or with a queue penalty block,
keeps it from starting. A block is stored before its unqueue runs, so one stored before the
check is found whether that has happened yet or not; one stored after it is unqueued before the
groups are taken, which stops the match too, or after, which counts as a game the player is
already in. The check needs no lock for that, so the accounts it reads are not read under one.
The game has the player only once `PvpGame.StartGameAsync` gets to `JoinGame`. That runs on the
matchmaking thread right after, with nothing awaited before it, but code that sets a block and
then looks for the player's game can find neither the queue nor a game. `MatchEventManager` sets
its blocks when an event is activated and looks for the players' games when an admin starts a
match of it, later.

By design, a block does not take a player out of a game they are already in. These all carry on:
- a matchmade game in character select, the draft or in progress;
- a custom game lobby, since readying up inside a game isn't checked and the game starts once
  everyone in it is ready;
- practice and the tutorial.

Whoever sets the block handles a player who is busy: `MatchEventManager.StartMatch` refuses while
a player of the event is in a game ("Match events").

Who asks: `MatchmakingModule` (join queue, for every member of the group: a failed response
with `GameModeUnavailable@Global` and a system message naming the blocked member; ready up
outside a game: the ready state is reset), `MatchmakingManager.AddGroupToQueue` (every path
into the queue, group ready-up included, where a member's ready state can predate their block:
the leader is told why and the group's ready state is reset, as for a queue penalty),
`GameLifecycleModule` (create game, every game type including Practice and Tutorial; the same
failure and a system message), `CustomGameModule` (join game, with the same failure and message;
a custom game takes in the creator's whole group, so creating one asks every member, and the
message names a blocked member; accepting a custom game invite, which the block may postdate: a
system message, and the inviter is told the player failed to join),
`GroupModule` (promote, kick, invite, join,
accepting an invite or request, leave; rejecting is allowed; accepting also asks for the player
who sent the invite or request, who may have been blocked since; a refused acceptance uses the
invite or request up, so both players are told why it failed whichever of them is blocked;
a leader may still kick a blocked member), and `LoginModule` (the queue status
at login, `GetQueueStatus`). Admins set blocks through the admin API (`GameTypeBlockController`,
doc 09) with `TryAddBlock` and `TryReplaceBlock`; match events set them with `Block`, from a
source of each event's own.

What the stock client makes of it: its play menu greys out Practice, Coop, PvP and Ranked from
the queue status. With all of them grey it selects its hidden Solo button and looks Solo up in
the queue status, so the status always has a Solo entry with nothing to play
(`GameTypeAvailabilityManager.GetSoloGameTypeAvailability`). The Custom button and the tutorial buttons (escape menu, landing page,
new-player screen) do not read it, so those are refused only when requested. A refused tutorial
leaves the client on a broken landing page (no `AllowRetry`; with it, the client would re-request
every 5 s), which is accepted. Replays are played by the client alone and cannot be blocked
from the lobby. The client changes that would close both gaps, and a Solo selection that
outlives the block, are open issues in doc 12, B9 ("Per-player blocks").

## Match events

`MatchEventManager` (`LobbyServer/Event/`, a container singleton) runs matches between two fixed
teams, started by hand from the admin API (`MatchEventController`, doc 09) and the admin page's
Events (`/events`), or by external software through the service API (`ServiceApiEventController`,
doc 09, "Service API"). Events are PvP only and kept in memory only, as blocks are: a lobby restart
loses them. A finished event is listed for a day (`FinishedEventLifetime`) and then dropped,
which is checked whenever events are read or changed.

An event created through the service API is its token's (`MatchEventStatus.Owner`: the token's id
and name, fixed for the event's life): on the service API only that token sees it, runs it and
gets its webhooks. Admins see and run every event, and the admin page names a service's event's
token. An admin's event has no owner and sends no webhooks.

An event's states (`MatchEventState`). Every operation checks the event's state under the
manager's one lock and does nothing if it does not allow it (`WrongState`):
- `Pending`: created (`CreateEvent`). Its players are its own, and in no other event that has not
  finished, but are held to nothing.
- `Active`: `ActivateEvent`, from Pending. Each player gets a block from the event's own source
  (`MatchEvent:{id}`; `Games` and `GroupManagement`), the characters the event gives them are
  selected for them, and each team is put in a group its first player leads: the group the team
  has or its first online player's, as long as no one from outside the team is in it, or else a
  new one. A player of an Active
  or InProgress event who logs in (`ISessionRegistry.OnSessionReady`) is put in their team's
  group, which is formed then if none of the team was online, and its first player leads it once
  they are in it.
- `InProgress`: from `StartMatch` until the match is over, whichever way it ends; then Active
  again.
- `Completed` (`CompleteEvent`, from Active only) and `Cancelled` (`CancelEvent`, from any state
  but these two; it ends a match being played with no result, `Game.AdminEndGame`). Both lift the
  event's blocks and free its players for another event. A player is mapped to the one unfinished
  event they are in, and finishing an event removes only the mappings to it. The team groups are
  left as they are, for the players to leave.

The players are told of the activation, the completion and the cancellation by system message.

Creating one takes a name, a base PvP sub type (not an asymmetric one;
`GetSubTypes` lists them with their teams' sizes, how many characters a player can be given and
their active maps) and the two teams, the first player of each its captain. A player may be
given characters, their own first and then the ones they control besides it, and plays the
base's asymmetric sub type for that many (`SubTypeSnapshot.FindAsymmetricDescriptor`); a player
given none plays the character they have selected when a match starts. The request is refused
(`InvalidRequest`) for no name, an unknown or asymmetric sub type, an empty team or one bigger
than a group can be, an unknown account, a player in the event twice, a character that is not
playable in PvP (`CharacterRules`; placeholders such as `PendingWillFill` included), a character
twice in a team (the other team may have it), or a team whose characters do not fill the sub
type's team (`TeamAHumanPlayers`, counted as `PvpRosterBuilder` counts them: one per player, or as
many as they are given). A player in another event that has not finished is a
`PlayerInAnotherEvent`.

Selecting a player's characters, at activation and at each start: their account gets them as its
last character and remote characters, saved, and the player is sent
`ForcedCharacterChangeFromServerNotification` and `PlayerAccountDataUpdateNotification`, and their
group a refresh. Nothing for a player who has them selected already or is given none.

`StartMatch` refuses a map that is not an active one of the sub type's pool (`InvalidRequest`),
a player who is offline (`PlayerOffline`) or in a game (`PlayerInGame`: their connection's game,
the draft included, or one the game registry has them in; a block leaves a player in a game they
are already in). It then selects the players' characters and calls `IMatchmakingManager.StartGame`
(above) with the teams in the event's order, clones of the event's sub types (its own, which the
game is played as, then the asymmetric ones its players play) and the snapshot they are from (the
PvP sub types when the event was created), `SkipEloUpdate`,
`SkipQueuePenalties` and the map.
Refused if no game server is free (`NoGameServer`) or the game comes back called off
(`MatchCalledOff`). It subscribes to the game's `OnGameFinished` before checking the latter, so
that an end after the check reaches it, and answers once the game has taken the players in: the
draft or the loadout selection goes on in the background.

Each match is in the event's status (`Matches`): its game's process code, the map, when it
started and ended, and while it is played its game's status, turn and score. Once it is over it
has an outcome (`EventMatchOutcome`: a win, a tie, no result when the game server was lost or the
game was ended with none, or called off before launch: a dodge, a player who left or went
offline, a lost game server) and the score and turns from the game server's summary, or as last
reported if there is none.

A player who drops out of a launched match gets back in with the usual reconnect (doc 04,
"Reconnection"), as from a queue game: the match is a `PvpGame` registered as a queue game is,
the event's block does not stop a rejoin, and the client offers it for a PvP game at login and each
time its play screen opens, so a player who declined it once can still take it. Logging in puts
them back in their team's group as well (above). The manager adds nothing of its own to the
reconnect. One who drops before launch calls the match off (`Cancelled`), so there is nothing to
rejoin.

The manager raises `MatchEnded` when a match is over, whichever way it ends, and `EventFinished`
when an event is completed or cancelled; a cancel that ends a match raises both, in that order.
Each passes the event's status as the change left it, and is raised after the lock is released,
so a handler may call the manager; a handler that throws is logged, and the change stands. A
refused operation raises nothing. `MatchEventWebhooks` (doc 09, "Service API") sends them to the
event's owner as webhooks. The admin page reads the events every 5 seconds.

The manager's refusals (`MatchEventError`) are kinds of their own; the admin API and the service
API answer 400 for `InvalidRequest`, 404 for `NotFound` and 409 for the others (doc 09).

## Observations

- This subsystem has the clearest seams in the codebase: matchmaker strategies and Elo are
  already dependency-injected and covered by tests (`MatchmakerTest`, `EloTest`,
  `QueuePenaltyManagerTest`, `QueuePenaltyIssueTest`, `QueuePenaltyClockTest`,
  `QueuePriorityManagerTest`, `MatchmakingQueueTest`, `MatchmakingManagerTest`,
  `SubTypeLoaderTest`, `SubTypeCatalogTest`).
- `MatchmakingQueue` and `MatchmakingManager` take eleven and twelve constructor parameters,
  which shows how much the queue does (doc 12, B2): bookkeeping, mask algebra, the asymmetric
  pool, match orchestration and status notifications in one class (the sub types and their
  config are the catalog's). The split is Stage 5.
- Group data for matchmaking is pulled through `IGroupRegistry`; queue holds group ids
  and re-resolves membership each tick (robust to group edits, but O(n) lookups everywhere).
