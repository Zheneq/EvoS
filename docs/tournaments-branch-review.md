# Review of the `tournaments` branch

Handoff notes for an agent picking up the fixes. First written 2026-11-13; last checked against the branch on 2026-11-30.

## Scope and status of this review

- Branch `tournaments` at `cce4d76`, 9 commits on `master` at `140ab80`. 53 files changed, +5,179 / -30 lines.
- The branch's features are to be merged into `master` one part at a time, fixing the findings on the way; see "Merging into master".
- The plumbing the branch needs in shared files is on `master`: `MatchParameters` (`SkipEloUpdate`, `PreselectedMap`), `Game.OnGameFinished`, the characters a match is started with, `ISessionRegistry.OnSessionStarted`, `ApiServer.ConfigureAuth`, `LobbyServerUtils.ExtractUsername`, `MatchmakingQueue.FindAsymmetricDescriptor`, the per-player blocks (`GameTypeAvailabilityManager` in `LobbyServer2/LobbyServer/GameMode`, with the module checks) with their admin controls (P1), the lobby-ready signal (`ISessionRegistry.OnSessionReady`, P2), and match events run from the admin panel (P3a).
- The branch's managers are static classes that receive their dependencies through `Initialize(...)`, called from `CentralServer`. The admin endpoints are in `TournamentAdminController`.
- Every finding below was checked against `cce4d76` on 2026-11-30 by reading the code. Nothing was built or run for that check.
- Line numbers are omitted on purpose. Findings name the file and function; grep for the function.
- Fixed findings are removed, and their IDs are not reused: D1–D6, D8, D10, D11, L1, L4–L6, L10, L11, the blocks race that was the first half of L7, and L8's UI bugs. `docs/knowledge-base/12-design-assessment.md` refers to D2 and L7.
- Other branches: `tournaments-pre-rebase` (the original 44-commit history), `tournaments-pre-master-rebase` (the branch on `refactor-6`, before its rebase onto `master`), `tournaments-pre-2026-12-05-rebase` (before the rebase after P1), `tournaments-pre-p2-rebase` (before the rebase after P2), `tournaments-bak` (not looked at). None of them, `tournaments` included, is on a remote.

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
| Match events | `LobbyServer2/LobbyServer/Event/MatchEvent.cs`, `MatchEventManager.cs` | Two fixed teams. States: Pending → Active → Starting → InProgress → Completed / Cancelled. Multi-match, forced groups, captains and characters, preselected map, Elo skipped. Activation blocks every event player with `Games \| GroupManagement` through master's `GameTypeAvailabilityManager`. Superseded by `master`'s (P3a); drop the branch's when rebasing, and port only what the later parts add to it. |
| Per-player blocks (admin) | `TournamentAdminController` (`GameTypeBlocks` endpoints), `evos.admin/src/components/controls/GameTypeBlocks.tsx` | List, add and remove a player's blocks from the admin API and the profile page. Superseded by `master`'s (P1); drop them when porting. |
| Service API | `LobbyServer2/ApiServer/ServiceApiServer.cs`, `ServiceController.cs`, `ServiceApiAuthMiddleware.cs`, `ServiceTokenController.cs` | New API on port 3003 for external tournament software. OpenAPI + Scalar docs. Admin-issued, revocable, self-renewing JWT service tokens. |
| Service tokens | `EvoS.Framework/Auth/EvosAuth.cs`, `EvoS.Framework/DataAccess/Daos/ServiceTokenDao.cs` + Mongo/Mock DAOs | Per-token secret combined with `ServiceApiKey`, HS512. |
| `Confirm` bot | `LobbyServer2/LobbyServer/Chat/ConfirmationPromptManager.cs`, `ConfirmationPromptDao` + Mongo/Mock DAOs | Persisted yes/no prompts delivered as whispers, webhook on answer, re-shown on login. |
| `Tournament` bot | `LobbyServer2/LobbyServer/Chat/TournamentRegistrationManager.cs`, `TournamentRegistrationSession.cs`, `TournamentManager.cs` | Captain builds a roster from their friends list by whisper; confirmed roster goes out by webhook. |
| `Maps` bot | `LobbyServer2/LobbyServer/Chat/MapPickBanSession.cs` | Existing pick/ban now has a session registry, abort, and a result webhook. |
| Tournament record | `MiscDao.TournamentEntry` | A single "active tournament" entry under key `ActiveTournament`. |
| Lobby changes | `LobbyServerProtocol.cs`, `IClientConnection.cs`, `StoreModule.cs`, `GameLifecycleModule.cs`, `GameModeManager.cs`, `LoginManager.cs` | `OnLobbyReady` / `SetLobbyReady`, set from `StoreModule`'s `PricesRequest` handler (superseded by `master`'s P2; drop them when porting); `HandlePreviousGameInfoRequest` answers empty when the connection already has a game (D9); `GameType.Solo` in the queue status (on `master` with P1); `tournament` is a banned username (S5). |
| Startup | `CentralServer.cs`, `LobbyServices.cs` | `Initialize` for the three managers, the service API server, the two new DAOs in the container. |
| Admin API | `LobbyServer2/ApiServer/TournamentAdminController.cs`, `AdminApiServer.cs` | Endpoints for events, prompts, pick/ban sessions, blocks, tournament, service tokens. |
| Admin UI | `evos.admin/src/components/pages/DebugPage.tsx`, `ServiceTokensPage.tsx`, `controls/GameTypeBlocks.tsx`, `PlayerPicker.tsx`, `CharacterPicker.tsx`, `lib/Evos.ts` | Service tokens page, expanded debug page, block controls on the profile page. TypeScript 4.9 → 5.9. The events part of the debug page and the two pickers are superseded by `master`'s Events page and pickers (P3a). |
| Tests | `Tests/MatchEventManagerTest.cs`, `Tests/DataAccess/ConfirmationPromptMongoDaoTest.cs`, `Tests/ServiceApiAuthMiddlewareTest.cs` | `StartMatch` refusing while a player is in a game (3 tests; superseded by `master`'s `MatchEventManagerTest`), the prompt DAO (3), two auth-middleware cases. The new static fields are allowlisted in `StaticStateRatchetTest`. |

New config: `ServiceApiKey`, `ServiceApiPort` (3003), `ServiceTokenLifetimeDays` (365) in `EvosConfiguration`; `ConfirmationPromptNextDelay` (5 s) in `LobbyConfiguration`. An empty `ServiceApiKey` disables the service API (`ApiServer.Init` returns null).

## Merging into master

The branch's features move to `master` one part at a time, each completed and fixed on the way. The table above lists code areas; the parts below are features. Each part is a vertical slice: its manager, data access, admin endpoints, admin UI page, service API endpoints, tests and docs. Parts are numbered P1–P8 so that they do not clash with finding IDs.

Already on `master`: the per-player blocks, their enforcement and their admin controls (P1), the lobby-ready signal (P2), match events run from the admin panel (P3a), `MatchParameters` (`SkipEloUpdate`, `PreselectedMap`), `Game.OnGameFinished`, the characters a match starts with, `MatchmakingQueue.FindAsymmetricDescriptor`, the chat bot plumbing (`ChatManager.RegisterWhisperHandler`, `SendSystemWhisper`, `BotHandlePrefix`), and the `Maps` bot with an admin start endpoint (`AdminController`).

### The parts

**P1. Admin controls for blocks.** Done: on `master` as `GameTypeBlockController` (knowledge-base doc 09) and the Blocks card on the profile page (`controls/GameTypeBlocks.tsx`), which supersede the branch's endpoints and control. Adding refuses a source the player already has a block from, a listed block is changed through its own Edit dialog, lifting asks for confirmation, and editing or lifting a block that is gone is reported to the admin. `GameType.Solo` came along: under a `Games` block the client's play menu selects Solo and throws if the queue status has none, which admin blocks made reachable on `master` (knowledge-base doc 05, "Per-player blocks").

**P2. Lobby-ready signal.** Done: on `master` as `ISessionRegistry.OnSessionReady` and the gate in `LobbyServerProtocol.RefreshGroup` (knowledge-base doc 03, "Session lifecycle"). It replaces the branch's `IClientConnection.OnLobbyReady` and `StoreModule`'s `SetLobbyReady` call. `LoginModule` calls `ISessionRegistry.OnPlayerReady` once it has sent `LobbyServerReadyNotification`. That makes the connection ready (`SetLobbyReady`, which sends one group update) and raises `OnSessionReady`. The client sets its own `IsReady` on that notification and handles messages in order, so the lobby needs no signal from the client. A branch manager that subscribed to `OnSessionStarted` and then to `conn.OnLobbyReady` subscribes to `OnSessionReady` once instead.

**P3. Match events.** The core, in three steps.

- **P3a. Events run from the admin panel.** Done: on `master` as `MatchEventManager` (an instance in the container), `MatchEventController` and the admin page's Events with its `PlayerPicker` and `CharacterPicker` (knowledge-base doc 05, "Match events", and doc 09), rewritten rather than ported. How it differs from the branch:
  - Every operation is checked against the event's state under one lock (Starting is gone); each event blocks from a source of its own, and finishing one leaves a newer event's players alone.
  - Events are PvP only, on a base sub type of the PvP queue; the request is validated (L1), and characters are taken only by their exact names.
  - `StartMatch` answers once the game has taken the players in (`IMatchmakingManager.StartGame`, which returns the game), and refuses at once for a player offline or in a game, a map not of the sub type's pool, no free game server, or a match called off as it starts. A later failure shows in the event: each match ends with an outcome, a crashed game's and a dodge's included.
  - Cancel ends a running match with no result; Complete is refused while a match runs.
  - A team's group is formed when its first player logs in, if none was online at activation (D10).
  - The characters an event gives are saved to the players' accounts at activation and at each start (L5); a player given none plays their selection.
  - Unrated games are recorded in the match history as `Unrated:<sub type>` (`MatchEntry.UnratedSubType`), which no Elo confidence looks up, instead of dedicated sub types (L10).
  - Finished events are listed for a day, then dropped.
  - The manager's refusals are kinds of their own (`MatchEventError`), answered 400, 404 or 409 with the kind in the body.
  - Left open: B9, "Match events", in `docs/knowledge-base/12-design-assessment.md`.
- **P3b. Automatic reconnect into a running event game (D9).** It includes the guard in `GameLifecycleModule.HandlePreviousGameInfoRequest`, which came in `528bdc2` ("Tweak reconnection to an event match"). First check whether the normal reconnect already works for event games; if it does, P3b is optional.
- **P3c. Events in the service API:** the event endpoints and the result webhook. Depends on P4 and P5. The webhook goes out for every end of a match (`EventMatchOutcome`), and for admin-created events too.

**P4. Service API foundation.** Service tokens (`ServiceTokenDao` + Mongo/Mock, `EvosAuth`, admin create/list/revoke, renew, `ServiceTokensPage`), `ServiceApiServer` with its auth middleware and OpenAPI/Scalar docs, and the read-only endpoints (lobby status, player lookups).

- Depends on: nothing.
- Fix on the way: S3 (scopes, renewal resetting the lifetime), S4, S6, L7.
- On its own: external tools get read access with revocable tokens. Inert unless `ServiceApiKey` is set.

**P5. Webhook delivery.** New code; the branch has none. One shared sender: allow-list, https only, short timeout, retries on errors and non-2xx, signed payloads, host-only logging.

- Depends on: P4 if payloads are signed with a per-token key. Its only users are service API features anyway.
- Fix on the way: S1, S2.

**P6. Confirmation prompts (`Confirm` bot).**

- **P6a. Admin only:** `ConfirmationPromptDao` + Mongo/Mock, `ConfirmationPromptManager`, the admin endpoints, an admin page. Depends on P2 (showing the next prompt after login, from `ISessionRegistry.OnSessionReady`).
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
master ─┬─ P1  admin controls for blocks (done)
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

P1 (done) → P2 (done) → P3a (done) → P4 → P5 → P3c → P6 → P7b → P8. P7a can land at any point, and P3b when it is needed.

P4 and P5 come before the first service API feature. P8 is last because it depends most on external software and has the most open design. If driving the lobby from external software is the near-term goal, P4 and P5 move to the front; the rest of the order stays.

### Rules for every part

- **Complete when it lands:** its findings fixed, tests, a knowledge-base entry, and anything left open recorded in B9 (`docs/knowledge-base/12-design-assessment.md`).
- **Inert unless configured or used**, as decision 8 in doc 12 requires.
- **New managers are instance classes in the container**, not static classes with `Initialize`, so `StaticStateRatchetTest` gets no new allowlist entries.
- **Untangle the shared code while splitting:**
  - `ServiceController` borrows `TournamentAdminController`'s event models and `ParseEventTeam`. On `master` the event models and parsing are `MatchEventController`'s; the service API's events (P3c) take them from there or have their own, by choice.
  - The prompt endpoints reuse the pick/ban response type.
  - `ServiceApiServer` maps every route in one method; each feature registers its own.
  - `DebugPage.tsx` holds events, prompts, pick/ban and the tournament in one page; each part brings its own page and its own functions in `Evos.ts`.
- **The TypeScript 4.9 → 5.9 upgrade (L8)** is needed by no feature. Land it alone with a clean `npm install` check, or drop it.
- **After each part lands**, rebase `tournaments` onto `master` with `--onto` and drop what merged, so that the branch shrinks to what is left.
  - Except from P3a to P3c: the branch stays on `506d750` (P2) until P3c lands. Its service API event endpoints (`ServiceController`, with the result webhook) use its own `MatchEventManager`, which `master`'s replaces, and they are what P3c ports from. The rebase after P3c drops all of the branch's event code at once: the manager, the admin and service endpoints, the events part of `DebugPage.tsx`, the pickers, the `Evos.ts` event functions and `MatchEventManagerTest`. Until then the branch keeps the event code with the defects P3a fixed on `master`, and P4 and P5 are ported from it as it is.

## Definite bugs

### D7. Registration tells the captain "You are registered" unconditionally (Confirmed)

`TournamentRegistrationSession.Confirm` calls `TournamentManager.NotifyRegistration` (fire-and-forget) and then whispers success. If the webhook fails, the external service rejects the roster, or `RegistrationWebhookUrl` is null, the registration is lost; nothing can read it back. A tournament created through the admin panel has no webhook URL: `TournamentAdminController.SetTournament` only preserves existing URLs.

Suggested fix: await the webhook and report the outcome. Refuse to open registration, or warn in the admin UI, when no webhook URL is configured.

### D9. Reconnect into an event game is not implemented (Confirmed)

The class doc on the branch's `MatchEventManager` says InProgress players "are AUTOMATICALLY re-joined to their team group and reconnected to the running game". The reconnect block in `OnEventPlayerReconnected` is commented out with "TODO doesn't work - client gets stuck in reconnecting". Only the group re-join happens. On `master`, the manager puts a player who logs in during a match back in their team's group and does nothing more; whether the usual reconnect works for an event's game is not checked (P3b).

Context that may help: `GameLifecycleModule.HandlePreviousGameInfoRequest` on this branch returns an empty response when `CurrentGame != null`. The memory notes for this repo also describe a stale UNet owner netId problem after aborted reconnects; read those before touching reconnect logic.

## Likely bugs and robustness

### L2. Events and blocks are in memory only (Confirmed)

`master`'s `MatchEventManager` keeps its events in memory, as `GameTypeAvailabilityManager` keeps its blocks, and the branch adds the `OnMatchResult` webhook closures. A lobby restart loses events, their matches, webhook callbacks and admin-created blocks. A finished event is dropped a day after it finished.

Decided: in memory is acceptable for now. Persisting events, and with them blocks, is a feature for later.

### L3. Map pick/ban sessions never time out (Confirmed)

`MapPickBanSession.Start` throws when either captain has an active session. An abandoned session blocks both captains until an admin or the service aborts it. Add a timeout, or abort on captain disconnect.

### L7. Token renewal is not atomic (Likely)

`ServiceTokenController.Renew` saves the new token and then revokes the old one in two separate writes. The API description says "atomically". A failure between the two leaves both tokens active.

### L8. Admin UI

`typescript ^5.9.3` with `react-scripts ^5.0.1` (peer range `^3.2.1 || ^4`) will probably break a clean `npm install` without `--legacy-peer-deps`. **Unverified**: not run.

### L9. Other small items

- `TournamentAdminController.CreateConfirmationPrompt` returns `MapPickBanStartResponse`; `ServiceApiServer` declares `Produces<ServiceController.StartMapPickBanResponse>` for the confirmation endpoint. Cosmetic, but it shows in the OpenAPI spec.
- `TournamentRegistrationSession` uses the tournament snapshot taken at session start, including its webhook URL.
- `FriendManager.GetFriendList` with `LobbyConfiguration.AllOnlineAreFriends = true` (the default) means "friends" in the registration bot is everyone online.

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
- The branch's tests cover the prompt DAO and two auth-middleware cases. On `master`, `GameTypeAvailabilityManagerTest` and `GameTypeBlockControllerTest` cover the blocks, and `MatchEventManagerTest` and `MatchEventControllerTest` the events. Nothing covers the three bots.
- The branch has no docs. Knowledge-base doc 05 on `master` describes the per-player blocks and match events; the bots and the service API need an entry in `docs/knowledge-base/` once the design settles.

## Things checked and found fine

Do not re-investigate these unless the code has changed.

- `GameTypeAvailabilityManager.BuildQueueStatus` sets `IsActive` on the objects from `GameModeManager.GetGameTypeAvailabilities()`. That method builds fresh `GameTypeAvailability` objects on every call, so one player's block does not leak to others. The `SubTypes` lists are shared but not mutated there.
- `Game.FillTeam` indexing `playerData.SelectedCharacters[i+1]` is in range because `NumControlledCharacters` is `SelectedCharacters.Count`.
- For queue games, `Matchmaker.Team` builds `SelectedCharacters` from the account at match time (`GetLastCharacters`, padded with `PendingWillFill`), and `Game.FillTeam` takes a character for a proxy only if it is playable (`FillTeamTest`). Queue players get neither stale picks nor `PendingWillFill` proxies.
- `MatchmakingQueue` shuffles the teams before calling `StartGameAsync`, which does not shuffle; the event manager calls it (on `master`, `StartGame`) directly, so its captain order is kept.
- `Game` skips `MatchmakingManager.OnGameEnded` when `SkipEloUpdate` is set, and that call only updates Elo (`MatchmakingQueue.OnGameEnded` → `Elo.OnGameEnded`), so nothing else is skipped. The match history still records the game, on `master` as an unrated one.
- The JWT `nameid` lookup in `ServiceApiAuthMiddleware` matches how `ClaimTypes.NameIdentifier` is written (covered by `ServiceApiAuthMiddlewareTest`).
- `AdminController.ValidateAdmin`, which `TournamentAdminController` uses, only checks that name and account id claims exist, so it works on the `api_readonly` tournament route.
- `MapPickBanSession.Start` already rejects identical captains, pool size other than 7, duplicate maps, and pick counts other than 1, 3 or 5.

## Working notes for the agent

- **Client and game server source** is in the sibling repo `../hc` (Atlas Reactor). Check it for what the client actually sends. New client logic there must be guarded with `#if EVOS`.
- **C# style for new code**: primary constructors and `System.Threading.Lock`. The branch already follows this.
- **Tests**: the known flaky tests in this suite have been fixed, so treat any failure as a real regression. `Tests/Lib/RecordingClientConnection.cs` is the fake connection; on `master` its `SetLobbyReady` records how many messages had been sent by then (`LobbyReadySentCounts`), and the branch's `OnLobbyReady` is not needed. `TestLobby.LogIn` makes the connection ready, as a login does.
- **Review workflow**: the repo owner prefers multi-part changes one small chunk at a time, committing between chunks, with real design choices raised up front. Do not commit or push without being asked.
- **Design questions to raise before coding**:
  1. Should Complete be allowed while a match is in progress, and should Cancel terminate the game? Decided (P3a): Complete is refused while a match is played; Cancel ends the game with no result.
  2. Should events and blocks be persisted (L2), or is in-memory acceptable for now? Decided: in memory for now; persistence is a feature for later.
  3. Webhook policy: allow-list per deployment, per token, or none (S1), and whether to sign payloads (S2).
  4. Should `StartMatch` stay blocking, or return once the game is created? Decided (P3a): it answers once the game has taken the players in, refusing at once whatever is known then; a later failure shows in the event's matches, and a callback or polling comes with P3c.
  5. What should signal "lobby ready" instead of `PricesRequest` (L4)? Decided: the lobby, once `LoginModule` has sent `LobbyServerReadyNotification` (P2).
  6. Which comes first: events run from the admin panel, or driving the lobby from external software? It decides where P4 and P5 go in the merge order.
  7. Should the lobby store tournament registrations itself (P8)?
