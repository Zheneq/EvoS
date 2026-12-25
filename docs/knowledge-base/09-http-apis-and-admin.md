# 09 – HTTP APIs & Admin

## API servers (`LobbyServer2/ApiServer/`)

`ApiServer` (abstract) builds a Kestrel host with JWT auth
(`EvosSecurityTokenValidator`, keys from settings.yaml, unless a server reads tokens of its
own: `ConfigureAuthentication`), request-body buffering for logging, Prometheus, and log4net
level translation. It leaves log4net's configuration to the lobby, which has read the same
file, so that a server built in a test does not detach the tests' appenders. Three concrete
servers started from `CentralServer.Init`, each off while its key is empty. `Init` starts a
server on its port; `Build` (internal) only builds it, and a test starts it on a port of its
own (`ServiceApiServerTest`).

| Server | Port (default) | Auth context | Consumers |
|--------|----------------|--------------|-----------|
| `AdminApiServer` | 3001 | `ADMIN_API` JWT (login via account with admin rights) | `evos.admin` React UI |
| `UserApiServer` | 3002 | `USER_API` JWT | launcher/website: login, ticket issuing (`AuthTicket` for the game client), account self-service |
| `ServiceApiServer` | 3003 | `SERVICE_API`: service tokens (below) | external software, such as a tournament's |

Endpoints are defined as static minimal-API style controller classes:

- `StatusController` — lobby status, online players, queues, servers, games (also the
  public status feed used by community sites).
- `AdminController` — pause queue, scheduled shutdown (`PendingShutdownType`), stop game (ends
  it with no result via `Game.AdminEndGame`), broadcast (fullscreen popup or chat-only), the
  messages of the day, the proxy config reload; `ValidateAdmin`, which every admin handler
  calls.
- `PlayerController` — finding players and their details, penalties (ban/mute), clearing a queue
  penalty, VIP, whispers, admin messages, temporary passwords.
- `RegistrationController` — registration codes, and the username requests made on Discord.
- `ModerationController` — reported chat history, user feedback browsing.
- `MatchController` — match history/details/freelancer stats models (large response models).
- `GameServerKeyController` — approve/decline/revoke game-server keys (doc 04).
- `GameTypeBlockController` — a player's blocks (doc 05, "Per-player blocks"): list, add,
  edit, lift (`/api/admin/player/gameTypeBlocks`, GET/POST/PUT/DELETE). Match events set
  them, so that a player does not start or join something by mistake, and admins can set
  them before an event; admins can add, modify, and lift any block in case something goes wrong. Adding a source
  the player has a block from is a 409 and editing or lifting a block that is gone a 404,
  each with a message for the admin, whose list may be stale. The profile page's Blocks card
  (`controls/GameTypeBlocks.tsx`) uses it: an Edit dialog for a listed block, a confirmation
  before a lift, and the list reloaded after every change, refused or not.
- `MatchEventController` — match events (doc 05, "Match events"), all under `/api/admin/event`:
  list (GET), one (GET `/{id}`), the sub types an event can be played as with their team
  sizes, character counts and active maps (GET `/subTypes`; each map's `name` in the game and
  `displayName`, `MapModel`, as in the map pick/ban routes), create
  (POST: name, sub type, the two teams, each player an account id and optional characters by
  their exact `CharacterType` names), and POST `/{id}/activate`, `/{id}/start` (an optional
  map, empty for one from the pool), `/{id}/complete`, `/{id}/cancel`. Each answers with the
  event as it is after it: its state, the teams with the sub type each player plays, its
  matches with their outcome, or their status and score while played, and the service token
  that created it (`owner`, its id and name), if one did. The manager's refusals
  are a 400 for a wrong request, a 404 for no such event and a 409 for the rest (the event's
  state, a player busy or offline, no game server free), with a body of a `message` and the
  kind of refusal (`error`, `MatchEventError`). The admin page's Events (`/events`, "Admin web
  UI" below) uses it in its Match events section (`controls/MatchEventsSection.tsx`), with
  `controls/PlayerPicker.tsx` (online players, a search by handle, or an account id) and
  `controls/CharacterPicker.tsx` (playable characters only): a form for a new event that shows
  when each team fills its sub type, the events, a service's event with its token's name (a
  link to the Service Tokens page, the token's id on hover), the actions the event's state
  allows (completing and cancelling confirmed first, the confirmation saying which service
  created the event and may be running it), a map picked from the sub type's pool for a
  start, and the event replaced by the answer to each action, or the list reloaded after a
  refusal.
- `ConfirmationPromptController` — the `Confirm` bot's prompts (doc 06, "Confirmation
  prompts"), under `/api/admin/prompt`: list (GET; the pending ones and the ones finished
  in the last day, newest first), one (GET `/{id}`), what a new one may have and has by
  default (GET `/settings`: the longest text, and the default, shortest and longest
  lifetime in minutes), create (POST: the player's `accountId`, `text`, and
  `lifetimeMinutes` or none for the default) and cancel (POST `/{id}/cancel`). Each but
  `/settings` answers with the prompt: its player and creator with their handles (or, for a
  service's prompt, its token's id and name, `owner`), the text, its state by name, when it
  was created, expires and finished. Admins see and cancel every prompt, the services'
  included. Refusals are a 400 for a wrong request or an unknown player, a 404 for no such
  prompt (or one finished more than a day ago) and a 409 for one finished already, with the
  kind in `error` (`ConfirmationPromptError`). The admin page's Events uses it in its Prompts
  section (`controls/PromptsSection.tsx`): a form for a new prompt (a `PlayerPicker`, the
  question with its length, the lifetime as a number of minutes, hours or days, set to the
  default), which keeps the player and the lifetime for the next one; the prompts, with their
  state, a pending prompt's player marked offline, a service's prompt with its token's name
  (a link to the Service Tokens page, the token's id on hover), and Cancel, confirmed first
  (the confirmation saying which service created the prompt and may be waiting for the
  answer).
- `MapPickBanController` — the `Maps` bot's sessions (doc 06, "Map pick/ban"), under
  `/api/admin/mapPickBan`: list (GET; the ones in progress and the ones finished in the last
  day, newest first), one (GET `/{id}`), what a new one may have and has by default (GET
  `/settings`: the map counts, the pool size, the default pool, every map a pool may have,
  and the default, shortest and longest time for a turn in seconds), start (POST:
  `captainAAccountId`, `captainBAccountId`, `pickCount`, and `maps`, the pool's map names, and
  `stepTimeSeconds`, each none for the default) and abort (POST `/{id}/abort`). Each but
  `/settings` answers with the session: its captains and the admin who started it with their
  handles (or, for a service's session, its token's id and name, `owner`), the map count,
  the pool, the time for a turn, its state by name, the bans and picks so far in order (each
  with its captain, its map, whether it was made at random and when), whose turn it is, to do
  what and until when (none once finished), the maps of the match once completed, and when it
  started and finished. A map is its `name` in the game and `displayName` (`MapModel`, as the
  events' sub types have). Admins see and abort every session, the services' included.
  Refusals are a 400 for a wrong request or an unknown player, a 404 for no such session (or
  one finished more than a day ago) and a 409 for a captain offline or in another session or
  a session finished already, with the kind in `error` (`MapPickBanError`). The admin page's
  Events uses it in its Pick/Ban section (`controls/MapPickBanSection.tsx`): a form for a new
  session (two `PlayerPicker`s, marking a captain not online and one picked twice, the map
  count with its order of turns, the pool as the maps to toggle, set to the default, and the
  seconds for a turn), which keeps all but the captains for the next one; the sessions, with
  each captain's turn and its time left counting down, a captain of a session in progress
  marked offline, the bans and picks (the random ones marked) with the maps left,
  the maps of the match with who picked each, a service's session with its token's name (a
  link to the Service Tokens page, the token's id on hover), and Abort, confirmed first (the
  confirmation saying which service started the session and may be waiting for the maps).
- `TournamentController` — the tournament the `Tournament` bot takes commands for (doc 06,
  "Tournament registration"), under `/api/admin/tournament`: the tournament (GET;
  `tournaments`, a list of one at most), one (GET `/{id}`), create (POST: `name`; an
  admin's, to try the bot out), rename (PUT `/{id}`: `name`) and end (POST `/{id}/end`,
  answered with the tournament as it was). Each answers with the tournament: its id, name,
  when it was created, and the admin who created it with their handle or, for a service's,
  its token's id and name (`owner`). Admins see, rename and end either kind. Refusals are a
  400 for no name or one too long, a 404 for no such tournament and a 409 while one exists,
  with the kind in `error` (`TournamentError`). The admin page's Events uses it in its
  Tournament section (`controls/TournamentSection.tsx`): with none, a form for a tryout
  tournament, which says that the lobby takes its commands itself; with one, its name (a
  tryout marked), when and by whom it was created (a service's with its token's name, a link
  to the Service Tokens page, the token's id on hover), Rename in place, and End, confirmed
  first (for a service's, saying that the service is told and its players' commands stop
  reaching it).
- `ServiceTokenController` — the service API's tokens (below), under
  `/api/admin/service/token`: list (GET; with every scope there is and the longest
  lifetime, for the form, and each token's webhook URL), create (POST: name, optional
  description, scopes by their exact names, renewable, lifetime in days or none for the
  longest, an optional webhook URL; answers the token and its JWT, which is not shown again,
  and its webhook secret if it has a URL, not shown again either), revoke (POST
  `/{id}/revoke`; a revoked token stays listed), and its webhook (PUT `/{id}/webhook`,
  `webhookUrl`: sets or changes it and answers the token with a new webhook secret, even
  for the same URL; none or empty clears it). Refusals are a 400 for a wrong request (a
  webhook URL not allowed included), a 404 for no such token and a 409 for one revoked
  already, with the kind in `error` (`ServiceTokenError`). Its log lines say a webhook was
  set or cleared, never its URL. The admin page's Service Tokens
  (`pages/ServiceTokensPage.tsx`, `/service-tokens`) uses it: a form for a new token (which
  ticks and locks the scopes a ticked one brings with it; Scopes, below),
  the JWT and the webhook secret in a dialog that only its Done button closes, and the tokens
  with their status, webhook URL, creator, expiry and renewals. An active token's row
  has Revoke, confirmed first, and Webhook: a dialog that sets, changes or clears the URL,
  says that the receiver needs the new secret, and then shows it once, closable only by
  Done.
- `XMLResult.cs` — XML responses for game-client-facing bits.

`ApiAuthMiddleware` + `EvosAuth.Context` separate token audiences; `LogRedaction` keeps
secrets out of request logs.

Each API server has a container of its own, which hands out the lobby's singletons
(`LobbyServices.AddLobbyServicesFrom`, never a second `AddLobbyServices`): the managers and
their interfaces, the DAOs, `TimeProvider`. A handler takes them as parameters, static or
not (`StatusController.GetStatus(IServerPool, IGameRegistry, ISessionRegistry, ...)`,
`UserApiServer.PlayerInfo(handle, AccountDao, ISessionRegistry)`), and a test calls it
with services of its own (`StatusControllerTest`, `GameTypeBlockControllerTest`,
`MatchEventControllerTest`, `ConfirmationPromptControllerTest`, `MapPickBanControllerTest`,
`TournamentControllerTest`, `ServiceTokenControllerTest`, `ServiceApiLobbyControllerTest`,
`PlayerControllerTest`). `ApiServerRoutesTest` checks that each service a handler takes is in the
container. Still static: `LoginManager`, and handles looked up through
`LobbyServerUtils.GetHandle`.

## Service API (`ServiceApiServer`)

For external software, such as a tournament's, on `ServiceApiPort`; off until `ServiceApiKey`
is set. Its OpenAPI document (`/openapi/v1.json`), whose description has the contract of
webhooks and calls (`ServiceApiWebhookController.Description`), and the reference page over
it (`/scalar/v1`, Scalar's script served from the lobby, its CDN fonts off) are open to
anyone: they show the routes, not data. Every other route takes a service token. The
document shows each `teamB` as a list of anything, a fault of the library that writes it,
and its description says so (`ServiceApiServer.Introduction`; doc 12, B9).

**Tokens** (`ServiceTokenManager`, a container singleton over `ServiceTokenDao`, doc 07). An
admin creates one with a name, the scopes it needs, whether it is renewable, and a lifetime of
1 to `ServiceTokenLifetimeDays` days (the longest by default). Its JWT (`EvosAuth`, doc 02)
holds its id and name and is signed with `ServiceApiKey`, which the manager holds and passes,
and the token's own random secret; the lobby keeps the secret, not the JWT. While the service
API is off, creating a token is refused (`InvalidRequest`): its JWT would work nowhere, and
not once a key is set either. Each request looks the token up, so a revoked or
expired one is refused at once; the JWT's lifetime is checked against the manager's clock, as
the record's is. The manager's refusals are kinds of their own (`ServiceTokenError`).

**Renewal** (`POST /api/service/token/renew`), for a token created renewable only: the token
gets a new secret and a new JWT, which is answered once, and lasts its lifetime from then on
(never longer than tokens may last now). It keeps its id, name and scopes, so revoking it ends
it however often it was renewed. The new secret is written only if the token still has the one
the request was made with and is not revoked, in one write: of two renewals with the same JWT
one is refused (`Superseded`, 409), and every JWT issued before stops working. A lost answer
leaves the service without a working JWT until an admin creates it a new token.

**Scopes** (`ServiceScope`, in `EvoS.Framework`, stored by name): one per feature, chosen at
creation and fixed for the token's life. `ServiceApiAuthenticationHandler` (scheme
`ServiceToken`) makes the token the request's user, with a `scope` claim per scope.
`ServiceApiAuthorization` gives each scope a policy, which a feature's routes take with
`RequireScope`; a route that says nothing takes any valid token (the fallback policy), so a
forgotten scope does not open a route to anyone. No valid token is a 401 (`WWW-Authenticate:
Bearer`), a token without the route's scope a 403. A feature that adds routes adds its scope.
`Events`, `Prompts` and `MapPickBan` bring `Players` with them, and `Tournament` brings all
four, on the admin page only: its form ticks and locks them while one that brings them is
ticked (`IMPLIED_SCOPES`, one level deep). A token with one uses them anyway: the answers of
events, prompts and sessions show the players' handles, and creating one tells which
account ids exist; a tournament's service runs its matches as events, asks its players with
prompts and has its maps picked. The backend does not enforce it:
`ServiceTokenManager.Create` takes any known scopes, so a token created over the admin API
with one of them alone lacks the routes it brings (doc 12, B9).

**Routes.** Each feature's controller maps its own (`MapRoutes`) with its OpenAPI summary and
description; a refusal's body is a `ServiceApiErrorModel` (`message`, and the kind in `error`).

- `ServiceApiTokenController`, any token: the calling token (GET `/api/service/token`: its
  name, scopes, expiry, whether renewable, and its webhook's host and port, `webhookHost`,
  never the URL) and its renewal (above; 403 `NotRenewable`, 409 `Superseded`).
- `ServiceApiLobbyController`: the lobby's status (GET `/api/service/lobby/status`, the
  public status of the user API; `LobbyStatus`); players as that status shows them
  (`Players`): by handle (GET `/api/service/player?handle=`, found by the user name before
  `#` as the lobby finds players, the number after it not checked), by account id (GET
  `/api/service/player/{accountId}`), 404 `NotFound` for none, and up to 100 at once (POST
  `/api/service/player/batch`, in the order asked, an unknown id left out; 400
  `InvalidRequest` for none or too many).
- `ServiceApiEventController` (`Events`): match events (doc 05, "Match events") under
  `/api/service/event`, the admin API's routes with its models and answers
  (`MatchEventController`, above): the token's events (GET), the sub types (GET
  `/subTypes`), one (GET `/{id}`), create (POST) and POST `/{id}/activate`, `/{id}/start`,
  `/{id}/complete`, `/{id}/cancel`. An event the token creates is its own (`owner`), and the
  token sees and runs only its own: an admin's or another token's event is a 404
  `NotFound`, as if there were none, and is left alone. The owner is fixed for the event's
  life, so the controller checks it on the event's status before the manager acts. The
  manager's refusals are the admin API's 400, 404 and 409 with a `ServiceApiErrorModel`. Each
  change is logged with the token's id and name.
- `ServiceApiPromptController` (`Prompts`): confirmation prompts (doc 06, "Confirmation
  prompts") under `/api/service/prompt`, the admin API's routes with its models and answers
  (`ConfirmationPromptController`, above) but `/settings`, whose limits the create route's
  description gives: the token's prompts (GET; pending and finished in the last day, newest
  first), one (GET `/{id}`), create (POST) and cancel (POST `/{id}/cancel`). As with events,
  a prompt the token creates is its own (`owner`), the token sees and cancels only its own
  (an admin's or another token's prompt is a 404 `NotFound`, and is left alone), and the
  controller checks the owner, fixed for the prompt's life, before the manager acts. The
  list is the manager's of the token's prompts only, filtered in the database (doc 07). The
  manager's refusals are the admin API's 400, 404 and 409 with a `ServiceApiErrorModel`,
  and a creation over the token's caps of pending prompts (doc 06) is a 409 too
  (`TooManyPendingForPlayer`, `TooManyPending`), which the create route's description gives
  with their defaults. Each creation and cancellation is logged with the token's id and
  name.
- `ServiceApiMapPickBanController` (`MapPickBan`): map pick/ban sessions (doc 06, "Map
  pick/ban") under `/api/service/mapPickBan`, the admin API's routes with its models and
  answers (`MapPickBanController`, above): the token's sessions (GET; in progress and
  finished in the last day, newest first), what a new one may have (GET `/settings`, the
  maps' names included), one (GET `/{id}`), start (POST) and abort (POST `/{id}/abort`). As
  with events and prompts, a session the token starts is its own (`owner`), the token sees
  and aborts only its own (an admin's or another token's session is a 404 `NotFound`, and
  is left alone), and the controller checks the owner, fixed for the session's life, before
  the manager acts. A captain in another session in progress is refused (`CaptainBusy`),
  whoever started it. The manager's refusals are the admin API's 400, 404 and 409 with a
  `ServiceApiErrorModel`. Each start and abort is logged with the token's id and name.
- `ServiceApiTournamentController` (`Tournament`): the tournament (doc 06, "Tournament
  registration") under `/api/service/tournament`, the admin API's routes with its models and
  answers (`TournamentController`, above): the token's tournament (GET; a list of one at
  most), one (GET `/{id}`), create (POST), rename (PUT `/{id}`) and end (POST `/{id}/end`).
  As with events, a tournament the token creates is its own (`owner`), the token sees and
  changes only its own (an admin's or another token's is a 404 `NotFound`, and is left
  alone), and the controller checks the owner, fixed for the tournament's life, before the
  manager acts. Creating one is refused while any tournament exists (409
  `TournamentExists`, not saying whose) and for a token without a webhook URL (409
  `NoWebhook`), as the tournament's commands go there as calls (below). Each change is
  logged with the token's id and name.
- `ServiceApiWebhookController`, any token: a ping to the caller's receiver (POST
  `/api/service/webhook/ping`, below).

**Webhooks** (`ServiceWebhooks`, `WebhookSender`). The lobby sends a token's webhooks and
calls to the one URL an admin set on it (`ServiceTokenController`, above). No service API
request names a URL, so a token's holder cannot make the lobby POST anywhere else. The URL
(`ServiceWebhooks.ValidateUrl`) is absolute, without user info or a fragment, at most 2048
characters, and `https`, or `http` to this machine only: to `localhost` or a loopback IP
literal (127.0.0.0/8, `::1`), not to a name that resolves to one, which could change
between the check and a send. It is stored as parsed (`Uri.AbsoluteUri`), so the admin
sees what is used, and checked again before each send. A webhook needs `ServiceApiKey`:
while the service API is off, setting one is refused (`InvalidRequest`) and none is sent.

**Signing**, as Standard Webhooks (standardwebhooks.com) has it: `webhook-id` (`msg_…`,
the same on each attempt), `webhook-timestamp` (each attempt's, Unix seconds) and
`webhook-signature: v1,<base64 HMAC-SHA256(key, "{id}.{timestamp}.{body}")>`. A token's
key is an HMAC-SHA256 keyed with `ServiceApiKey` of `"webhook:"` and a random salt the
token keeps (doc 07), new each time its URL is set: a database dump alone cannot forge webhooks, and a
renewal, which replaces the token's own secret, leaves the key alone. The admin is shown
the key once, as the webhook secret `whsec_<base64>`, when creating the token or setting
its URL. The service API shows neither the secret nor the URL, so a stolen JWT reveals
neither.

**Delivery.** A feature calls `WebhookSender.Enqueue(tokenId, type, data, happenedAt)` (a
container singleton), which answers the webhook's id, or null if the token is not active or
has no webhook, and returns at once. The body, `{"type", "timestamp", "data"}` in camelCase
with enums by name, is serialized once. Its `timestamp` is when what it tells of happened:
`happenedAt`, or the time of the call without one. A manager that calls it after releasing
its lock passes the time of the change, so that a receiver can order the webhooks by it
however the calls were ordered. The attempts are made on the ticks of
`WebhookDeliveryService`, a `PeriodicService` every second that logs nothing per tick and
starts the due attempts without waiting for them, never on a receive loop (doc 12,
section F). `HttpWebhookTransport` posts with one `HttpClient`: no redirects, cookies or
credentials, 5 s to connect, 10 s to the answer's headers, none of a webhook's answer's body
read.
An attempt without a 2xx answer (a redirect included), or with a timeout or a network
error, is retried after 10 s, 1 min, 5 min, 30 min and 2 h; then the webhook is dropped
with a warning. Each attempt looks the token up: once it is revoked or expired or its
webhook cleared, its pending webhooks are dropped, and after a change of URL the rest go
to the new one, signed with the new key. At most 1000 webhooks are pending per token (the
oldest dropped), 8 attempts at a time and 2 per token, so one dead receiver holds up no
other (four can, doc 12, B9). Pending webhooks are in memory, lost on a restart; delivery is at least once, in no
set order. What a receiver must do (verify the signature over the raw body, refuse an old
timestamp, answer 2xx soon, ignore an id seen before) is in the OpenAPI document's
description.

**Logging.** The sender logs the receiver's host and port (`ServiceWebhooks.LogTarget`, the
host as punycode, so that a look-alike Unicode name shows for what it is), the webhook's
id and type, the token, the attempt and the HTTP status or the error's kind; never the
URL's path or query, which may carry a receiver's secret, the payload, the signature or an
exception's message. The manager logs the host a webhook is set to.

**Ping** (POST `/api/service/webhook/ping`): queues a `ping` webhook (`data`: the token's
id and name) to the caller's receiver and answers 202 with its id (`deliveryId`) before it
is sent, so the answer says nothing about the receiver. While one is pending, its retries
included, it answers that one's id, so a ping after a failed one waits for that one's next
attempt (doc 12, B9). A token without a webhook gets 409 `NoWebhook`.

**Calls** (`WebhookSender.CallAsync(tokenId, type, data)`): a webhook whose answer the
caller waits for, the players' commands for a service's tournament (`TournamentCalls`,
below). It has a webhook's envelope and signature and goes to the same URL, but is sent at
once and once: not queued, not retried, not counted against the queue's bounds. The
transport reads up to 4 KB of its answer (`WebhookRequest.MaxAnswerBytes`; a webhook asks
for none) under one 10 s deadline, which covers the body too, as `HttpClient.Timeout` does
not. The outcome (`WebhookCallResult`) is `Done` for a 2xx whose body is a JSON object,
with its `message` if it has one; `Refused` for a 4xx whose body is a JSON object with a
`message`; `NotReached` for any other answer, none, or no webhook, with the reason. A
message is a string, trimmed and cut at 500 characters (not between the halves of a
surrogate pair); a blank one is none; a UTF-8 byte order mark before the JSON is skipped.
An answer not as a call is answered (a bare 2xx, a 4xx without a message, any other status)
is logged as a warning, no answer or no webhook at Info; the logs name the host and port
only, never the message or the payload. The contract (handle before answering, the JSON
object, expect repeats) is in the OpenAPI document's description, apart from the
webhooks'.

**Types.** Each feature that sends webhooks adds its own types, and decides which tokens
receive them; the OpenAPI document's description lists them. Besides `ping`:

- `event.match.ended` and `event.finished` (`MatchEventWebhooks`, a container singleton that
  listens to `MatchEventManager`'s `MatchEnded` and `EventFinished`, doc 05, "Match events"):
  the end of a match, whichever way it ends (a cancel's `NoResult` and a match called off
  included), with `data` the event as `GET /api/service/event/{id}` shows it (`event`) and
  which of its matches ended (`matchIndex`); and the end of the event, completed or
  cancelled, with the event. The `timestamp` is when the match ended or the event finished.
  They go to the event's owner only; an admin's event sends none, and nothing is sent for an
  owner without a webhook or no longer active (logged at Debug). As they may come in any
  order, an event's `Completed` or `Cancelled`, which are final, tell a receiver that a
  webhook of an earlier state is stale.
- `prompt.finished` (`ConfirmationPromptWebhooks`, a container singleton that listens to
  `ConfirmationPromptManager`'s `PromptFinished`, doc 06, "Confirmation prompts"): a prompt
  was finished, whichever way (confirmed, declined, cancelled by the token or an admin, or
  expired), with `data` the prompt as `GET /api/service/prompt/{id}` shows it (`prompt`), its
  state final. The `timestamp` is when it finished. It goes to the prompt's owner only, as
  the events' do; an admin's prompt sends none. One webhook per prompt, so their order does
  not matter. A lost one is made up for by reading the prompt, for a day after it finished.
- `mapPickBan.choice` and `mapPickBan.finished` (`MapPickBanWebhooks`, a container singleton
  that listens to `MapPickBanManager`'s `ChoiceMade` and `SessionFinished`, doc 06, "Map
  pick/ban"): each ban or pick, the captain's or made at random, with `data` the session as
  `GET /api/service/mapPickBan/{id}` shows it (`session`) and which of its choices was made
  (`choiceIndex`); and the end of the session, completed or aborted (by the token or an
  admin), with the session, the maps of the match in its `result` if it was completed. The
  last turn sends both, each with the session completed. The `timestamp` is when the choice
  was made or the session finished. They go to the session's owner only, as the events' do;
  an admin's session sends none. A session's `Completed` or `Aborted`, which are final, tell
  a receiver that a webhook of an earlier state is stale, and a lost one is made up for by
  reading the session, for a day after it finished.
- `tournament.ended` (`TournamentWebhooks`, a container singleton that listens to
  `TournamentManager`'s `Ended`, doc 06, "Tournament registration"): the tournament was
  ended, by the token or an admin, with `data` the tournament as
  `GET /api/service/tournament/{id}` showed it (`tournament`). The `timestamp` is when it
  ended. It goes to the tournament's owner only; an admin's tournament sends none.

The tournament's calls (`TournamentCalls`, a container singleton, the `ITournamentCalls`
the `Tournament` bot sends through, doc 06) go to its owner only: `tournament.register`
(`teamName`), `tournament.addPlayers` and `tournament.removePlayers` (`players`, the
account id and handle of each), `tournament.status` and `tournament.withdraw`, each with the
`tournament` (id and name) and the `player` who sent the command (account id and handle).

## Admin web UI (`evos.admin/`)

Create-React-App TypeScript app (MUI v7, axios, react-auth-kit). Pages under
`src/components/pages` (dashboard, users, penalties, registration codes, server keys,
events, service tokens, shutdown control...); API client in `src/lib`. Static game imagery
under `public/img`. Deployed separately; talks to the Admin API.

Events (`pages/EventsPage.tsx`, `/events`) holds what tournaments are run with, one section
after another: the tournament, match events, map pick/ban and confirmation prompts
(`controls/*Section.tsx`; each with its controller, above). A section has its title and
description (`generic/SectionHeader.tsx`), and its form for a new one behind a button
(`FormToggle`); a closed form stays mounted, so what was typed in it is kept until the admin
leaves the page. The page has every section read its list again every 5 seconds (pick/ban
captains take a turn in a minute or two), all at once, and on its one Refresh button. It
reads the online players itself, for the sections' player pickers and offline marks.

## Metrics

Prometheus metrics are embedded throughout via static `Metrics.CreateGauge/Summary`
(`SessionManager`, `GameManager`, `LobbyServerProtocol`, `MetricsUtils`), plus a
`KestrelMetricServer` on `MetricsPort` (1234). The gauges that are refreshed before each
scrape (lobby size and client branches, running games, queue sizes) are set by the
services' `CollectMetrics()`, which `LobbyMetrics.Register` hooks up once at startup for
the container's instances.
