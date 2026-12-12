# Review of the `tournaments` branch

Handoff notes for an agent picking up the fixes. First written 2026-11-13; last checked against the branch on 2026-11-30.

## Scope and status of this review

- Branch `tournaments` at `d89818a4`, 8 commits on `master` at `506d750` (P2). 45 files changed, +4,811 / -29 lines. It stays there, not rebased any more; see "Rules for every part".
- The branch's features were merged into `master` one part at a time, fixing the findings on the way; see "Merging into master". Every part is on `master` now (P8 the last), and nothing is left to port: the branch and its backups (below) wait to be deleted.
- The plumbing the branch needs in shared files is on `master`: `MatchParameters` (`SkipEloUpdate`, `PreselectedMap`), `Game.OnGameFinished`, the characters a match is started with, `ISessionRegistry.OnSessionStarted`, `ApiServer.ConfigureAuth`, `LobbyServerUtils.ExtractUsername`, `MatchmakingQueue.FindAsymmetricDescriptor`, the per-player blocks (`GameTypeAvailabilityManager` in `LobbyServer2/LobbyServer/GameMode`, with the module checks) with their admin controls (P1), the lobby-ready signal (`ISessionRegistry.OnSessionReady`, P2), match events run from the admin panel (P3a), the service API with its tokens and read-only routes (P4), webhooks to the tokens' receivers (P5), match events in the service API with their webhooks (P3c), and confirmation prompts from the admin panel (P6a) and in the service API with their webhook (P6b), map pick/ban sessions from the admin panel (P7a) and in the service API with their webhooks (P7b), and tournament registration through the `Tournament` bot, whose commands go to the tournament's service as calls to its webhook (P8).
- The branch's managers are static classes that receive their dependencies through `Initialize(...)`, called from `CentralServer`. The admin endpoints are in `TournamentAdminController`.
- Every finding below was checked against `cce4d76` on 2026-11-30 by reading the code. Nothing was built or run for that check. The two rebases since, after P1 and P2, changed none of the code the open findings name: they dropped or adapted what P1 and P2 replaced.
- Line numbers are omitted on purpose. Findings name the file and function; grep for the function.
- Fixed findings are removed, and their IDs are not reused: D1–D8, D10–D12, L1, L4–L7, L9–L11, L8's UI bugs and S1–S6. D9 is removed as well: `master` needs no fix for it (P3b).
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
| Match events | `LobbyServer2/LobbyServer/Event/MatchEvent.cs`, `MatchEventManager.cs` | Two fixed teams. States: Pending → Active → Starting → InProgress → Completed / Cancelled. Multi-match, forced groups, captains and characters, preselected map, Elo skipped. Activation blocks every event player with `Games \| GroupManagement` through master's `GameTypeAvailabilityManager`. Superseded by `master`'s (P3a, and in the service API P3c); its reconnect at login is not ported (P3b). |
| Per-player blocks (admin) | `TournamentAdminController` (`GameTypeBlocks` endpoints), `evos.admin/src/components/controls/GameTypeBlocks.tsx` | List, add and remove a player's blocks from the admin API and the profile page. Superseded by `master`'s (P1); drop them when porting. |
| Service API | `LobbyServer2/ApiServer/ServiceApiServer.cs`, `ServiceController.cs`, `ServiceApiAuthMiddleware.cs`, `ServiceTokenController.cs` | New API on port 3003 for external tournament software. OpenAPI + Scalar docs. Admin-issued, revocable, self-renewing JWT service tokens. The server, its auth, the token routes and the read-only routes (lobby status, player lookups) are superseded by `master`'s (P4). `ServiceController`'s event routes and their result webhook are superseded by `master`'s (P3c), its prompt routes by `master`'s (P6b), its pick/ban routes and their result webhook by `master`'s (P7b), and its routes for the tournament by `master`'s (P8). Their webhooks, each POSTed to a URL the request gives, are superseded by `master`'s, which go to the URL an admin set on the token (P5). |
| Service tokens | `EvoS.Framework/Auth/EvosAuth.cs`, `EvoS.Framework/DataAccess/Daos/ServiceTokenDao.cs` + Mongo/Mock DAOs | Per-token secret combined with `ServiceApiKey`, HS512. Superseded by `master`'s (P4). |
| `Confirm` bot | `LobbyServer2/LobbyServer/Chat/ConfirmationPromptManager.cs`, `ConfirmationPromptDao` + Mongo/Mock DAOs | Persisted yes/no prompts delivered as whispers, webhook on answer, re-shown on login. The manager, its DAOs and its admin side are superseded by `master`'s (P6a), its service API side and webhook too (P6b). |
| `Tournament` bot | `LobbyServer2/LobbyServer/Chat/TournamentRegistrationManager.cs`, `TournamentRegistrationSession.cs`, `TournamentManager.cs` | Captain builds a roster from their friends list by whisper; confirmed roster goes out by webhook. Superseded by `master`'s `Tournament` bot (P8), whose commands go to the tournament's service as calls; the roster picker is dropped. |
| `Maps` bot | `LobbyServer2/LobbyServer/Chat/MapPickBanSession.cs` | Existing pick/ban now has a session registry, abort, and a result webhook. The registry and abort are superseded by `master`'s (P7a), the result webhook by `master`'s webhooks (P7b). |
| Tournament record | `MiscDao.TournamentEntry` | A single "active tournament" entry under key `ActiveTournament`. Superseded by `master`'s, under the same key, which keeps the id, the name, when it was created and the creator (P8). |
| Lobby changes | `LobbyServerProtocol.cs`, `IClientConnection.cs`, `StoreModule.cs`, `GameLifecycleModule.cs`, `GameModeManager.cs`, `LoginManager.cs` | `OnLobbyReady` / `SetLobbyReady`, set from `StoreModule`'s `PricesRequest` handler (superseded by `master`'s P2; drop them when porting); `HandlePreviousGameInfoRequest` answers empty when the connection already has a game (not ported, P3b); `GameType.Solo` in the queue status (on `master` with P1); `tournament` is a banned username (on `master` with P8). |
| Startup | `CentralServer.cs`, `LobbyServices.cs` | `Initialize` for the three managers, the service API server, the two new DAOs in the container. The service API server and the token DAO are on `master` (P4). |
| Admin API | `LobbyServer2/ApiServer/TournamentAdminController.cs`, `AdminApiServer.cs` | Endpoints for events, prompts, pick/ban sessions, blocks, tournament, service tokens. The token endpoints are superseded by `master`'s `ServiceTokenController` (P4), the prompt endpoints by its `ConfirmationPromptController` (P6a), the pick/ban endpoints by its `MapPickBanController` (P7a), and the tournament endpoints by its `TournamentController` (P8). |
| Admin UI | `evos.admin/src/components/pages/DebugPage.tsx`, `ServiceTokensPage.tsx`, `controls/GameTypeBlocks.tsx`, `PlayerPicker.tsx`, `CharacterPicker.tsx`, `lib/Evos.ts` | Service tokens page, expanded debug page, block controls on the profile page. TypeScript 4.9 → 5.9. The events part of the debug page and the two pickers are superseded by `master`'s Events page and pickers (P3a), the service tokens page by `master`'s (P4), the prompts part by its Prompts page (P6a), the pick/ban part by its Pick/Ban page (P7a), which replaced `master`'s debug page, and the tournament part by its Tournament page (P8). |
| Tests | `Tests/MatchEventManagerTest.cs`, `Tests/DataAccess/ConfirmationPromptMongoDaoTest.cs`, `Tests/ServiceApiAuthMiddlewareTest.cs` | `StartMatch` refusing while a player is in a game (3 tests; superseded by `master`'s `MatchEventManagerTest`), the prompt DAO (3; superseded by `master`'s `ConfirmationPromptDaoTest`), two auth-middleware cases (superseded by `master`'s service API tests, P4). The new static fields are allowlisted in `StaticStateRatchetTest`. |

New config: `ServiceApiKey`, `ServiceApiPort` (3003), `ServiceTokenLifetimeDays` (365) in `EvosConfiguration`, on `master` with P4; `ConfirmationPromptNextDelay` (5 s) in `LobbyConfiguration`, on `master` with P6a. An empty `ServiceApiKey` disables the service API (`ApiServer.Init` returns null).

## Merging into master

The branch's features move to `master` one part at a time, each completed and fixed on the way. The table above lists code areas; the parts below are features. Each part is a vertical slice: its manager, data access, admin endpoints, admin UI page, service API endpoints, tests and docs. Parts are numbered P1–P8 so that they do not clash with finding IDs.

Already on `master`: the per-player blocks, their enforcement and their admin controls (P1), the lobby-ready signal (P2), match events run from the admin panel (P3a), the service API with its tokens and read-only routes (P4), webhook delivery (P5), match events in the service API with their webhooks (P3c), confirmation prompts from the admin panel (P6a) and in the service API with their webhook (P6b), map pick/ban sessions from the admin panel (P7a) and in the service API with their webhooks (P7b), tournament registration (P8), `MatchParameters` (`SkipEloUpdate`, `PreselectedMap`), `Game.OnGameFinished`, the characters a match starts with, `MatchmakingQueue.FindAsymmetricDescriptor`, and the chat bot plumbing (`IChatBotPlatform`: `RegisterBot`, `SendSystemWhisper`; `BotHandlePrefix`).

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
- **P3b. Automatic reconnect into a running event game (D9).** Closed, not ported (decided): the usual reconnect already takes a player back into their event's match (knowledge-base doc 05, "Match events", and doc 04, "Reconnection"). Checked by reading `master` and the client in `../hc`; not yet tried with a real client (doc 12, the `tournaments` row).
  - The lobby: an event's match is a `PvpGame` from `GameManager.CreatePvpGame`, registered as a queue game's is, so `GetGameWithPlayer` finds it from launch until it stops. Neither `HandlePreviousGameInfoRequest` nor `HandleRejoinGameRequest` checks the event's block, and `Game.ReconnectPlayer` does the same for every game type. The one thing a login does for an event, putting the player back in their team's group (P3a), does not get in the way: `JoinGroup` has no in-game check, and players in a game already get group updates whenever a group member's session ends.
  - The client: it offers the reconnect for a queued game type (PvP is one) with two humans or more, on the landing page at login and each time its play screen opens, so a player who declined it once can still take it.
  - A player who drops before launch calls the match off, as in any PvP game, and the event records it (P3a), so the branch's "TODO but game could be still in draft" needs nothing either.
  - Not ported: the branch's reconnect at login without the client's request (`OnEventPlayerReconnected`), which is commented out there because the client got stuck. Taking the player back without the client's prompt would need a client change (`#if EVOS`) and a sign that the game is an event's.
  - Not ported: the guard in `GameLifecycleModule.HandlePreviousGameInfoRequest` from `528bdc2` ("Tweak reconnection to an event match"), which answers empty when the connection already has a game. It served only that reconnect at login; on `master` nothing puts a connection in a game before its client asks.
  - Left open: nothing in B9.
- **P3c. Events in the service API.** Done: on `master` as `ServiceApiEventController` (the `Events` scope, routes under `/api/service/event`), the event's owner (`MatchEventStatus.Owner`, which the admin page's Events shows), `MatchEventManager`'s `MatchEnded` and `EventFinished`, and `MatchEventWebhooks` (knowledge-base doc 05, "Match events", and doc 09, "Service API"), rewritten rather than ported. How it differs from the branch:
  - A token sees and runs only the events it created, and gets only their webhooks (decided); an admin's or another token's event is a 404, as if there were none. On the branch any token listed and ran every event, an admin's included. Admins still see and run every event.
  - The webhooks go to the owner's URL (P5), not to a URL the create request gives, and an admin's event sends none (decided, instead of this plan's "for admin-created events too"). Two types: `event.match.ended` for every end of a match (a cancel's `NoResult` and a match called off included), with the event and which match ended, and `event.finished` when the event is completed or cancelled, with the event. The manager raises them after releasing its lock, so each webhook's `timestamp` is when the change happened (`WebhookSender.Enqueue`'s `happenedAt`), not when it was queued. The branch POSTed one payload, a match's result (none at completion) with the event's status, fire-and-forget.
  - The routes are the admin API's, with its models and parsing (`MatchEventController`), under a scope (the branch's took any token): a sub type of the PvP queue instead of a game type and a sub type, the sub types listed (`GET /subTypes`), each action answered with the event as it is after it (the branch answered 200 with no body), and the manager's refusals as the admin API's 400, 404 and 409 with a `ServiceApiErrorModel` (the branch answered 409 to any exception).
  - Left open: B9 in `docs/knowledge-base/12-design-assessment.md`, "Match events" (the refusal for a player in another event names that event) and "Service API and webhooks" (the OpenAPI document leaves out the items of each `teamB`).

**P4. Service API foundation.** Done: on `master` as `ServiceTokenManager` (an instance in the container) over `ServiceTokenDao`, the admin's `ServiceTokenController` and Service Tokens page, and `ServiceApiServer` with `ServiceApiTokenController` (the calling token, its renewal) and `ServiceApiLobbyController` (lobby status, player lookups) (knowledge-base doc 09, "Service API"), rewritten rather than ported. How it differs from the branch:

- Each token has scopes, one per feature, picked by the admin at creation and fixed for its life (`ServiceScope`: `LobbyStatus` and `Players` so far). A route takes its feature's scope (`RequireScope`), and a route that says nothing takes any valid token (S3).
- A token renews itself only if it was created renewable. Renewal keeps the token, its id included, and replaces its secret in one conditional write, so every JWT issued before stops working, two renewals with one JWT cannot both succeed, and revoking the token ends it however often it was renewed (L7). It then lasts its own lifetime, never longer than `ServiceTokenLifetimeDays` (S3). A lost answer locks the service out until an admin creates a new token (decided).
- A lifetime is 1 to `ServiceTokenLifetimeDays` days, which is the default too (S6).
- `/openapi` and `/scalar` stay open to anyone (decided: they show the routes, no data); Scalar 2.6 serves its script itself, and its CDN fonts are off (S4).
- Authentication is an ASP.NET authentication handler of the service API's own (`ApiServer.ConfigureAuthentication`). On the branch, the server also ran the JwtBearer handler with `EvosSecurityTokenValidator` on every request, which always failed on the GUID token id.
- The JWT's lifetime is checked against the manager's clock; revoking is a `POST`, and the token stays listed; the batch lookup takes up to 100 ids and answers the ones found; refusals are kinds of their own (`ServiceTokenError`, `ServiceApiErrorModel`).
- Left open: nothing in B9.

**P5. Webhook delivery.** Done: on `master` as `WebhookSender` (an instance in the container) with `WebhookDeliveryService` and `HttpWebhookTransport`, a webhook URL and salt on each service token, `ServiceTokenController`'s `PUT /{id}/webhook`, the Service Tokens page's Webhook dialog, and the service API's `POST /api/service/webhook/ping` (knowledge-base doc 09, "Service API"). New code: the branch has no sender, only four fire-and-forget POSTs, each with a static `HttpClient`. How it differs from what the branch does:

- A token's webhooks go to the one URL an admin set on it, at creation or later; no request names a URL, so a token's holder can only make the lobby ping that URL (S1). The URL is `https`, or `http` to `localhost` or a loopback IP literal (decided: in production too, no `DevMode` exception), without user info or a fragment. No redirects are followed and the answer's body is not read.
- Signed as Standard Webhooks has it, with a key per token derived from `ServiceApiKey` and a salt the token keeps, new with each URL and kept across renewals, shown once to the admin as the webhook secret; the service API shows neither the secret nor the URL (S2).
- Retried after 10 s, 1 min, 5 min, 30 min and 2 h on any answer but a 2xx, a timeout or a network error, then dropped; bounded per token and in flight; in memory (decided), so pending webhooks are lost on a restart; at least once, in no set order (S2).
- Logged with the receiver's host and port only (S2).
- Left open: nothing in B9.

For the parts that send webhooks (P3c, P6b, P7b, P8):

- Each sends through `WebhookSender.Enqueue(tokenId, type, data, happenedAt)` with types of its own, takes no URL in its requests, and decides which tokens receive its webhooks: the token that made the thing (P3c, P6b and P7b: the event's, the prompt's or the session's owner), or every token with the feature's scope (a helper for that comes with the first part that needs it). One that enqueues after releasing its lock passes the time of the change as `happenedAt`, as P3c does.
- A webhook can be lost (a restart, or dropped after the last attempt). A receiver catches up by reading the thing through the service API, which works for events (P3c), prompts (P6b; a finished prompt can be read for a day) and map pick/ban sessions (P7b; a finished session can be read for a day, as P7a keeps it). A lost `tournament.ended` shows as the token's tournament list being empty (P8).
- The sender does not tell the caller whether a webhook was delivered. P8's commands, which need an answer, are calls instead (`WebhookSender.CallAsync`): sent once and answered.

**P6. Confirmation prompts (`Confirm` bot).**

- **P6a. Admin only.** Done: on `master` as `ConfirmationPromptManager` (an instance in the container) over `ConfirmationPromptDao`, with `ConfirmationPromptService`, `ConfirmationPromptController` and the admin page's Prompts (knowledge-base doc 06, "Confirmation prompts", and doc 09), rewritten rather than ported. How it differs from the branch:
  - A prompt has a lifetime, 1 day unless the admin gives another, from 1 minute to 7 days (decided). One not answered in time is `Expired`, by a sweep every 5 seconds (`ConfirmationPromptService`) or when an answer comes too late; the player is told if it was the prompt shown. On the branch prompts never expired.
  - A finished prompt (confirmed, declined, cancelled or expired) is listed and read with its state for a day, then deleted by a TTL index (decided). On the branch finished prompts stayed in the database for good, and the admin list showed the pending ones only.
  - Each change of state is one conditional write from Pending, under the manager's lock with what it does to the player, so an answer, a cancellation and an expiry cannot both take effect. The branch read, changed and saved the whole prompt.
  - No logout handler: `OnSessionEnded` is raised under the session lock, and the branch's handler took its own lock there and called `ChatManager`. A login drops the prompt shown before and shows the oldest pending one again.
  - The next prompt is shown by the 5-second sweep once `ConfirmationPromptNextDelay` is over, so it can be up to 5 s late, instead of by a fire-and-forget `Task.Delay`.
  - The text is trimmed and 500 characters at most. The creator is the admin's account id (`CreatedByAccountId`), not an `"admin:<handle>"` string.
  - Each admin route answers with the prompt (L9). New routes: one prompt (`GET /{id}`) and what a new one may have (`GET /settings`). The refusals are kinds of their own (`ConfirmationPromptError`), answered 400 (an unknown player too, where the branch answered 404), 404 or 409.
  - The bot whispers through `IChatBotPlatform`, `ChatManager`'s bots' side, so the manager's tests record its whispers (`RecordingChatBotPlatform`).
  - `confirm` is a banned username (S5): a player who cannot reply to the bot's whisper types its name, and no player may get that whisper. The ban is checked at registration only, and since P8 a whisper to a bot's name reaches the bot, never a player.
  - No webhook; that is P6b's.
  - Left open: nothing in B9. A whisper typed to a bot's name, without the bot's sprite, reaches the bot since P8 (the branch routes whispers by the sprite only).
- **P6b. In the service API.** Done: on `master` as `ServiceApiPromptController` (the `Prompts` scope, routes under `/api/service/prompt`), the prompt's owner (`ConfirmationPrompt.Owner`, which the admin page's Prompts shows), `ConfirmationPromptManager.PromptFinished` and `ConfirmationPromptWebhooks` (knowledge-base doc 06, "Confirmation prompts", and doc 09, "Service API"), rewritten rather than ported. How it differs from the branch:
  - A token sees and cancels only the prompts it created, and gets only their webhooks, as with events (P3c); an admin's or another token's prompt is a 404, as if there were none. On the branch any token read and cancelled any prompt, an admin's included. Admins still see and cancel every prompt.
  - One webhook type, `prompt.finished`, for every finish (decided, where the branch sent one for an answer only): confirmed, declined, cancelled by the token or an admin, or expired, with the prompt as the service API shows it; its `timestamp` is when the prompt finished. The manager raises it after releasing its lock. It goes to the owner's URL (P5), not to a URL the create request gives (the branch required one), and an admin's prompt sends none. The branch POSTed `{promptId, accountId, response}` fire-and-forget.
  - The routes are the admin API's (P6a), with its models: the token's prompts (`GET`, decided: added, the branch had no list), one, create (a lifetime may be given) and cancel (`POST /{id}/cancel`, the branch's was a `DELETE`), each answered with the prompt (the branch answered the id to a create and nothing to a cancel), and the refusals as the admin API's 400, 404 and 409 with a `ServiceApiErrorModel` (the branch answered 404 to an unknown player and 410 to a prompt not pending).
  - On the admin page's form, `Prompts` brings `Players` with it, as `Events` does.
  - Left open: nothing in B9.
- On its own: ask a player a yes/no question and read the answer.

**P7. Map pick/ban sessions (`Maps` bot).**

- **P7a. Admin only.** Done: on `master` as `MapPickBanManager` (an instance in the container) with `MapPickBanService`, `MapPickBanController` and the admin page's Pick/Ban (knowledge-base doc 06, "Map pick/ban", and doc 09), rewritten rather than ported; `MapPickBanSession` is now one session's state and texts. How it differs from the branch:
  - Each turn has a time limit, 2 minutes unless the admin gives 30 seconds to 10 minutes, and the bot's prompt says how long. A turn not taken in time is taken at random and announced, and the draft goes on (decided), by a sweep every 5 seconds (`MapPickBanService`) or by an answer that comes too late. So every session ends, completed or aborted by an admin. On the branch a session had no time limit, and an abandoned one blocked both captains until it was aborted.
  - A captain offline at the start is refused (decided, `CaptainOffline`), as one in another session is (`CaptainBusy`). A captain who logs out stays in the session and their time runs on (decided); at login they are asked again with the time left, or told whose turn it is. An offline captain is not whispered to. The branch started a session with an offline captain, whose prompt was lost.
  - A finished session, completed or aborted, is listed and read with its bans, picks and result for a day (decided). On the branch a session left the registry when it ended, and the list showed the ones in progress with their step count only.
  - The sessions, the captains in them and every change are kept under the manager's one lock, with what it tells the players, so an answer, a random choice and an abort cannot cross. The branch had a static registry with a lock of its own next to each session's.
  - The admin chooses the pool and the time for a turn; the branch's start always took the default pool.
  - A captain who whispers out of turn is told whose turn it is; the branch ignored it. The result says who picked each map and whether at random.
  - The routes are under `/api/admin/mapPickBan`: list, one (`GET /{id}`), what a new one may have (`GET /settings`), start and abort (`POST /{id}/abort`, the branch's was a `DELETE`), each answered with the session (the branch answered the id to a start and nothing to an abort). The refusals are kinds of their own (`MapPickBanError`), answered 400, 404 or 409; the branch answered 400 to every refused start. `master`'s old start route in `AdminController` is gone, with its debug page.
  - The bot whispers through `IChatBotPlatform` and announces through `IClientNotifier`, so the manager's tests record both.
  - Left open: nothing in B9.
- **P7b. In the service API.** Done: on `master` as `ServiceApiMapPickBanController` (the `MapPickBan` scope, routes under `/api/service/mapPickBan`), the session's owner (`MapPickBanStatus.Owner`, which the admin page's Pick/Ban shows), `MapPickBanManager`'s `ChoiceMade` and `SessionFinished`, and `MapPickBanWebhooks` (knowledge-base doc 06, "Map pick/ban", and doc 09, "Service API"), rewritten rather than ported. The owner's API model (`ServiceTokenOwnerModel`, `owner`) is now one for events, prompts and sessions (decided), and so is the owner record of events and sessions (`ServiceTokenOwner`). How it differs from the branch:
  - A token sees and aborts only the sessions it started, and gets only their webhooks, as with events and prompts; an admin's or another token's session is a 404, as if there were none. On the branch any token read and aborted any session, an admin's included. Admins still see and abort every session. A captain in another session in progress is refused, whoever started it.
  - A webhook for every turn and one for the end (decided, where the branch sent one for a completion only): `mapPickBan.choice` for each ban and pick, the random ones included, with which choice it is (`choiceIndex`), its `timestamp` when the choice was made; and `mapPickBan.finished` when the session is completed or aborted, by the token or an admin, its `timestamp` when it finished. The last turn sends both. Each has the session as the service API shows it, its id included; the branch's payload had the captains' ids and the maps, and no session id. The manager raises them after releasing its lock. They go to the owner's URL (P5), not to a URL the start request gives, and an admin's session sends none. A lost one is made up for by reading the session, for a day after it finished (P7a); on the branch a session was gone once it ended.
  - The routes are the admin API's (P7a) with its models, and named after them (decided: `/api/service/mapPickBan`, the `MapPickBan` scope and `mapPickBan.*` webhooks, not the branch's `/api/service/draft/maps`): the token's sessions (`GET`, added: the branch had no list), what a new one may have (`GET /settings`, added, with the maps' names), one, start (the pool may be left out for the default, and a time for a turn given) and abort (`POST /{id}/abort`, the branch's was a `DELETE`), each answered with the session (the branch answered the id to a start, nothing to an abort, and to a read only the step count of a session in progress), and the refusals as the admin API's 400, 404 and 409 with a `ServiceApiErrorModel` (the branch answered 400 to every refused start).
  - On the admin page's form, `MapPickBan` brings `Players` with it, as `Events` and `Prompts` do.
  - Left open: nothing in B9.

**P8. Tournament registration (`Tournament` bot).** Done: on `master` as `TournamentManager` (an instance in the container, the tournament stored as `MiscDao.TournamentEntry`), `TournamentBot`, `TournamentCalls` and `TournamentWebhooks`, the admin API's `TournamentController` and the admin page's Tournament, and `ServiceApiTournamentController` (the `Tournament` scope, routes under `/api/service/tournament`) (knowledge-base doc 06, "Tournament registration", and doc 09, "Service API"), rewritten rather than ported. How it differs from the branch:
  - Registrations live outside the lobby (decided, question 7): the lobby stores no teams and keeps no team state. Each command is a call to the tournament's service (`WebhookSender.CallAsync`): signed and enveloped as a webhook, sent once, and answered. A 2xx with a JSON object body is done, with the service's message if it gives one; a 4xx with a message is refused, for that reason; anything else, no answer or no webhook is "the organizers could not be reached". The bot whispers which to the player, so a captain is told they are registered only when the service took the registration (D7). On the branch a confirmed roster was POSTed fire-and-forget, and the captain told they were registered whatever happened to it.
  - The commands are `register <team name>`, `add-player` and `remove-player` with up to 10 players each, `status` and `withdraw` (decided); the branch had `register` only, with an interactive picker over the captain's friends list (`TournamentRegistrationSession`, dropped, with its snapshot of the tournament: L9). The lobby checks only the team name's length, that the players exist and, to add, that each is the sender's accepted friend, not blocked: not everyone online, as `AllOnlineAreFriends` made the branch's friends (L9). Duplicate registrations, team sizes, whether registration is open, and teammates' consent (which the service can ask with prompts, P6b) are the service's.
  - A player has one command with the organizers at a time, and the call goes off the receive loop.
  - The bot is reached by its name, typed in any case, as `Confirm` and `Maps` are: `ChatManager` sends a whisper to a bot's name to the bot, with the sprite or without, and to no player (D12). That landed on `master` first, with the bots registering themselves (`IChatBotPlatform.RegisterBot`). `tournament` is a banned username.
  - The lobby keeps the tournament's id (a GUID it makes: the branch's caller-chosen `tournamentId` is dropped), name, creation time and creator only: no summary, team size, open/closed switch or webhook URLs (decided). Its commands go to the creating token's webhook URL (P5), and a create is refused while the token has none. The branch stored three URLs, two of them never called.
  - Created by a service on the service API, or by an admin to try the bot out (decided): the lobby takes an admin's tournament's commands itself, and logs them. One tournament at a time; renamed, and ended, which deletes it (the branch had no way to clear it). The admin routes are under `/api/admin/tournament`: the list, one, create, rename (`PUT /{id}`) and end (`POST /{id}/end`), each answered with the tournament; the branch's `PUT` replaced the tournament. The service routes are the admin API's, owner only (decided), as with events, prompts and sessions; on the branch any token read and replaced the tournament.
  - `tournament.ended` goes to the owner when the tournament is ended, by the token or an admin. The OpenAPI description gives the calls' contract (handle before answering, the JSON object, expect repeats) apart from the webhooks' (decided).
  - On the admin page's form, `Tournament` brings `Players`, `Events`, `Prompts` and `MapPickBan` (decided).
  - Left open: three items in B9 in `docs/knowledge-base/12-design-assessment.md`, "Service API and webhooks": the implied scopes, given on the admin page only; a tournament that outlives its owner's token; calls not limited.

### Dependencies

```
master ─┬─ P1  admin controls for blocks (done)
        ├─ P7a pick/ban registry, timeout ─────────────────┐
        ├─ P2  lobby-ready ─┬─ P6a prompts ────────────────┼──┐
        │                   └─ P3a events ─┬─ P3b (closed) │  │
        └─ P4  service API ── P5 webhooks ─┐ │             │  │
                                           ├─ P3c (P3a) ───┘  │
                                           ├─ P7b (P7a) ──────┘
                                           ├─ P6b (P6a)
                                           └─ P8  (done)
```

The left half (P1, P2, P3a, P6a, P7a) works from the admin panel alone. The right half is the integration with external tournament software. Every part is done; P3b is closed, not ported.

### Order

P1 (done) → P2 (done) → P3a (done) → P4 (done) → P5 (done) → P3c (done) → P6a (done) → P6b (done) → P7a (done) → P7b (done) → P8 (done). P3b is closed: the usual reconnect does.

P4 and P5 come before the first service API feature. P8 is last because it depends most on external software and has the most open design. If driving the lobby from external software is the near-term goal, P4 and P5 move to the front; the rest of the order stays.

### Rules for every part

- **Complete when it lands:** its findings fixed, tests, a knowledge-base entry, and anything left open recorded in B9 (`docs/knowledge-base/12-design-assessment.md`).
- **Inert unless configured or used**, as decision 8 in doc 12 requires.
- **New managers are instance classes in the container**, not static classes with `Initialize`, so `StaticStateRatchetTest` gets no new allowlist entries.
- **Untangle the shared code while splitting:**
  - `ServiceController` borrows `TournamentAdminController`'s event models and `ParseEventTeam`. On `master` the event models and parsing are `MatchEventController`'s; the service API's events (P3c) take them from there.
  - `ServiceApiServer` maps every route in one method. On `master` each feature has a `ServiceApi*Controller` that maps its own routes (`MapRoutes`, called from `ServiceApiServer.ConfigureApp`) under a `ServiceScope` it adds (P3c `Events`, P6b `Prompts`, P7b `MapPickBan`, P8 `Tournament`), with OpenAPI summaries and refusals as `ServiceApiErrorModel`.
  - `DebugPage.tsx` holds events, prompts, pick/ban and the tournament in one page; each part brings its own page and its own functions in `Evos.ts`.
- **The TypeScript 4.9 → 5.9 upgrade (L8)** is needed by no feature. Land it alone with a clean `npm install` check, or drop it.
- **The branch is frozen; it is not rebased any more** (decided after P3c). Each part is written fresh on `master` from the branch as it is (`git show tournaments:<file>`), so the branch need not build on `master`: P4, P5 and P3c were ported that way. A rebase would have to drop or unmap code still to be ported, such as `ServiceController`'s routes for prompts, pick/ban and the tournament, whose requests name webhook URLs that `master` does not allow, and so decide parts of P6b, P7b and P8 early. Frozen, the branch builds and runs as it is, its bots included. Nothing is left to port; `git diff master...tournaments` shows the whole branch.
  - Code on the branch that `master` replaced is still there, with the defects `master`'s parts fixed: the event code (P3a and P3c: the manager, the admin and service endpoints, the events part of `DebugPage.tsx`, the pickers, the `Evos.ts` event functions, `MatchEventManagerTest`), the service API foundation (P4: `ServiceApiServer`, `ServiceApiAuthMiddleware`, `ServiceTokenController`, the token DAOs, its `EvosAuth` and config changes, `ServiceTokensPage`, `ServiceApiAuthMiddlewareTest`) the prompts (P6a and P6b: the manager and its webhook, the DAOs, the admin endpoints, `ServiceController`'s prompt routes, the prompts part of `DebugPage.tsx`, the `Evos.ts` prompt functions, `ConfirmationPromptMongoDaoTest`), the pick/ban code (P7a and P7b: `MapPickBanSession`'s registry and `Abort`, `TournamentAdminController`'s pick/ban endpoints, `ServiceController`'s pick/ban routes and their webhook, the pick/ban part of `DebugPage.tsx`, the `Evos.ts` pick/ban functions) and the webhook URLs (P5: the `webhookUrl` request fields, `ConfirmationPrompt.webhookUrl`, the tournament entry's three URLs). Read it for what a remaining part needs, not as the design to follow.

## Definite bugs

None left: each was fixed on the way to `master`.

## Likely bugs and robustness

### L2. Events and blocks are in memory only (Confirmed)

`master`'s `MatchEventManager` keeps its events in memory, as `GameTypeAvailabilityManager` keeps its blocks, and the branch adds the `OnMatchResult` webhook closures. A lobby restart loses events, their matches, webhook callbacks, admin-created blocks and, on `master`, the webhooks still pending (P5). A finished event is dropped a day after it finished.

Decided: in memory is acceptable for now. Persisting events, and with them blocks, is a feature for later.

### L8. Admin UI

`typescript ^5.9.3` with `react-scripts ^5.0.1` (peer range `^3.2.1 || ^4`) will probably break a clean `npm install` without `--legacy-peer-deps`. **Unverified**: not run.

## Security

### What looked sound

All new admin routes require the `api_admin` policy (the tournament GET uses `api_readonly`). The service tokens' design (a random secret of each token's own combined with the server key, HS512 only, the token looked up on every request) went to `master` with P4.

## Missing features

- Activation announcements through MOTD / popup are commented out in `ActivateEvent` (`PopupSeen` on `MatchEvent` is unused).
- Admin-created events cannot have a webhook: `TournamentAdminController.CreateEvent` ignores `CreateEventModel.webhookUrl`. On `master` they send none either (decided, P3c): an event's webhooks go only to the service token that created it.
- The branch's tests cover the prompt DAO and two auth-middleware cases. On `master`, `GameTypeAvailabilityManagerTest` and `GameTypeBlockControllerTest` cover the blocks, `MatchEventManagerTest`, `MatchEventControllerTest` and `ServiceApiEventControllerTest` the events, `ServiceTokenManagerTest`, `ServiceTokenControllerTest`, `ServiceApiLobbyControllerTest` and `ServiceApiServerTest` the service API, and `ServiceWebhooksTest`, `WebhookSenderTest`, `HttpWebhookTransportTest`, `MatchEventWebhooksTest` and `ConfirmationPromptWebhooksTest` its webhooks, and `ConfirmationPromptDaoTest`, `ConfirmationPromptManagerTest`, `ConfirmationPromptControllerTest` and `ServiceApiPromptControllerTest` the prompts, `MapPickBanManagerTest`, `MapPickBanControllerTest`, `ServiceApiMapPickBanControllerTest` and `MapPickBanWebhooksTest` the `Maps` bot, and `ChatModuleTest`, `MiscDaoTest`, `TournamentManagerTest`, `TournamentBotTest`, `TournamentCallsTest`, `TournamentControllerTest`, `ServiceApiTournamentControllerTest` and `TournamentWebhooksTest` the `Tournament` bot and its routing.
- The branch has no docs. Knowledge-base doc 05 on `master` describes the per-player blocks and match events, doc 06 the `Confirm`, `Maps` and `Tournament` bots, and doc 09 the service API.

## Things checked and found fine

Do not re-investigate these unless the code has changed.

- `GameTypeAvailabilityManager.BuildQueueStatus` sets `IsActive` on the objects from `GameModeManager.GetGameTypeAvailabilities()`. That method builds fresh `GameTypeAvailability` objects on every call, so one player's block does not leak to others. The `SubTypes` lists are shared but not mutated there.
- `Game.FillTeam` indexing `playerData.SelectedCharacters[i+1]` is in range because `NumControlledCharacters` is `SelectedCharacters.Count`.
- For queue games, `Matchmaker.Team` builds `SelectedCharacters` from the account at match time (`GetLastCharacters`, padded with `PendingWillFill`), and `Game.FillTeam` takes a character for a proxy only if it is playable (`FillTeamTest`). Queue players get neither stale picks nor `PendingWillFill` proxies.
- `MatchmakingQueue` shuffles the teams before calling `StartGameAsync`, which does not shuffle; the event manager calls it (on `master`, `StartGame`) directly, so its captain order is kept.
- `Game` skips `MatchmakingManager.OnGameEnded` when `SkipEloUpdate` is set, and that call only updates Elo (`MatchmakingQueue.OnGameEnded` → `Elo.OnGameEnded`), so nothing else is skipped. The match history still records the game, on `master` as an unrated one.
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
  3. Webhook policy: allow-list per deployment, per token, or none (S1), and whether to sign payloads (S2). Decided (P5): one URL per token, set by an admin, and Standard Webhooks signatures with a key per token.
  4. Should `StartMatch` stay blocking, or return once the game is created? Decided (P3a): it answers once the game has taken the players in, refusing at once whatever is known then; a later failure shows in the event's matches, which a service reads through the service API or gets in an `event.match.ended` webhook (P3c).
  5. What should signal "lobby ready" instead of `PricesRequest` (L4)? Decided: the lobby, once `LoginModule` has sent `LobbyServerReadyNotification` (P2).
  6. Which comes first: events run from the admin panel, or driving the lobby from external software? It decides where P4 and P5 go in the merge order. Decided: the admin panel first (P3a), then the service API (P4).
  7. Should the lobby store tournament registrations itself (P8)? Decided: no. Each command is a call to the tournament's service, which keeps the teams and answers it.
