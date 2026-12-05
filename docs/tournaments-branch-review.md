# Review of the `tournaments` branch

Handoff notes for an agent picking up the fixes. First written 2026-11-13; last checked against the branch on 2026-11-30.

## Scope and status of this review

- Branch `tournaments` at `cce4d76`, 9 commits on `master` at `140ab80`. 53 files changed, +5,179 / -30 lines.
- The branch's features are to be merged into `master` one part at a time, fixing the findings on the way; see "Merging into master".
- The plumbing the branch needs in shared files is on `master`: `MatchParameters` (`SkipEloUpdate`, `PreselectedMap`), `Game.OnGameFinished`, the characters a match is started with, `ISessionRegistry.OnSessionStarted`, `ApiServer.ConfigureAuth`, `LobbyServerUtils.ExtractUsername`, `MatchmakingQueue.FindAsymmetricDescriptor`, and the per-player blocks (`GameTypeAvailabilityManager` in `LobbyServer2/LobbyServer/GameMode`, with the module checks).
- The branch's managers are static classes that receive their dependencies through `Initialize(...)`, called from `CentralServer`. The admin endpoints are in `TournamentAdminController`.
- Every finding below was checked against `cce4d76` on 2026-11-30 by reading the code. Nothing was built or run for that check.
- Line numbers are omitted on purpose. Findings name the file and function; grep for the function.
- Fixed findings are removed, and their IDs are not reused: D2, D11, L6, L11, and the blocks race that was the first half of L7. `docs/knowledge-base/12-design-assessment.md` refers to D2 and L7.
- Other branches: `tournaments-pre-rebase` (the original 44-commit history), `tournaments-pre-master-rebase` (the branch on `refactor-6`, before its rebase onto `master`), `tournaments-bak` (not looked at).

### How to reproduce the view

```bash
git diff --stat master...tournaments
git diff master...tournaments -- LobbyServer2/LobbyServer/Event
git show tournaments:LobbyServer2/LobbyServer/Event/MatchEventManager.cs
git log --oneline master..tournaments
```

### Confidence labels used below

- **Confirmed**: the failing path was traced through the code on the branch.
- **Likely**: the code reads as broken, but one link in the chain was not traced.
- **Unverified**: a suspicion that needs a build, a test run or a live check.

## What the branch adds

| Area | Main files | Summary |
|---|---|---|
| Match events | `LobbyServer2/LobbyServer/Event/MatchEvent.cs`, `MatchEventManager.cs` | Two fixed teams. States: Pending → Active → Starting → InProgress → Completed / Cancelled. Multi-match, forced groups, captains and characters, preselected map, Elo skipped. Activation blocks every event player with `Games \| GroupManagement` through master's `GameTypeAvailabilityManager`. |
| Per-player blocks (admin) | `TournamentAdminController` (`GameTypeBlocks` endpoints), `evos.admin/src/components/controls/GameTypeBlocks.tsx` | List, add and remove a player's blocks from the admin API and the profile page. The blocks and their enforcement are on `master`. |
| Service API | `LobbyServer2/ApiServer/ServiceApiServer.cs`, `ServiceController.cs`, `ServiceApiAuthMiddleware.cs`, `ServiceTokenController.cs` | New API on port 3003 for external tournament software. OpenAPI + Scalar docs. Admin-issued, revocable, self-renewing JWT service tokens. |
| Service tokens | `EvoS.Framework/Auth/EvosAuth.cs`, `EvoS.Framework/DataAccess/Daos/ServiceTokenDao.cs` + Mongo/Mock DAOs | Per-token secret combined with `ServiceApiKey`, HS512. |
| `Confirm` bot | `LobbyServer2/LobbyServer/Chat/ConfirmationPromptManager.cs`, `ConfirmationPromptDao` + Mongo/Mock DAOs | Persisted yes/no prompts delivered as whispers, webhook on answer, re-shown on login. |
| `Tournament` bot | `LobbyServer2/LobbyServer/Chat/TournamentRegistrationManager.cs`, `TournamentRegistrationSession.cs`, `TournamentManager.cs` | Captain builds a roster from their friends list by whisper; confirmed roster goes out by webhook. |
| `Maps` bot | `LobbyServer2/LobbyServer/Chat/MapPickBanSession.cs` | Existing pick/ban now has a session registry, abort, and a result webhook. |
| Tournament record | `MiscDao.TournamentEntry` | A single "active tournament" entry under key `ActiveTournament`. |
| Lobby changes | `LobbyServerProtocol.cs`, `IClientConnection.cs`, `StoreModule.cs`, `GameLifecycleModule.cs`, `GameModeManager.cs`, `LoginManager.cs` | `OnLobbyReady` / `SetLobbyReady` (L4); `HandlePreviousGameInfoRequest` answers empty when the connection already has a game (D9); `GameType.Solo` (L9); `tournament` is a banned username (S5). |
| Startup | `CentralServer.cs`, `LobbyServices.cs` | `Initialize` for the three managers, the service API server, the two new DAOs in the container. |
| Admin API | `LobbyServer2/ApiServer/TournamentAdminController.cs`, `AdminApiServer.cs` | Endpoints for events, prompts, pick/ban sessions, blocks, tournament, service tokens. |
| Admin UI | `evos.admin/src/components/pages/DebugPage.tsx`, `ServiceTokensPage.tsx`, `controls/GameTypeBlocks.tsx`, `PlayerPicker.tsx`, `CharacterPicker.tsx`, `lib/Evos.ts` | Service tokens page, expanded debug page, block controls on the profile page. TypeScript 4.9 → 5.9. |
| Tests | `Tests/MatchEventManagerTest.cs`, `Tests/DataAccess/ConfirmationPromptMongoDaoTest.cs`, `Tests/ServiceApiAuthMiddlewareTest.cs` | `StartMatch` refusing while a player is in a game (3 tests), the prompt DAO (3), two auth-middleware cases. The new static fields are allowlisted in `StaticStateRatchetTest`. |

New config: `ServiceApiKey`, `ServiceApiPort` (3003), `ServiceTokenLifetimeDays` (365) in `EvosConfiguration`; `ConfirmationPromptNextDelay` (5 s) in `LobbyConfiguration`. An empty `ServiceApiKey` disables the service API (`ApiServer.Init` returns null).

## Merging into master

The branch's features move to `master` one part at a time, each completed and fixed on the way. The table above lists code areas; the parts below are features. Each part is a vertical slice: its manager, data access, admin endpoints, admin UI page, service API endpoints, tests and docs. Parts are numbered P1–P8 so that they do not clash with finding IDs.

Already on `master`: the per-player blocks and their enforcement, `MatchParameters` (`SkipEloUpdate`, `PreselectedMap`), `Game.OnGameFinished`, the characters a match starts with, `MatchmakingQueue.FindAsymmetricDescriptor`, the chat bot plumbing (`ChatManager.RegisterWhisperHandler`, `SendSystemWhisper`, `BotHandlePrefix`), and the `Maps` bot with an admin start endpoint (`AdminController`).

### The parts

**P1. Admin controls for blocks.** The `GameTypeBlocks` endpoints (list, add, remove) and the control on the profile page.

- Depends on: nothing.
- Fix on the way:
  - L9 `Solo`. It came in `da2de44` ("Fix GameTypeAvailabilities") with the block-driven queue-status updates. `master` already sends those updates without it, so check whether the client needs it; if it does, that is a bug on `master` today.
  - Replacing a block. The source is a free-text field, and `Block` silently replaces the block the player already has from that source. Admins may edit any block, event blocks included, in case something goes wrong. The control must make it clear that an existing block is being changed: a separate edit flow for a listed block, or at least a confirmation prompt. The list does not reload on its own and can be stale, so the add endpoint should also refuse a source the player already has unless the request says it replaces that block.
  - Lifting a block that is already gone. The endpoint answers 200, and `Unblock` logs an error. Tell the admin instead (e.g. 404 with a message the control shows), and do not log an error. Once admins can lift event blocks, the event's own cleanup (`MatchEventManager.RemoveEventPlayers`) will also find a missing block in normal use.
- On its own: before an event, admins can block a player from games or group management, with a reason, so that the player does not start or join something by mistake. It is not a moderation tool. Blocks stay in memory only (L2).

**P2. Lobby-ready signal.** `IClientConnection.OnLobbyReady` / `SetLobbyReady` and the gate in `RefreshGroup`.

- Depends on: nothing, but it changes group updates for every player.
- Fix on the way: L4. Find a real "client finished logging in" signal in `../hc` to replace `PricesRequest`, and find out what the gate protects against.
- On its own: nothing visible. P3 and P6 need it.

**P3. Match events.** The core, in three steps.

- **P3a. Events run from the admin panel:** `MatchEvent`, `MatchEventManager`, the admin event endpoints, an Events page, `PlayerPicker` and `CharacterPicker`.
  - Depends on: P2 (regrouping a player after login).
  - Fix on the way: D1 (state machine), D3 to D6, D8, D10, L1, L5, L10 (dedicated sub types), the L8 UI bugs, tests for the state machine.
  - Decide: design questions 1 and 4.
  - On its own: admins can run matches between fixed teams by hand.
- **P3b. Automatic reconnect into a running event game (D9):** depends on P3a. It includes the guard in `GameLifecycleModule.HandlePreviousGameInfoRequest`, which came in `528bdc2` ("Tweak reconnection to an event match"). First check whether the normal reconnect already works for event games; if it does, P3b is optional.
- **P3c. Events in the service API:** the event endpoints and the result webhook. Depends on P3a, P4 and P5. Also covers webhooks for admin-created events and a result for a crashed game (D8).

**P4. Service API foundation.** Service tokens (`ServiceTokenDao` + Mongo/Mock, `EvosAuth`, admin create/list/revoke, renew, `ServiceTokensPage`), `ServiceApiServer` with its auth middleware and OpenAPI/Scalar docs, and the read-only endpoints (lobby status, player lookups).

- Depends on: nothing.
- Fix on the way: S3 (scopes, renewal resetting the lifetime), S4, S6, L7.
- On its own: external tools get read access with revocable tokens. Inert unless `ServiceApiKey` is set.

**P5. Webhook delivery.** New code; the branch has none. One shared sender: allow-list, https only, short timeout, retries on errors and non-2xx, signed payloads, host-only logging.

- Depends on: P4 if payloads are signed with a per-token key. Its only users are service API features anyway.
- Fix on the way: S1, S2.

**P6. Confirmation prompts (`Confirm` bot).**

- **P6a. Admin only:** `ConfirmationPromptDao` + Mongo/Mock, `ConfirmationPromptManager`, the admin endpoints, an admin page. Depends on P2.
- **P6b. In the service API:** the create/get/cancel endpoints and the answer webhook. Depends on P6a, P4 and P5.
- Fix on the way: S5, prompts never expiring, the response type (L9).
- On its own: ask a player a yes/no question and read the answer.

**P7. Map pick/ban sessions (`Maps` bot).**

- **P7a.** The session registry, listing, abort, and a timeout (L3). This improves the bot already on `master` and depends on nothing.
- **P7b. In the service API:** the endpoints and the result webhook. Depends on P7a, P4 and P5.
- Fix on the way: the session id missing from the payload, and the result being gone once the session ends (S2).

**P8. Tournament registration (`Tournament` bot).** `MiscDao.TournamentEntry`, `TournamentManager`, the registration bot, `tournament` as a banned username, the admin and service endpoints.

- Depends on: P4 and P5, because the webhook is the only place a registration goes (D7). Teammate consent could use P6.
- Fix on the way: D7, the unused cancellation and status webhooks, no way to clear the active tournament, the snapshot and "friends" items in L9, duplicate registrations.
- Decide first: whether the lobby stores registrations itself, so that P8 works without external software. That decides whether it needs P4 and P5 at all.

### Dependencies

```
master ─┬─ P1  admin controls for blocks
        ├─ P7a pick/ban registry, timeout ─────────────────┐
        ├─ P2  lobby-ready ─┬─ P6a prompts ────────────────┼──┐
        │                   └─ P3a events ─┬─ P3b          │  │
        └─ P4  service API ── P5 webhooks ─┐ │             │  │
                                           ├─ P3c (P3a) ───┘  │
                                           ├─ P7b (P7a) ──────┘
                                           ├─ P6b (P6a)
                                           └─ P8  (soft: P6)
```

The left half (P1, P2, P3a, P6a, P7a) works from the admin panel alone. The right half is the integration with external tournament software.

### Order

P1 → P2 → P3a → P4 → P5 → P3c → P6 → P7b → P8. P7a can land at any point, and P3b when it is needed.

P3a comes early because it holds the main feature and most of the defects. P4 and P5 come before the first service API feature. P8 is last because it depends most on external software and has the most open design. If driving the lobby from external software is the near-term goal, P4 and P5 move to the front; the rest of the order stays.

### Rules for every part

- **Complete when it lands:** its findings fixed, tests, a knowledge-base entry, and anything left open recorded in B9 (`docs/knowledge-base/12-design-assessment.md`).
- **Inert unless configured or used**, as decision 8 in doc 12 requires.
- **New managers are instance classes in the container**, not static classes with `Initialize`, so `StaticStateRatchetTest` gets no new allowlist entries.
- **Untangle the shared code while splitting:**
  - `ServiceController` borrows `TournamentAdminController`'s event models and `ParseEventTeam`.
  - The prompt endpoints reuse the pick/ban response type.
  - `ServiceApiServer` maps every route in one method; each feature registers its own.
  - `DebugPage.tsx` holds events, prompts, pick/ban and the tournament in one page; each part brings its own page and its own functions in `Evos.ts`.
  - `MatchEventManager.EnforceCharacter` reads the database through `DB.Get()`.
- **The TypeScript 4.9 → 5.9 upgrade (L8)** is needed by no feature. Land it alone with a clean `npm install` check, or drop it.
- **After each part lands**, rebase `tournaments` onto `master` with `--onto` and drop what merged, so that the branch shrinks to what is left.

## Definite bugs

### D1. Event operations have no state checks (Confirmed)

File: `MatchEventManager.cs`. `ActivateEvent`, `StartMatch`, `CompleteEvent`, `CancelEvent` run in any state. Only the admin UI hides the buttons; the service API does not.

Consequences:

- Completing or cancelling an already finished event calls `RemoveEventPlayers` again. That removes each player's `PlayerToEvent` entry and their `"MatchEvent"` block, even when the player is now in a newer event. The block source `QueueBlockSource` is the same constant for every event, and `PlayerToEvent.TryRemove(accountId, out _)` does not check which event owns the entry.
- A repeated `CompleteEvent` fires the completion webhook again (`InvokeMatchResultCallback(matchEvent, null)`).
- `StartMatch` refuses while any event player is in a game (D5), which covers a running match. It does not cover a second call made while the first is still `Starting`, before the game takes the players in, and two concurrent calls can both pass the check.
- `StartMatch` on a Pending, Completed or Cancelled event starts a game with no blocks in place.
- `ActivateEvent` on a finished event re-blocks players who are no longer mapped to it; nothing lifts those blocks except another cancel.

Suggested fix:

- Make the transitions explicit and guarded under one lock per event: Activate only from Pending; Start only from Active; Complete from Active (decide about InProgress); Cancel from any non-terminal state.
- Return a result from each method so the controllers can answer 409 on an illegal transition. `TournamentAdminController` and `ServiceController` answer 200 for activate, complete and cancel; `/start` answers 409 only when a player is in a game.
- In `RemoveEventPlayers`, remove the mapping only if it points at this event (`TryRemove(KeyValuePair)`), and use a per-event block source such as `MatchEvent:{eventId}`.

### D3. `CancelEvent` does not stop the match (Confirmed)

The service API description says cancel "stops any in-progress match". The code only unsubscribes `OnGameEnded` and nulls `CurrentGame`; the game keeps running. Either terminate the game or correct the description in `ServiceApiServer.cs`.

Related: `CompleteEvent` while InProgress leaves `CurrentGame` set and the `OnGameFinished` handler subscribed.

### D4. `StartMatch` reports no failure (Confirmed)

`MatchEventManager.StartMatch` returns `Task` with no result. When there is no free server (`IGameRegistry.CreatePvpGame` returns null), a player is offline (`Game.FillTeam` → `CancelMatch` → false), or the match is cancelled in the draft, the event reverts to Active with only a log line and the HTTP call answers 200. Only a player already in a game gets a 409 (D5).

The call also awaits `PvpGame.StartGameAsync`, which runs through the freelancer-select and loadout-select phases. The event stays `Starting` for that whole time and the HTTP request blocks. The service API description understates it as "several seconds".

Suggested fix: return a success/failure reason and map it to a non-200 status. Consider answering once the game is created and letting callers poll state. Subscribing to `Game.OnGameFinished` that early is safe: it is raised once for every end of a PvP game, with no summary for a match cancelled in the draft or for the lobby shutting down, and `MatchEventManager.OnGameEnded` then reverts the event to Active.

### D5. `StartMatch` finds its game by lookup (Confirmed by reading; not run)

After `StartGameAsync` returns, `StartMatch` looks the game up with `IGameRegistry.GetGameWithPlayer` for each event player in turn and takes the first hit. Have `StartGameAsync` return the created game instead. Concurrent starts: D1.

Keep the in-game check when changing this. A block leaves a player in a game they are already in, by design (knowledge-base doc 05, "Per-player blocks"), so `StartMatch` refuses while any event player is in a game (online: their connection's game, the draft included; offline: a launched game that lists them). It throws `InvalidOperationException` with their handles before the state changes, and both `/start` endpoints answer 409 with it. Covered by `MatchEventManagerTest`. A queued group needs nothing from the branch: on `master`, a `Games` block takes it out of the queue.

### D6. The preselected map is not validated (Confirmed)

`PvpGame.StartGameAsync` logs a warning when `PreselectedMap` is not in the sub-type pool and then uses it anyway; its comment says the caller validates, and neither caller does. Any string from the `/start` body reaches the game server. Validate in both `StartEventMatch` handlers (at least against `Maps.GetMapName`, ideally against the sub-type pool) and return 400.

### D7. Registration tells the captain "You are registered" unconditionally (Confirmed)

`TournamentRegistrationSession.Confirm` calls `TournamentManager.NotifyRegistration` (fire-and-forget) and then whispers success. If the webhook fails, the external service rejects the roster, or `RegistrationWebhookUrl` is null, the registration is lost; nothing can read it back. A tournament created through the admin panel has no webhook URL: `TournamentAdminController.SetTournament` only preserves existing URLs.

Suggested fix: await the webhook and report the outcome. Refuse to open registration, or warn in the admin UI, when no webhook URL is configured.

### D8. Abrupt game end produces no result callback (Confirmed)

`MatchEventManager.OnGameEnded` adds to `MatchHistory` and fires the webhook only when `game.GameSummary != null`. A crashed game silently reverts the event to Active. Fire a callback with a null or "aborted" result so the external service knows.

Also fix the typo in `CancelEvent`: "event nas been canceled".

### D9. Reconnect into an event game is not implemented (Confirmed)

The class doc on `MatchEventManager` says InProgress players "are AUTOMATICALLY re-joined to their team group and reconnected to the running game". The reconnect block in `OnEventPlayerReconnected` is commented out with "TODO doesn't work - client gets stuck in reconnecting". Only the group re-join happens.

Context that may help: `GameLifecycleModule.HandlePreviousGameInfoRequest` on this branch returns an empty response when `CurrentGame != null`. The memory notes for this repo also describe a stale UNet owner netId problem after aborted reconnects; read those before touching reconnect logic.

### D10. No group is formed if the whole team was offline at activation (Confirmed)

`FormTeamGroup` returns early when no team member is online, leaving `TeamAGroupId` / `TeamBGroupId` at -1. `OnEventPlayerReconnected` only joins a group when `groupExists`. Players who log in later stay solo until `StartMatch` calls `FormTeamGroup` again. Call `FormTeamGroup` from the reconnect handler when the group does not exist.

## Likely bugs and robustness

### L1. Event input validation (Confirmed gaps)

`TournamentAdminController.ParseEventTeam` (shared with the service API) and both `CreateEvent` handlers:

- `Enum.TryParse` accepts numeric strings and meta values for characters and game type (`"999"`, `None`, `PunchingDummy`, `TestFreelancer1`). Use `Enum.IsDefined` plus a deny-list; the admin UI's `CharacterPicker.META_VALUES` has such a list.
- No check for the same player twice in a team or on both teams. The conflict check in `MatchEventManager.CreateEvent` only looks at players already in other events.
- No check for empty teams, or for team size against the sub-type.
- `FormTeamGroup` ignores a failed `JoinGroup` when the team is larger than `LobbyConfiguration.GetMaxGroupSize()`.

Note that `MatchPlayerData.NumControlledCharacters` is `SelectedCharacters.Count`, so the number of characters supplied per player drives the asymmetric sub-type selection in `AssignAsymmetricSubTypes`.

### L2. Events and blocks are in memory only (Confirmed)

`Events`, `PlayerToEvent` and the `OnMatchResult` webhook closures are static dictionaries in `MatchEventManager`, and master's `GameTypeAvailabilityManager` keeps its blocks in memory too. A lobby restart loses events, match history, webhook callbacks and admin-created blocks. `Events` is never pruned, so `ListEvents` grows without bound.

Decided: in memory is acceptable for now. Persisting events, and with them blocks, is a feature for later. Pruning `Events` is still needed.

### L3. Map pick/ban sessions never time out (Confirmed)

`MapPickBanSession.Start` throws when either captain has an active session. An abandoned session blocks both captains until an admin or the service aborts it. Add a timeout, or abort on captain disconnect.

### L4. Lobby-ready is fragile (Confirmed mechanism, Unverified impact)

`LobbyServerProtocol.RefreshGroup` is a no-op until `SetLobbyReady`. The only caller is `StoreModule`'s `PricesRequest` handler, marked `// TODO HACK`. In the client (`../hc/Assembly-CSharp/CommerceClient.cs`, `HandleLobbyStatusNotification`), `PricesRequest` is sent after each `LobbyStatusNotification` only when `ClientAccessLevel > Locked`. A client that never sends it gets no group updates, no prompts and no event regrouping. This affects all players, not only event participants. Find a more reliable ready signal, or add a fallback.

Whatever replaces this gate must still come after the login. `ISessionRegistry.OnSessionStarted` is raised inside `OnPlayerConnect`, before `LoginModule` sends `RegisterGameClientResponse` and `LobbyServerReadyNotification`, so whatever a listener sends then reaches a client that has not finished logging in. `MatchEventManager` and `ConfirmationPromptManager` rightly wait for `OnLobbyReady` before sending (`TournamentRegistrationManager` only registers a whisper handler).

### L5. `EnforceCharacter` only notifies the client (Confirmed)

It sends `ForcedCharacterChangeFromServerNotification` and does not update the account's `LastCharacter`. Secondary characters are not enforced (TODO in code). The game itself does use the event's characters, through `Game.FillTeam` → `LobbyServerPlayerInfo.Of(account, characterType)` and the `AddBot` override.

### L7. Token renewal is not atomic (Likely)

`ServiceTokenController.Renew` saves the new token and then revokes the old one in two separate writes. The API description says "atomically". A failure between the two leaves both tokens active.

### L8. Admin UI

- `DebugPage.tsx` `GAME_TYPES` offers `Casual`, which is not in `GameModeManager.GetGameTypeAvailabilities()` and gets a 400.
- `handleStart` sets the row to `Starting` only after the long start call returns, so the displayed state is stale until the next 10 s poll.
- `typescript ^5.9.3` with `react-scripts ^5.0.1` (peer range `^3.2.1 || ^4`) will probably break a clean `npm install` without `--legacy-peer-deps`. **Unverified**: not run.

### L9. Other small items

- `GameModeManager` adds `GameType.Solo` with `IsActive = false` and one sub-type with empty `GameMapConfigs`. The reason is not evident from the diff; ask the author before changing it.
- `TournamentAdminController.CreateConfirmationPrompt` returns `MapPickBanStartResponse`; `ServiceApiServer` declares `Produces<ServiceController.StartMapPickBanResponse>` for the confirmation endpoint. Cosmetic, but it shows in the OpenAPI spec.
- `TournamentRegistrationSession` uses the tournament snapshot taken at session start, including its webhook URL.
- `FriendManager.GetFriendList` with `LobbyConfiguration.AllOnlineAreFriends = true` (the default) means "friends" in the registration bot is everyone online.

### L10. Event matches count for Elo confidence (Confirmed)

`SkipEloUpdate` skips the Elo update, the confidence update included, but the match is recorded in the match history like any other, as the sub type `TournamentAdminController.ResolveGameSubType` takes from the queue's (the first by default). `Elo.UpdateConfidence` tells a key's matches by game type, sub type and the number of characters controlled, so an event match counts as one of that sub type's: a recent one keeps the player's confidence from decaying (arguably right: they are playing that mode), and k of them bring the next upgrade k rated games earlier. Confidence only scales how much a rating moves, by at most one level per rated game.

The history entry cannot cheaply say that a game was unrated: `PersistedCharacterMatchData` is part of the client protocol, and a flag on the database wrapper (`MatchHistoryDao.MatchEntry`) would need a lookup of its own in the Mongo, cached and mock DAOs. Suggested instead: **events play on dedicated sub types**, clones of a queue sub type under a name of their own that no queue lists. The confidence filter then skips them with no change, and the match history and stats tell event games apart. No queue matches them and their Elo is skipped, so they need no matchmaking config. To check: how the client shows a sub type name it has no localization for (match history, the game's screens).

## Security

### S1. SSRF through webhooks (medium)

Any service token holder can make the lobby POST to an arbitrary URL, including localhost (for example the admin API on 3001) and internal addresses. Sources of the URL:

- `webhookUrl` in `ServiceController.CreateEvent`
- `webhookUrl` in `ServiceController.CreateConfirmationPrompt` (persisted in `ConfirmationPrompt.webhookUrl`)
- `webhookUrl` in `ServiceController.StartMapPickBan`
- `registrationWebhookUrl`, `cancellationWebhookUrl`, `statusWebhookUrl` in `ServiceController.CreateTournament` (persisted in `TournamentEntry`)

There is no allow-list, scheme check or private-range check. Each of the three senders (`ServiceController`, `ConfirmationPromptManager`, `TournamentManager`) has its own static `HttpClient` with the default 100 s timeout. Suggested fix: one shared webhook sender with a configured allow-list of hosts (or one base URL per token), https only, a short timeout.

### S2. Webhooks are unsigned, not retried, and logged in full

All four webhooks (the map pick/ban and event results in `ServiceController`, `ConfirmationPromptManager.FireWebhook`, `TournamentManager.NotifyRegistration`) are one fire-and-forget `PostAsJsonAsync`:

- No signature: receivers cannot verify that a payload came from the lobby.
- No retry: an exception is logged and the delivery is lost. A non-2xx reply is not treated as a failure at all; it is logged at Info.
- Full URLs, including any secrets in the query string, are logged on every POST and every failure, and when a confirmation prompt, a pick/ban session or an event is created through the service API.

What a lost delivery costs:

- Confirmation: the answer is saved before the POST, so the prompt is not shown again. The service can still read it with `GET /api/service/confirmation/{id}`.
- Event result: readable in the match history from `GET /api/service/event/{id}`.
- Map pick/ban result: lost. A finished session leaves the registry, so `GET /api/service/draft/maps/{id}` answers 404.
- Registration: lost; nothing reads it back (D7).

The pick/ban payload has no session id. A receiver can only match it by captain ids, which works because a captain can be in one session at a time.

Suggested fix: an HMAC signature header keyed per token, a few retries on failure and on non-2xx, log the host only, and the session id in the pick/ban payload.

### S3. Tokens are all-or-nothing

- No scopes: `ServiceToken` has no permission field, and `ServiceApiAuthMiddleware` only checks that the token is valid. Any token can call every route: create events, start matches, prompt any player, read player data.
- `POST /api/service/tokens/renew` is self-service, so a leaked token can keep itself alive until someone revokes it. A comment in `ServiceApiAuthMiddleware` acknowledges this.
- Renewal ignores the lifetime the admin chose: `Renew` gives the new token `ServiceTokenLifetimeDays` (365 by default), not the original's lifetime. A token issued with `ExpiresInDays` = 7 can make itself a 365-day token in one call. Nothing caps how often a token renews or the total lifetime of the chain.
- Renewal revokes the calling token, so whoever renews a leaked token first locks the other holder out. The new token keeps the old name and creator; only a log line records the renewal.

### S4. `/openapi` and `/scalar` are unauthenticated

`ServiceApiServer.ConfigureAuth` skips the auth middleware for both paths. Scalar loads its assets from a CDN by default. Consider gating both behind `DevMode` or auth.

### S5. `Confirm` is not a banned username

`LoginManager.bannedUsernameRegex` bans `tournament`, `maps`, `draft`, `admin`, `gaia` but not `confirm`. Bot routing in `ChatManager` requires the recipient handle to start with `BotHandlePrefix` (a sprite tag), so a real player named Confirm cannot intercept bot replies. This is a look-alike risk only. Existing accounts named `tournament` are not handled either.

### S6. Minor

`CreateServiceTokenRequest.ExpiresInDays` has no upper bound; a huge value overflows `DateTime.AddDays` into a 500.

### What looked sound

Per-token random secret combined with the server key; HS512 only; issuer, audience and lifetime validated with zero clock skew; revocation and expiry checked against the database on every request; weak `ServiceApiKey` rejected at startup by `ValidateApiKeyStrength`; all new admin routes require the `api_admin` policy (the tournament GET uses `api_readonly`).

## Missing features

- `cancellationWebhookUrl` and `statusWebhookUrl` are stored but never called. The `Tournament` bot only has a `register` command; no cancel or status.
- No way to clear the active tournament; it can only be replaced or have registration closed.
- Registered teammates never consent in the lobby. Nothing deduplicates repeated registrations or a player on several teams. The external service is expected to own this, possibly by sending confirmation prompts.
- Confirmation prompts have no expiry.
- Activation announcements through MOTD / popup are commented out in `ActivateEvent` (`PopupSeen` on `MatchEvent` is unused).
- Admin-created events cannot have a webhook: `TournamentAdminController.CreateEvent` ignores `CreateEventModel.webhookUrl`.
- Tests cover `StartMatch` refusing while a player is in a game, the prompt DAO and two auth-middleware cases; master's `GameTypeAvailabilityManagerTest` covers the blocks. Nothing covers the event state transitions or the three bots.
- The branch has no docs. Knowledge-base doc 05 on `master` describes the per-player blocks; events, the bots and the service API need an entry in `docs/knowledge-base/` once the design settles.

## Things checked and found fine

Do not re-investigate these unless the code has changed.

- `GameTypeAvailabilityManager.BuildQueueStatus` sets `IsActive` on the objects from `GameModeManager.GetGameTypeAvailabilities()`. That method builds fresh `GameTypeAvailability` objects on every call, so one player's block does not leak to others. The `SubTypes` lists are shared but not mutated there.
- `Game.FillTeam` indexing `playerData.SelectedCharacters[i+1]` is in range because `NumControlledCharacters` is `SelectedCharacters.Count`.
- For queue games, `Matchmaker.Team` builds `SelectedCharacters` from the account at match time (`GetLastCharacters`, padded with `PendingWillFill`), and `Game.FillTeam` takes a character for a proxy only if it is playable (`FillTeamTest`). Queue players get neither stale picks nor `PendingWillFill` proxies.
- `MatchmakingQueue` shuffles the teams before calling `StartGameAsync`, which does not shuffle; the event manager calls it directly, so its captain order is kept.
- `Game` skips `MatchmakingManager.OnGameEnded` when `SkipEloUpdate` is set, and that call only updates Elo (`MatchmakingQueue.OnGameEnded` → `Elo.OnGameEnded`), so nothing else is skipped. The match history still records the game (L10).
- The JWT `nameid` lookup in `ServiceApiAuthMiddleware` matches how `ClaimTypes.NameIdentifier` is written (covered by `ServiceApiAuthMiddlewareTest`).
- `AdminController.ValidateAdmin`, which `TournamentAdminController` uses, only checks that name and account id claims exist, so it works on the `api_readonly` tournament route.
- `MapPickBanSession.Start` already rejects identical captains, pool size other than 7, duplicate maps, and pick counts other than 1, 3 or 5.

## Working notes for the agent

- **Client and game server source** is in the sibling repo `../hc` (Atlas Reactor). Check it for what the client actually sends. New client logic there must be guarded with `#if EVOS`.
- **C# style for new code**: primary constructors and `System.Threading.Lock`. The branch already follows this.
- **Tests**: the known flaky tests in this suite have been fixed, so treat any failure as a real regression. `Tests/Lib/RecordingClientConnection.cs` is the fake connection; the branch adds `OnLobbyReady` and `SetLobbyReady` to it.
- **Review workflow**: the repo owner prefers multi-part changes one small chunk at a time, committing between chunks, with real design choices raised up front. Do not commit or push without being asked.
- **Design questions to raise before coding**:
  1. Should Complete be allowed while a match is in progress, and should Cancel terminate the game?
  2. Should events and blocks be persisted (L2), or is in-memory acceptable for now? Decided: in memory for now; persistence is a feature for later.
  3. Webhook policy: allow-list per deployment, per token, or none (S1), and whether to sign payloads (S2).
  4. Should `StartMatch` stay blocking, or return once the game is created (D4)?
  5. What should signal "lobby ready" instead of `PricesRequest` (L4)?
  6. Which comes first: events run from the admin panel, or driving the lobby from external software? It decides where P4 and P5 go in the merge order.
  7. Should the lobby store tournament registrations itself (P8)?
