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
| `ServerManager` | `LobbyServer2/BridgeServer/ServerManager.cs` | Pool of registered servers, an instance behind `IServerPool`; pick order (random/alphabetical) from config; reserve-for-game; delayed shutdown after game end |
| `GameManager` | `LobbyServer2/BridgeServer/GameManager.cs` | Registry `processCode → Game`, an instance behind `IGameRegistry`; reconnect-server rebinding; Prometheus game gauges; `OnGameUnregistered` (the shutdown service waits on it) |
| `GameFactory` | `LobbyServer2/BridgeServer/GameFactory.cs` | Creates every game, behind `IGameFactory`, and gives it the services it uses (the registries, the notifier, the penalty and priority managers, the DAOs, the reports, the clock): a `PvpGame` on a server it reserves and registers it under, a `CustomGame` for its host, a `SoloGame` on the server the launcher reserved. The managers that start games take the factory; the games do not know who created them |
| `Game` (abstract) | `LobbyServer2/BridgeServer/Game.cs` | What the kinds of games share: the server and its events, the slots (`TeamInfo`) and their ready states, status, game info building and sending, reconnection, starting the ranked draft (`RunDraft`). Its cancellation is its `MatchCancellation`'s and its end its `MatchFinalizer`'s, which it builds in its constructor with the `FinalizationPolicy` its subclass passes. Keeps the sub type snapshot its match was made with (`SubTypeSnapshot`, doc 05, "Sub types"), which its draft's bans setting and its Elo update's config come from |
| `PvpRosterBuilder` | `LobbyServer2/BridgeServer/PvpRosterBuilder.cs` | Makes the slots of a matchmade game (step 2 below): the players, their proxies, the bots. Names a player who is not online, because of whom `PvpGame` cancels the match |
| `CharacterSelection` | `LobbyServer2/BridgeServer/CharacterSelection.cs` | Choosing characters outside the draft in a matchmade or solo game: a player's change (`UpdateCharacterInfo`), asking the players with a duplicate or a placeholder to switch (`CheckDuplicatedAndFill`), and giving a character to those who did not (`CheckIfAllSelected`). `CustomGameSelection` (`LobbyServer/CustomGames/`) has the custom games' rules: the owner chooses for everyone in the game's lobby, and only bots and proxies are switched. Both reach the game through `ICharacterSelectionHost`, whose `SlotLock`, one per game, guards the slots; it is not held while sending or reading the database |
| `MatchFinalizer` | `LobbyServer2/BridgeServer/MatchFinalizer.cs` | The end of a game, one entry point per way it ends (step 5 below): accolades, results, match history, `OnGameFinished`, pardons, reports, termination. Reaches the game through `IFinalizationHost`; the reports (Trust War, stats, and `OnGameReport` and `OnDodge`, which `DiscordManager` listens to) are `GameReports` behind `IGameReports`, a container singleton. Waits on a `TimeProvider` |
| `MatchCancellation` | `LobbyServer2/BridgeServer/MatchCancellation.cs` | The cancellation of a match (`Game.CancelMatch`), once: the players told why and unassigned, the dodger reported to the admins (`FinalizationPolicy.ReportDodges`: PvP only) and penalized, the others' queue priority given back, then the end (`MatchFinalizer.EndCancelled`). A step that fails is logged, and the match still ends. Also the check that the game server and the players are still there, which cancels the match if not (`CheckIfAllParticipantsAreConnected`). Reaches the game through `ICancellationHost` |
| `QueuePriorityCompensation` | `LobbyServer2/BridgeServer/QueuePriorityCompensation.cs` | Gives the players of a match that was cancelled, or ended with no winner, their place in the queue back (`QueuePriorityManager`, doc 05): early in the match only, and not to the dodger or those who have left |
| `DraftController` | `LobbyServer2/BridgeServer/DraftController.cs` | Ranked draft state (`RankedResolutionPhaseData`, deck, current sub-phase) and the phase loop (`RunAsync`): timers, bot picks, auto-lock on timeout. Created per game by `Game.RunDraft` when the sub type has `RankedFreelancerSelection` (`Game.Draft`, null otherwise). Client requests come in through `Hover`/`Ban`/`Select`/`Trade` (called by `DraftModule`), which check the sub-phase and return a `DraftRequestResult`. Reaches its game only through `IDraftHost` (roster, timeouts, bans setting, connectivity check, cancel, snapshot sending incl. the TeamB swap, setting the characters it ends with), which `Game` implements. Sub-phases wait on an injected `TimeProvider`; a lock-in or the match's cancellation token (cancelled in `CancelMatch`) ends the wait early. One lock per draft guards its state: requests run under it as a whole, and the loop takes it for sub-phase setup, resolution, never across an await or while canceling the match. Bans, lock-ins and trades are rejected once their sub-phase has closed |
| `PvpGame` | `LobbyServer2/BridgeServer/PvpGame.cs` | Matchmade game: fill teams, pick map, assign players, launch |
| `CustomGame` | `LobbyServer2/LobbyServer/CustomGames/CustomGame.cs` | Player-created game: owner, team management via `GameInfoUpdateRequest` (the owner's; anyone else gets a failed response), starts when owner launches. Its roster changes under a lock, by swapping in a new list: a join takes a free slot or is refused, and gets an id no one in the roster has. Keeps the Custom sub types from its creation; its draft has bans if the sub type of the name its owner's client sends has them. Reaches its manager through `ICustomGameHost` (whether custom games are enabled, the browser update, its own deletion) |
| `CustomGameManager` | `LobbyServer2/LobbyServer/CustomGames/CustomGameManager.cs` | Registry of the custom games in their lobby (by owner and by process code; a game is unlisted when it starts) + subscriber list for the custom-game browser. A container singleton over the game registry, which it registers its games with; the custom games' `ICustomGameHost`. `Enabled` is switched by the admin queue pause and by `LobbyShutdown` |
| `CustomGameInvites` | `LobbyServer2/LobbyServer/CustomGames/CustomGameInvites.cs` | Pending custom game invites (`CustomGameManager.Invites`), see below |
| `CustomGameModule` | `LobbyServer2/LobbyServer/CustomGames/CustomGameModule.cs` | The player's custom game requests (doc 03, "Lobby modules"): creating (for `GameLifecycleModule`), joining, the owner's settings and teams, invites, the browser |
| `SoloGame` | `LobbyServer2/BridgeServer/SoloGame.cs` | Single-human game launched right away on a `CreateGameRequest` (no queue, no character select). What it is played on (game type, map, sub types, the player) comes from the launcher; no accolades, stats or GG window (`FinalizationPolicy.Solo`) |
| `SoloGameLauncher` | `LobbyServer2/LobbyServer/SoloGames/SoloGameLauncher.cs` | A container singleton that starts the solo games. It reserves a server before the response, so failures go into `CreateGameResponse`. The tutorial is played on `CargoShip_Tutorial1` as Lockwood; the game server's script spawns the NPCs. Practice is played on `VR_Practice` with the selected freelancer; the map's NPC spawners add the bots (they aren't in `TeamInfo`); it is gated by `GameTypePracticeAvailable`, and refuses characters that `CharacterRules.CheckCharacter` rejects (Will Fill, test freelancers, unknown types). Their sub types are in `SoloSubTypes`, not in the catalog |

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

1. `MatchmakingManager.StartGameAsync` → `GameFactory.CreatePvpGame` (reserves a server) →
   `PvpGame.StartGameAsync`, with optional `MatchParameters` (preselected map, no Elo
   update, no queue penalties; doc 05). `MatchmakingManager.StartGame` does the same without waiting, and returns
   the game once it has taken the players in (doc 05). A start flow that throws, this one or a custom game's
   (`Game.RunStartFlow`), is logged and cancels the match, as a solo game's does;
   otherwise its players would stay in character select until they left.
2. `PvpRosterBuilder`: converts `MatchPlayerData` into `LobbyServerPlayerInfo`s, adds bots where
   configured, validates connectivity. Each player plays `SelectedCharacters[0]` and each
   of their proxies `SelectedCharacters[i+1]` when that is a playable character
   (`CharacterRules.IsPlayable`); otherwise the account's last character, and for a proxy
   its last remote character in that slot or a picked one. The queue's list is the account's characters at match time
   (`AccountComponent.GetLastCharacters`), padded with `PendingWillFill`, which is why
   placeholders do not count. `CharacterSelection.CheckDuplicatedAndFill` resolves duplicate/unavailable
   characters (forced randoms); optional ranked draft (`Game.RunDraft` → `DraftController.RunAsync` — a
   multi-sub-phase async state machine with timers, trades, bans). The phase order comes from
   `DraftController.GetDraftPhases`: a double pick whose two slots belong to one account (proxies) is split
   into two single picks, and there is no trade phase under `ControlAllBots`. The draft's slots
   (`IDraftHost.Roster`) are team A's, then team B's, without spectators, read once when it starts;
   the phase table gives turns by position (team A at 0–3, team B at 4–7), and the draft finds a
   slot by its `PlayerId` everywhere else. A PvP roster is in that order already; a custom game's
   lists its humans first (team A, team B, spectators, as the client sends them;
   `CustomGame.CreateTeamInfo`), then its bots and proxies. The phase table assumes 4v4: the client
   fixes both teams at 4 for a draft sub type (hc `UIGameSettingsPanel`), and the lobby does not
   check it (doc 12, B9).
3. `BuildGameInfo` + `AssignServer`: subscribes `Game` methods to the server connection's
   events. `SendGameAssignmentNotification` to clients; when all load,
   `BridgeServerProtocol.LaunchGame` sends `LaunchGameRequest` with team/session info.
4. During play: status notifications (`OnStatusUpdate` → `SetGameStatus`; the server's
   `Started` sets `MatchStarted`), metrics, player disconnect notifications (leave penalties
   via `QueuePenaltyManager` — see doc 05, queue-priority grants to innocents when a match is
   cancelled).
5. End: the game's `MatchFinalizer`, one entry point for each way a game ends: the game
   server reports the end or is lost (`End`), the match is cancelled (`EndCancelled`, the
   last step of `MatchCancellation`), the lobby shuts down (`StopForShutdown`, from
   `IGameRegistry.StopAllGames`). What differs between kinds of games is the
   `FinalizationPolicy` each `Game` subclass passes to `Game`'s constructor: a PvP game
   processes accolades, sends its stats and holds the results for the GG window; a custom
   game sends its results at once; a solo game does none of these. `Game` builds the
   finalizer from the services the factory gave it; a
   test's game can give it its own (`Game.Finalizer`).
   - `ServerGameSummaryNotification` → `Game.OnGameEnded` → `End(summary)`, on the bridge
     receive loop. A tie or no result first gives the players who were not to blame their
     queue priority back. Accolades/badges are processed, then the results
     (`MatchResultsNotification`) are started on a timer: they go out when the GG window
     (`ServerGGTime`) ends, counted from the summary, however long what follows takes (the
     client gives up on them 15 s after its GG-pack timer). Then it persists match history (an
     unrated game, `SkipEloUpdate`, as a sub type of its own, doc 07; a summary with no result
     is not saved), raises `Game.OnGameFinished` (the Elo update is its first handler, below),
     sets `Stopped`, and pardons
     leavers when there's no result, they came back, or the match was won right after they
     left (`QueuePenaltyManager.OnGameEnded`). The history save and the Elo update stay on
     the receive loop, so that the `Stopped` status the game server sends right after the
     summary cannot overtake them (doc 12, B5). Each of these steps that fails is logged and
     the end goes on. Then the reports start (Trust War contributions, stats, Discord game
     log), off the bridge receive loop; nothing waits for them, so a slow or failing one does
     not hold up the end. After the results and `ServerShutdownTime`, clients get `Stopped`
     (unassigned) and the game terminates, even if sending them that fails;
     `ServerManager.DisconnectServer` shuts the server down after configured delays, on
     the injected clock. With no
     summary (the server is lost) the game ends as a tie at once: no accolades, results,
     history or reports.
   - `Game.OnGameFinished` is raised after the summary is set, before the status becomes
     `Stopped`; each handler is called on its own (`Extensions.InvokeEach`), so
     a throwing one is logged and the other handlers and the rest of the end still run.
     `MatchmakingManager` subscribes to every game it starts, as soon as it has created it, so
     its Elo update runs before the other handlers, which see the new Elo (queue → `Elo`, with
     the matchmaking config of the game's sub type snapshot; nothing for a game with no summary
     or with `SkipEloUpdate`). `MatchEventManager` subscribes to the games of its events (doc
     05, "Match events"). It is raised
     once for every end of a game: at the reported end, and with no summary by a cancelled
     match (`IsCancelled`) and by the lobby shutting down (before the status becomes
     `Stopped`). A custom game that ends in its lobby (`Assembling`) does not raise it, whether
     it is closed, fails to start or the lobby shuts down: its players were only gathering for
     it (`Game.HasBegun`). Neither does `StartCustomGame` terminating the gathering game it
     then launches.
   - At shutdown, a game still running ends with no result: its leavers are pardoned, and its
     players get `Stopped` and are unassigned before it terminates. A cancelled match is
     terminated after the event; the rest of a cancellation is `MatchCancellation`'s.
   - If the game server disconnects and doesn't come back within `ServerReconnectionTimeout`,
     `OnServerDisconnect` ends the game with no summary: recorded as a tie, but
     `HasResult` is false. A game being set up (freelancer selection to launch) is cancelled
     instead, and a cancelled one is left alone: cancelling shuts its server down.
   - Admins end games through `Game.AdminEndGame(GameResult)` (in-game dev commands, admin
     API stop game). `NoResult` is sent to the game server as a tie; a game that isn't
     running is shut down instead.

## Solo games (Tutorial, Practice)

The client sends `CreateGameRequest` with the game type; `GameLifecycleModule` routes Tutorial
and Practice to `SoloGameLauncher` (everything else is a custom game, which `CustomGameModule`
creates). For Practice the client first
sends its ready state (`PlayerInfoUpdateRequest`) and only requests the game once that is
acknowledged; `MatchmakingModule.UpdateGroupReadyState` doesn't queue non-queueable game types.
The launcher refuses players in a group of more than one (`BadGroupSizeForQueue@Matchmaking`); the
client already hides both modes from grouped players.

A solo game ends when its player leaves, and cannot be rejoined; the same holds for any game with
one human, such as Coop against bots. The lobby does nothing itself: the game server ends a game
with no human connected (`ServerGameManager.CheckDisconnected`), with a `NoResult` summary, so
nothing is saved. That is at once when the player leaves the game (the lobby has the game server
disconnect them), and 30 s after a dropped connection (`GameServerClientReconnectTimeout`). A
player who comes back within those 30 s is offered a rejoin, but coming back has the lobby
disconnect them first ("Reconnection"), which ends the game.

## Creating a custom game

A custom game takes in the creator's whole group: `CustomGame` puts every member in team A, and
`CustomGameModule` joins each member's connection to it. The module reads the members once, so the
ones it checks below are the ones on the team and in the game; a player who joins the group
meanwhile is in neither. `JoinGame` replaces whatever game the
connection was in, so a member who is in a game keeps the game from being created
(`OtherPlayerInGame@Invite`, which the client shows in a popup). Otherwise the lobby would take
them out of their game while their client stays in it: a match not launched yet would be cancelled
with them as the dodger, and in one in progress their chat would go to the custom game. The stock
client offers Custom whatever the members are doing; it only shows a ring for a member in a game.
A member blocked from games keeps it from being created too (doc 05, "Per-player blocks").

## Leaving a custom game

A player leaves with `LeaveGameRequest` (`CustomGame.DisconnectPlayer`) or when their connection
closes (`OnPlayerDisconnectedFromLobby`). What `CustomGame.OnPlayerLeft` does depends on how far the
game has got:
- In its lobby (`Assembling`): the player is taken out of the roster, and the others get the new
  game info. The owner leaving disperses the game: everyone else is unassigned with `OwnerLeft`,
  and the game is unlisted and terminated.
- Started, before launch (`FreelancerSelecting` to `Launching`): nobody can rejoin a game that has
  not launched, and the draft and the start flow go by the roster it started with, so a player who
  leaves cancels the match, as in PvP, the owner included (`CancelMatch`: a "PlayerDisconnected"
  message and an unassignment to everyone still in it, `OnGameFinished`, the game server shut
  down; no penalty and no dodge log). The game was unlisted when it started, so everyone is back
  in the main lobby. A spectator who leaves is taken out of the roster instead, so that the game
  server does not wait for them at launch, and the game goes on.
- Launched: the lobby leaves it to the game server, which has a bot take over a player's
  characters. Nobody can rejoin a launched custom game (doc 12, B9).

## Custom game invites

`CustomGameModule` handles both messages. Anyone in a custom game lobby can invite with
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

## Spectators

Only custom games have spectators: slots in `Team.Spectator`, taken by joining as a spectator,
or as an invitee when the teams are full. The game server gets them in `LaunchGameRequest` as
it gets players: each has a player state, and loading waits for them to connect (one who never
does hits a null connection at the load timeout, hc `ServerGameManager`). Nobody can join a
running game as an observer: `JoinGameAsObserverRequest` is not in the lobby's bridge message
table, and the game server answers it with a failure.

Already leaving spectators out: the connectivity checks before launch
(`CheckIfPlayersAreConnected`), `GetHumanPlayerInfos` (Trust War, the everyone-left pardon), the
Discord game report, Elo (it reads `MatchPlayerData`, which spectators don't have), match history
and accolades (the game server's summary has entries for characters only) and queue priority
(queue entry times), the draft (`IDraftHost.Roster`), and leaving a started custom game: one who
leaves before launch is taken out of the roster and the game goes on ("Leaving a custom game").
The client handles spectators in PvP character select and in the ranked draft screen (it shows
them team A's side), and the game server does not replace a spectator who leaves with a bot. Not
leaving them out, in custom games: rejoining (doc 12, B9).

PvP games have no spectators, and the PvP code assumes so. A PvP game with spectators (say
tournament casters, passed in `MatchParameters`) needs each of these changed:
- Assignment: `PvpGame.StartGameAsync` sends `GameAssignmentNotification` to `Players`
  (`MatchPlayerData`) only, while `GetClients().JoinGame` joins every connection in the roster, so
  a spectator would be in the game for the lobby and not for their client.
- Leaving before launch: `PvpGame.OnPlayerLeft` cancels the match for anyone, with the leaver as
  the dodger, penalized (the draft penalty in a draft) and logged to Discord, unless the match
  skips queue penalties (`MatchParameters.SkipQueuePenalties`, a match event's). A spectator who has
  gone must also be out of the roster at launch, as `CustomGame` does.
- Leaving a running match: the game server reports a spectator's disconnect as it does a
  player's, and `Game.OnPlayerDisconnect` marks them replaced with bots and penalizes them
  (`IssueQueuePenalties` does not look at the team), again unless the match skips queue
  penalties. Spectators who left also count towards the
  collapse threshold (doc 05), after which leavers are not penalized.
- Rejoining: `ReconnectPlayer` requires `MatchPlayerData`, as for custom games.
- Character selection: `CheckIfAllSelected` and the wait for duplicates go through every account
  in the roster (`GetPlayers`). A spectator who is not ready holds the wait, and one with a
  character that is not playable gets a random one and "forced change" messages; spectators
  have to be created ready.
- `MatchEventManager.StartMatch` refuses team players who are in a game (doc 05, "Match events"),
  and would have to refuse spectators too: joining moves a connection out of its current game
  (see "Creating a custom game").

`BuildGameInfo` counts spectators in `ActiveHumanPlayers` (cosmetic).

## Reconnection

`SessionManager.CreateSession` preserves the session token when its caller (the directory
server, asking `IGameRegistry.GetGameWithPlayer`) reports a live game: one launched and not stopped,
whose server is connected, of any kind. Coming back, the client asks for its previous game
(`PreviousGameInfoRequest`); if the player has not been replaced with a bot yet, the lobby first
has the game server disconnect them. On `RejoinGameRequest`, `Game.ReconnectPlayer` re-attaches the new connection,
`BridgeServerProtocol.StartGameForReconnection` tells the game server the new session id. Only a
PvP game's players can rejoin: `ReconnectPlayer` needs their `MatchPlayerData` (a defect for
custom games, doc 12, B9). A game with one human cannot be rejoined by design: the disconnect on
coming back leaves no human connected, and the game server ends the game ("Solo games").

## Observations

- The bridge side is the **best-factored** area: connection ↔ game decoupled via events,
  `IGameServerConnection` interface exists, auth is clean. But `Game` itself is a god class
  aggregating team assembly, character selection and penalty policy; the draft and the end of
  the game are components of their own (`DraftController`, `MatchFinalizer`).
- `ServerManager`/`GameManager` and `CustomGameManager` use ad-hoc locking
  (`lock (_serverPool)` around a plain `Dictionary`, `ConcurrentDictionary` elsewhere; `CustomGameManager` locks its
  game dictionaries and, separately, the browser's subscribers, and terminates a deleted game under the first).
- `ReserveForGame` has an acknowledged leak (`// TODO release if game did not start?`).
