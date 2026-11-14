# 05 – Matchmaking

## Responsibilities

Queue groups per game type, periodically try to assemble balanced matches, compute/update
Elo, and apply queue penalties (dodging, leaving) and priorities.

## Key classes

| Class | Location | Notes                                                                                                                                                                                                                                                                        |
|-------|----------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `MatchmakingManager` | `Matchmaking/MatchmakingManager.cs` | Static facade: queue map (`Coop`, `PvP` active; Ranked/Custom commented out; Practice is a solo game, see doc 04), add/remove group, `StartGameAsync`, global `Enabled` flag. Owns sub-type mask reconciliation (`UpdateSelectedSubTypes`: the leader's requested mask for the group's game type, kept by the group manager, filtered by what the group can queue for in that game type, into `GroupInfo.SubTypeMask`). Takes `IGroupRegistry` and subscribes to `OnMembersChanged` (a group whose members or leader changed leaves the queue) and `OnGameTypeChanged` (the group's sub types are filtered again) |
| `MatchmakingTask` | `Matchmaking/MatchmakingTask.cs` | `PeriodicRunner` calling `MatchmakingManager.Update()`                                                                                                                                                                                                                       |
| `MatchmakingQueue` | `Matchmaking/MatchmakingQueue.cs` | 788 lines. Per-game-type queue: queued groups w/ timestamps, sub-type mask handling, asymmetric sub-types (e.g. one player controlling 3 characters while others control one each), config hot-reload, match scoring across sub-types, queue-status notifications to clients |
| `Matchmaker` (abstract) | `Matchmaking/Matchmaker.cs` | Contract: `GetMatchesRanked(queuedGroups)` → scored matches; defines `MatchmakingGroup`, `Match`, `ScoredMatch`                                                                                                                                                              |
| `MatchmakerBase` / `MatchmakerRanked` / `MatchmakerFifo` / `MatchmakerSingleGroup` | `Matchmaking/` | Strategies. `MatchmakerRanked` is Elo-balance-scored with many weighted criteria from `MatchmakingConfiguration`; **takes `AccountDao` + config `Func` via constructor** (the testable pattern), with a convenience ctor defaulting to `DB.Get()`                            |
| `Elo` | `Matchmaking/Elo.cs` | Static, but parameterized with `IAccountProvider`/`IMatchHistoryProvider`/`IAccountUpdater` delegates (`EvoS.Framework/DataAccess/EvosDelegates.cs`) — testable                                                                                                              |
| `QueuePenaltyManager` | `Matchmaking/QueuePenaltyManager.cs` | Leave/dodge penalties and pardons (see [Queue penalties](#queue-penalties)), persisted in account admin component; raises `OnPenalty`/`OnPardon` for the Discord audit (`DiscordManager.Start` receives the container's instance) and `QueueBlockApplied`, on which `MatchmakingManager` removes the player's group from the queue. Instance behind `IQueuePenaltyManager` on an injected `TimeProvider`; static forwarders remain for `Game` and `AdminController` |
| `QueuePriorityManager` | `Matchmaking/QueuePriorityManager.cs` | Priority windows (e.g. compensating players whose match was dodged). Instance behind `IQueuePriorityManager` on an injected `TimeProvider`; static forwarders remain for `Game` and `MatchmakingQueue` |
| `MatchmakingConfiguration` / `MatchmakingConfigBundle` | `Matchmaking/` | Per-sub-type tunables loaded from `LobbyServer2/Config/Matchmaking/PvP.json` (hot-reloadable)                                                                                                                                                                                |

## Flow

1. Client ready-up → `HandleJoinMatchmakingQueueRequest` → `MatchmakingManager.AddGroupToQueue`
   (penalty check is re-done here as the single choke point) → notifications to group members.
   A group also queues when every member has set their ready flag (`SetContextualReadyState`
   → `UpdateGroupReadyState`), for the group's `SelectedGameType`, and leaves the queue when
   one unreadies. Game type, ready flags and requested masks are kept by the group manager
   (doc 06).
2. Every tick: `MatchmakingQueue.Update()` → `TryMatch`:
   - `GetAndConvertQueuedGroups` per sub-type (respecting each group's sub-type mask and
     asymmetric descriptors),
   - each sub-type's `Matchmaker` scores candidate matches,
   - `StartBestMatch` picks the globally best `ScoredMatchWithSubType`, removes the groups,
     and calls `MatchmakingManager.StartGameAsync` (checks `ServerManager` availability first).
3. Leaving the queue: every removal goes through `MatchmakingQueue.RemoveGroup`, which raises
   `GroupRemoved` when the group was queued. `MatchmakingManager` subscribes to the queues it
   creates and handles it in `NotifyGroupLeftQueue`: it re-filters the group's sub types, sends
   every member `MatchmakingQueueAssignmentNotification { MatchmakingQueueInfo = null }`, and
   broadcasts a group refresh. This covers every path: a leave request, unready, a penalty or a
   group change (`RemoveGroupFromQueue`), and a match start (`StartMatch`, before the game is
   created). The client clears its queue state only on this notification or a lobby disconnect.
4. Post-game: `MatchmakingQueue.OnGameEnded` → `Elo.OnGameEnded` updates per-character and
   composite Elo values (`ELOKeyComponent` / `EloValues` in Framework).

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
tells their group.

**When leaving is penalized** — `IssueQueuePenalties`, called from `Game.OnPlayerDisconnect`
(the game server reports a lost connection) and `Game.CancelMatch` (the player whose
disconnect/AFK cancels the match):

- Normal PvP: only once the match has started. `Game.MatchStarted` is set when the game server
  reports `Started`, i.e. every player has loaded or timed out loading. `GameStatus` can't be
  used for this: the lobby sets `Started` itself right after launching. Dropping while loading
  (from `Launching` on) is free — more likely a technical issue than malice.
- Normal PvP character select (`FreelancerSelecting`, i.e. duplicate freelancer resolution, and
  `LoadoutSelecting`): leaving cancels the match, which gets a flat
  `QueuePenaltyCharacterSelectDuration` (40 s) block. It isn't an offense: no escalation, the
  count and parole are untouched, a longer active block is kept, and no `OnPenalty` audit is sent
  (the cancellation is already logged by `Game.LogDodge`).
- Draft: also during the draft itself (`FreelancerSelecting`…`Launching`), but not while loading.
- Collapse: once `QueuePenaltyCollapseThreshold` (default 2) other players are replaced with
  bots, further leavers are not penalized.
- One offense per game: leaving the same game again (after reconnecting) re-applies the block
  recorded in `Game.PenalizedPlayers`, without escalating. The record also holds when the player
  last left (`GamePenalty.LeftAt`), for the `LeftNearEnd` pardon.
- Right after the game ended (until `Game.StopTime`, 8 s after the summary): a short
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
  shut down (`GameManager.StopAllGames`). Canceled matches never started, so their dodger stays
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

## Observations

- This subsystem has the clearest seams in the codebase: matchmaker strategies and Elo are
  already dependency-injected and covered by tests (`MatchmakerTest`, `EloTest`,
  `QueuePenaltyManagerTest`, `QueuePenaltyIssueTest`, `QueuePenaltyClockTest`,
  `QueueBlockAppliedTest`, `QueuePriorityManagerTest`).
- `MatchmakingQueue` still talks directly to `SessionManager`/`GroupManager`/`ServerManager`
  statics and composes client notifications itself — queue logic and notification fan-out
  are entangled.
- Group data for matchmaking is pulled through `GroupManager` statics; queue holds group ids
  and re-resolves membership each tick (robust to group edits, but O(n) lookups everywhere).
