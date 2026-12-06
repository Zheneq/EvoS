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
  it with no result via `Game.AdminEndGame`), clear queue penalty, broadcast (fullscreen
  popup or chat-only), penalties (ban/mute), VIP, whispers, admin messages, registration
  codes, username-change approvals, map pick/ban, per-user detail batch queries.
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
  sizes, character counts and active maps with display names (GET `/subTypes`), create
  (POST: name, sub type, the two teams, each player an account id and optional characters by
  their exact `CharacterType` names), and POST `/{id}/activate`, `/{id}/start` (an optional
  map, empty for one from the pool), `/{id}/complete`, `/{id}/cancel`. Each answers with the
  event as it is after it: its state, the teams with the sub type each player plays, and its
  matches with their outcome, or their status and score while played. The manager's refusals
  are a 400 for a wrong request, a 404 for no such event and a 409 for the rest (the event's
  state, a player busy or offline, no game server free), with a body of a `message` and the
  kind of refusal (`error`, `MatchEventError`). The admin page's Events (`pages/EventsPage.tsx`,
  `/events`) uses it, with `controls/PlayerPicker.tsx` (online players, a search by handle, or
  an account id) and `controls/CharacterPicker.tsx` (playable characters only): a form for a
  new event that shows when each team fills its sub type, the events read every 10 seconds, the
  actions the event's state allows (completing and cancelling confirmed first), a map picked
  from the sub type's pool for a start, and the event replaced by the answer to each action, or
  the list reloaded after a refusal.
- `ServiceTokenController` — the service API's tokens (below), under
  `/api/admin/service/token`: list (GET; with every scope there is and the longest
  lifetime, for the form), create (POST: name, optional description, scopes by their exact
  names, renewable, lifetime in days or none for the longest; answers the token and its JWT,
  which is not shown again), revoke (POST `/{id}/revoke`; a revoked token stays listed).
  Refusals are a 400 for a wrong request, a 404 for no such token and a 409 for one revoked
  already, with the kind in `error` (`ServiceTokenError`). The admin page's Service Tokens
  (`pages/ServiceTokensPage.tsx`, `/service-tokens`) uses it: a form for a new token, the
  JWT in a dialog that only its Done button closes, and the tokens with their status,
  creator, expiry and renewals; revoking, of an active token only, is confirmed first.
- `XMLResult.cs` — XML responses for game-client-facing bits.

`ApiAuthMiddleware` + `EvosAuth.Context` separate token audiences; `LogRedaction` keeps
secrets out of request logs.

Each API server has a container of its own, which hands out the lobby's singletons
(`LobbyServices.AddLobbyServicesFrom`, never a second `AddLobbyServices`): the managers and
their interfaces, the DAOs, `TimeProvider`. A handler takes them as parameters, static or
not (`StatusController.GetStatus(IServerPool, IGameRegistry, ISessionRegistry, ...)`,
`UserApiServer.PlayerInfo(handle, AccountDao, ISessionRegistry)`), and a test calls it
with services of its own (`StatusControllerTest`, `GameTypeBlockControllerTest`,
`MatchEventControllerTest`, `ServiceTokenControllerTest`, `ServiceApiLobbyControllerTest`).
`GameServerKeyController` takes the key
manager that way but still reads one DAO through `DB.Get()`; `AdminController`,
`MatchController` and `ModerationController` still use the statics.

## Service API (`ServiceApiServer`)

For external software, such as a tournament's, on `ServiceApiPort`; off until `ServiceApiKey`
is set. Its OpenAPI document (`/openapi/v1.json`) and the reference page over it
(`/scalar/v1`, Scalar's script served from the lobby, its CDN fonts off) are open to anyone:
they show the routes, not data. Every other route takes a service token.

**Tokens** (`ServiceTokenManager`, a container singleton over `ServiceTokenDao`, doc 07). An
admin creates one with a name, the scopes it needs, whether it is renewable, and a lifetime of
1 to `ServiceTokenLifetimeDays` days (the longest by default). Its JWT (`EvosAuth`, doc 02)
holds its id and name and is signed with `ServiceApiKey` and the token's own random secret;
the lobby keeps the secret, not the JWT. Each request looks the token up, so a revoked or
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

**Routes.** Each feature's controller maps its own (`MapRoutes`) with its OpenAPI summary and
description; a refusal's body is a `ServiceApiErrorModel` (`message`, and the kind in `error`).

- `ServiceApiTokenController`, any token: the calling token (GET `/api/service/token`: its
  name, scopes, expiry, whether renewable) and its renewal (above; 403 `NotRenewable`, 409
  `Superseded`).
- `ServiceApiLobbyController`: the lobby's status (GET `/api/service/lobby/status`, the
  public status of the user API; `LobbyStatus`); players as that status shows them
  (`Players`): by handle (GET `/api/service/player?handle=`, found by the user name before
  `#` as the lobby finds players, the number after it not checked), by account id (GET
  `/api/service/player/{accountId}`), 404 `NotFound` for none, and up to 100 at once (POST
  `/api/service/player/batch`, in the order asked, an unknown id left out; 400
  `InvalidRequest` for none or too many).

## Admin web UI (`evos.admin/`)

Create-React-App TypeScript app (MUI v7, axios, react-auth-kit). Pages under
`src/components/pages` (dashboard, users, penalties, registration codes, server keys,
match events, service tokens, shutdown control...); API client in `src/lib`. Static game imagery under `public/img`.
Deployed separately; talks to the Admin API.

## Metrics

Prometheus metrics are embedded throughout via static `Metrics.CreateGauge/Summary`
(`SessionManager`, `GameManager`, `LobbyServerProtocol`, `MetricsUtils`), plus a
`KestrelMetricServer` on `MetricsPort` (1234). The gauges that are refreshed before each
scrape (lobby size and client branches, running games, queue sizes) are set by the
services' `CollectMetrics()`, which `LobbyMetrics.Register` hooks up once at startup for
the container's instances.
