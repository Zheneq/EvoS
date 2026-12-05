# 09 – HTTP APIs & Admin

## API servers (`LobbyServer2/ApiServer/`)

`ApiServer` (abstract) builds a Kestrel host with JWT auth
(`EvosSecurityTokenValidator`, keys from settings.yaml), request-body buffering for
logging, Prometheus, and log4net level translation. Two concrete servers started from
`CentralServer.Init`:

| Server | Port (default) | Auth context | Consumers |
|--------|----------------|--------------|-----------|
| `AdminApiServer` | 3001 | `ADMIN_API` JWT (login via account with admin rights) | `evos.admin` React UI |
| `UserApiServer` | 3002 | `USER_API` JWT | launcher/website: login, ticket issuing (`AuthTicket` for the game client), account self-service |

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
- `XMLResult.cs` — XML responses for game-client-facing bits.

`ApiAuthMiddleware` + `EvosAuth.Context` separate token audiences; `LogRedaction` keeps
secrets out of request logs.

Each API server has a container of its own, which hands out the lobby's singletons
(`LobbyServices.AddLobbyServicesFrom`, never a second `AddLobbyServices`): the managers'
interfaces, the twelve DAOs, `TimeProvider`. A handler takes them as parameters, static or
not (`StatusController.GetStatus(IServerPool, IGameRegistry, ISessionRegistry, ...)`,
`UserApiServer.PlayerInfo(handle, AccountDao, ISessionRegistry)`), and a test calls it
with services of its own (`StatusControllerTest`, `GameTypeBlockControllerTest`,
`MatchEventControllerTest`). `GameServerKeyController` takes the key
manager that way but still reads one DAO through `DB.Get()`; `AdminController`,
`MatchController` and `ModerationController` still use the statics.

## Admin web UI (`evos.admin/`)

Create-React-App TypeScript app (MUI v7, axios, react-auth-kit). Pages under
`src/components/pages` (dashboard, users, penalties, registration codes, server keys,
match events, shutdown control...); API client in `src/lib`. Static game imagery under `public/img`.
Deployed separately; talks to the Admin API.

## Metrics

Prometheus metrics are embedded throughout via static `Metrics.CreateGauge/Summary`
(`SessionManager`, `GameManager`, `LobbyServerProtocol`, `MetricsUtils`), plus a
`KestrelMetricServer` on `MetricsPort` (1234). The gauges that are refreshed before each
scrape (lobby size and client branches, running games, queue sizes) are set by the
services' `CollectMetrics()`, which `LobbyMetrics.Register` hooks up once at startup for
the container's instances.
