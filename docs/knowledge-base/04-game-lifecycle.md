# 04 – Game Lifecycle (Bridge & Games)

## Responsibilities

Manage the pool of external game-server processes, launch matches on them, track match
state, handle disconnect/reconnect/dodge, and finalize results (stats, Elo, Discord posts).

## Key classes

| Class | Location | Notes |
|-------|----------|-------|
| `BridgeServerProtocol` | `LobbyServer2/BridgeServer/BridgeServerProtocol.cs` | Websocket connection *to one game-server process*. Auth challenge on open, registration, message relay. Exposes **events** (`OnGameEnded`, `OnStatusUpdate`, `OnPlayerDisconnect`, `OnServerDisconnect`, `OnGameMetricsUpdate`). Built by the container (transient, as `LobbyServerProtocol`) from the server pool, the session registry and `IGameServerKeys` |
| `BridgeMessageSerializer` | `LobbyServer2/BridgeServer/BridgeMessageSerializer.cs` | Binary (de)serialization + message-type table for bridge messages (`Messages/` folder) |
| `GameServerKeyManager` | `LobbyServer2/BridgeServer/GameServerKeyManager.cs` | Public-key fingerprint approval workflow (approved/pending/declined/revoked) backed by `GameServerKeyDao`; pending servers wait for admin approval. A container singleton over the server pool, the DAO and the clock; the connection sees it as `IGameServerKeys` (`IsKeyInUse`, `RegisterConnection`, `AddPending`, `RemovePending`), the admin API's `GameServerKeyController` as the class. Raises `AdminAttentionNeeded` with a message for the admins (a new key pending; an approved key connecting from another address, held pending again); `DiscordManager.Start` subscribes and posts it to the admin log |
| `ServerManager` | `LobbyServer2/BridgeServer/ServerManager.cs` | Pool of registered servers, an instance behind `IServerPool` with static forwarders; pick order (random/alphabetical) from config; reserve-for-game; delayed shutdown after game end |
| `GameManager` | `LobbyServer2/BridgeServer/GameManager.cs` | Registry `processCode → Game`, an instance behind `IGameRegistry` with static forwarders; creates `PvpGame`s; reconnect-server rebinding; Prometheus game gauges; `OnGameUnregistered` (the shutdown service waits on it) |
| `Game` (abstract) | `LobbyServer2/BridgeServer/Game.cs` | **1,419 lines.** Match orchestration: team fill (humans + bots), character validation/duplicates, ready state, launch, status transitions, dodge handling & queue-priority compensation, starting the ranked draft (`RunDraft`), reconnection, finalize (stats/Elo/TrustWar/Discord) |
| `DraftController` | `LobbyServer2/BridgeServer/DraftController.cs` | Ranked draft state (`RankedResolutionPhaseData`, deck, current sub-phase) and the phase loop (`RunAsync`): timers, bot picks, auto-lock on timeout. Created per game by `Game.RunDraft` when the sub type has `RankedFreelancerSelection` (`Game.Draft`, null otherwise). Client requests come in through `Hover`/`Ban`/`Select`/`Trade` (called by `DraftModule`), which check the sub-phase and return a `DraftRequestResult`. Reaches its game only through `IDraftHost` (roster, timeouts, bans setting, connectivity check, cancel, snapshot sending incl. the TeamB swap, final character info), which `Game` implements. Sub-phases wait on an injected `TimeProvider`; a lock-in or the match's cancellation token (cancelled in `CancelMatch`) ends the wait early. One lock per draft guards its state: requests run under it as a whole, and the loop takes it for sub-phase setup, resolution and the final roster update, never across an await or while canceling the match. Bans, lock-ins and trades are rejected once their sub-phase has closed |
| `PvpGame` | `LobbyServer2/BridgeServer/PvpGame.cs` | Matchmade game: fill teams, pick map, assign players, launch |
| `CustomGame` | `LobbyServer2/LobbyServer/CustomGames/CustomGame.cs` | Player-created game: owner, team management via `GameInfoUpdateRequest`, starts when owner launches |
| `CustomGameManager` | `LobbyServer2/LobbyServer/CustomGames/CustomGameManager.cs` | Static registry of custom games + subscriber list for the custom-game browser |
| `CustomGameInvites` | `LobbyServer2/LobbyServer/CustomGames/CustomGameInvites.cs` | Pending custom game invites (`CustomGameManager.Invites`), see below |
| `SoloGame` (abstract) | `LobbyServer2/BridgeServer/SoloGame.cs` | Single-human game launched right away on a `CreateGameRequest` (no queue, no character select). `SoloGame.Start` reserves a server before the response so failures go into `CreateGameResponse`; no accolades, stats or finalize delay |
| `TutorialGame` / `TutorialManager` | `LobbyServer2/LobbyServer/Tutorial/` | `SoloGame` on `CargoShip_Tutorial1` as Lockwood; the game server's script spawns the NPCs |
| `PracticeGame` / `PracticeManager` | `LobbyServer2/LobbyServer/Practice/` | `SoloGame` on `VR_Practice` with the selected freelancer; the map's NPC spawners add the bots (they aren't in `TeamInfo`); gated by `GameTypePracticeAvailable`, and refuses characters that `CharacterRules.CheckCharacter` rejects (Will Fill, test freelancers, unknown types) |

## Game-server registration (bridge handshake)

1. Server connects to `/BridgeServer`; `HandleOpen` sends a nonce challenge
   (`ServerAuthChallengeNotification`).
2. `RegisterGameServerRequest` carries a public key + signature over the nonce;
   `GameServerAuth.VerifySignature` gates registration.
3. Key fingerprint status decides: Approved → `ServerManager.AddServer`; Pending → held in
   `GameServerKeyManager` until an admin approves (admin API / UI); Declined/Revoked → reject.
4. Reconnecting servers (same process code, or a server that reports itself private, i.e.
   mid-game, e.g. after a lobby restart) re-bind to their existing `Game`: `ServerManager`
   raises `IServerPool.OnServerReconnected`, which `GameManager` subscribes to in its
   constructor.

## Match lifecycle (PvP)

1. `MatchmakingManager.StartGameAsync` → `GameManager.CreatePvpGame` (reserves a server) →
   `PvpGame.StartGameAsync`, with optional `MatchParameters` (preselected map, no Elo
   update; doc 05).
2. `FillTeam`: converts `MatchPlayerData` into `LobbyServerPlayerInfo`s, adds bots where
   configured, validates connectivity. Each player plays `SelectedCharacters[0]` and each
   of their proxies `SelectedCharacters[i+1]` when that is a playable character
   (`CharacterRules.IsPlayable`); otherwise, as for every queue match until plan 29, the
   account's last character, and for a proxy its last remote character in that slot or a
   picked one. The queue's list is the account's characters at match time
   (`AccountComponent.GetLastCharacters`), padded with `PendingWillFill`, which is why
   placeholders do not count. `CheckDuplicatedAndFill` resolves duplicate/unavailable
   characters (forced randoms); optional ranked draft (`Game.RunDraft` → `DraftController.RunAsync` — a
   multi-sub-phase async state machine with timers, trades, bans). The phase order comes from
   `DraftController.GetDraftPhases`: a double pick whose two slots belong to one account (proxies) is split
   into two single picks, and there is no trade phase under `ControlAllBots`.
3. `BuildGameInfo` + `AssignServer`: subscribes `Game` methods to the server connection's
   events. `SendGameAssignmentNotification` to clients; when all load,
   `BridgeServerProtocol.LaunchGame` sends `LaunchGameRequest` with team/session info.
4. During play: status notifications (`OnStatusUpdate` → `SetGameStatus`; the server's
   `Started` sets `MatchStarted`), metrics, player disconnect notifications (leave penalties
   via `QueuePenaltyManager` — see doc 05, queue-priority grants to innocents when a match is
   cancelled).
5. End: `ServerGameSummaryNotification` → `OnGameEnded` → `FinalizeGame`: processes
   accolades/badges, then starts the results (`MatchResultsNotification`,
   `SendMatchResultsAfterGG`) on a timer: they go out when the GG window (`ServerGGTime`)
   ends, counted from the summary, however long what follows takes (the client gives up on
   them 15 s after its GG-pack timer). Then it persists match history, updates Elo (`MatchmakingManager.OnGameEnded` →
   queue → `Elo`; skipped when `SkipEloUpdate` is set), raises `Game.OnGameFinished` (after the summary is set and Elo
   is updated, before the status becomes `Stopped`; each handler is called on its own
   (`Extensions.InvokeEach`), so a throwing one is logged and the other handlers and the
   rest of the end still run; nothing subscribes on the refactoring branch, the game
   factory step is meant to move the Elo update onto it, doc 12, 3d. It is raised once for
   every end of a game: here, and with no summary by a cancelled match (`CancelMatch`,
   `IsCancelled`) and by the lobby shutting down (`GameManager.StopAllGames`, before the
   status becomes `Stopped`). A custom game that ends in its lobby (`Assembling`) does not
   raise it, whether it is closed, fails to start or the lobby shuts down: its players were
   only gathering for it (`Game.HasBegun`). Neither does `StartCustomGame` terminating the
   gathering game it then launches), pardons leavers
   when there's no result, they came back, or the match was won right after they left
   (`QueuePenaltyManager.OnGameEnded`), and starts the reports (Trust War contributions,
   stats, Discord game log; `SendReports`, off the bridge receive loop), which nothing
   waits for, so a slow or failing one does not hold up the end. After the results and
   `ServerShutdownTime`, clients get `Stopped` (unassigned) and the game terminates;
   `ServerManager.DisconnectServer` shuts the server down after configured delays.
   - If the game server disconnects and doesn't come back within `ServerReconnectionTimeout`,
     `OnServerDisconnect` ends the game with no summary: recorded as a tie, but
     `HasResult` is false. A game being set up (freelancer selection to launch) is cancelled
     instead, and a cancelled one is left alone: cancelling shuts its server down.
   - Admins end games through `Game.AdminEndGame(GameResult)` (in-game dev commands, admin
     API stop game). `NoResult` is sent to the game server as a tie; a game that isn't
     running is shut down instead.

## Solo games (Tutorial, Practice)

The client sends `CreateGameRequest` with the game type; `GameLifecycleModule` routes Tutorial
and Practice to their managers (everything else is a custom game). For Practice the client first
sends its ready state (`PlayerInfoUpdateRequest`) and only requests the game once that is
acknowledged; `MatchmakingModule.UpdateGroupReadyState` doesn't queue non-queueable game types.
`SoloGame.Start` refuses players in a group of more than one (`BadGroupSizeForQueue@Matchmaking`); the
client already hides both modes from grouped players.

## Creating a custom game

A custom game takes in the creator's whole group: `CustomGame` puts every member in team A, and
`GameLifecycleModule` joins each member's connection to it. `JoinGame` replaces whatever game the
connection was in, so a member who is in a game keeps the game from being created
(`OtherPlayerInGame@Invite`, which the client shows in a popup). Otherwise the lobby would take
them out of their game while their client stays in it: a match not launched yet would be cancelled
with them as the dodger, and in one in progress their chat would go to the custom game. The stock
client offers Custom whatever the members are doing; it only shows a ring for a member in a game.
A member blocked from games keeps it from being created too (doc 05, "Per-player blocks").

## Custom game invites

`GameLifecycleModule` handles both messages. Anyone in a custom game lobby can invite with
`GameInvitationRequest` (client `/invitetogame` or the friend list). The lobby checks:
- the custom game hasn't launched;
- the `InviteRules` checks from doc 06;
- the invitee isn't in a game or a queue;
- the invitee doesn't already have a pending invite to this game (`AleadyInvitedPlayerToGroup@Invite`,
  whose text doesn't mention groups).

It then answers the inviter right away and sends the invitee
`GameInviteConfirmationRequest` (`RequestId` = invite id, `InitialRequestId` = the inviter's
request id), plus a whisper ping when `PingOnGroupRequest` is on.

The client shows a modal Join/Reject popup with no timer and replies with a fire-and-forget
`GameInviteConfirmationResponse`. The lobby takes the invite by id (only for its invitee) and
checks the echoed inviter and initial request ids. The inviter learns about a rejection or a
failed join through system messages. Join goes through `CustomGameManager.JoinGameAsInvitee`:
a player slot if one is free, otherwise a spectator slot. The client then enters character
select on the `GameAssignmentNotification`, but only from the landing page or group screens.

An invite stays pending only while its popup can still be on screen. `CustomGameInvites`
drops it when:
- it is answered;
- its game is deleted (owner left, game empty, or game started);
- the invitee disconnects (a restarted client has no popups);
- the invitee joins any game (loading a match closes popups).

A stale popup clicked after that gets "no longer available", or nothing if the player is in a game.

## Reconnection

`SessionManager.CreateSession` preserves the session token when its caller (the directory
server, asking `GameManager.GetGameWithPlayer`) reports a live game; `Game.ReconnectPlayer` re-attaches the new connection,
`BridgeServerProtocol.StartGameForReconnection` tells the game server the new session id.

## Observations

- The bridge side is the **best-factored** area: connection ↔ game decoupled via events,
  `IGameServerConnection` interface exists, auth is clean. But `Game` itself is a god class
  aggregating team assembly, draft UX, penalty policy, and result persistence.
- `ServerManager`/`GameManager` (instances, but still reached through static forwarders by `Game` and the bridge) and the static `CustomGameManager` use ad-hoc locking
  (`lock(ServerPool)` around a plain `Dictionary`, `ConcurrentDictionary` elsewhere).
- `ReserveForGame` has an acknowledged leak (`// TODO release if game did not start?`).
