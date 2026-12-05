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
  edit, lift (`/api/admin/player/gameTypeBlocks`, GET/POST/PUT/DELETE). Tournament controller
  sets them before an event, so that a player does not start or join something by mistake.
  Admins can add, modify, and lift blocks in case something goes wrong. Adding a source
  the player has a block from is a 409 and editing or lifting a block that is gone a 404,
  each with a message for the admin, whose list may be stale. The profile page's Blocks card
  (`controls/GameTypeBlocks.tsx`) uses it: an Edit dialog for a listed block, a confirmation
  before a lift, and the list reloaded after every change, refused or not.
- `XMLResult.cs` — XML responses for game-client-facing bits.

`ApiAuthMiddleware` + `EvosAuth.Context` separate token audiences; `LogRedaction` keeps
secrets out of request logs.

Each API server has a container of its own, which hands out the lobby's singletons
(`LobbyServices.AddLobbyServicesFrom`, never a second `AddLobbyServices`): the managers'
interfaces, the twelve DAOs, `TimeProvider`. A handler takes them as parameters, static or
not (`StatusController.GetStatus(IServerPool, IGameRegistry, ISessionRegistry, ...)`,
`UserApiServer.PlayerInfo(handle, AccountDao, ISessionRegistry)`), and a test calls it
with services of its own (`StatusControllerTest`, `GameTypeBlockControllerTest`). `GameServerKeyController` takes the key
manager that way but still reads one DAO through `DB.Get()`; `AdminController`,
`MatchController` and `ModerationController` still use the statics.

## Admin web UI (`evos.admin/`)

Create-React-App TypeScript app (MUI v7, axios, react-auth-kit). Pages under
`src/components/pages` (dashboard, users, penalties, registration codes, server keys,
shutdown control...); API client in `src/lib`. Static game imagery under `public/img`.
Deployed separately; talks to the Admin API.

## Metrics

Prometheus metrics are embedded throughout via static `Metrics.CreateGauge/Summary`
(`SessionManager`, `GameManager`, `LobbyServerProtocol`, `MetricsUtils`), plus a
`KestrelMetricServer` on `MetricsPort` (1234). The gauges that are refreshed before each
scrape (lobby size and client branches, running games, queue sizes) are set by the
services' `CollectMetrics()`, which `LobbyMetrics.Register` hooks up once at startup for
the container's instances.
