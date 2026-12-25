# 01 – System Overview

## Projects (solution `EvoS.sln`)

| Project | Folder | Kind | Role |
|---------|--------|------|------|
| `EvoS.Sandbox` | `EvoS.Sandbox/` | console exe | Composition root. Starts DirectoryServer + CentralServer in one process (`Program.cs`) |
| `EvoS.DirectoryServer` | `EvoS.DirectoryServer/` | library-ish exe | HTTP login endpoint (`DirectoryServer.cs`, single file) |
| `CentralServer` | `LobbyServer2/` | library-ish exe | Lobby, bridge, matchmaking, social, APIs — the bulk of the logic |
| `EvoS.Framework` | `EvoS.Framework/` | library | Wire protocol, persistence, auth, game data, shared utilities (mostly generated/ported message & data classes) |
| `Tests` | `Tests/` | xUnit | Unit tests for the testable islands |
| — | `evos.admin/` | React app | Admin web UI (MUI + react-auth-kit) consuming the admin REST API |
| — | `dll/` | binaries | Game DLL dependencies referenced by the C# projects |

Note the naming drift: folder `LobbyServer2`, project file `CentralServer.csproj`, root
namespace `CentralServer`, but the subsystem folder inside is again `LobbyServer`.

## Process topology

```
                            ┌──────────────────────────────────────────────┐
                            │  EvoS.Sandbox process                        │
 Game client ── HTTP ─────► │  DirectoryServer     :6050  (login)          │
 Game client ── WS ───────► │  CentralServer       :6060                   │
                            │    /LobbyGameClientSessionManager (clients)  │
 Game server ── WS ───────► │    /BridgeServer                (servers)    │
 Admin UI    ── HTTP ─────► │  AdminApiServer      :3001                   │
 Website/etc ── HTTP ─────► │  UserApiServer       :3002                   │
 Tournament  ── HTTP ─────► │  ServiceApiServer    :3003  (if configured)  │
 Prometheus  ── HTTP ─────► │  metrics             :1234                   │
                            └──────────────┬───────────────────────────────┘
                                           │
                                        MongoDB (or in-memory mocks)
```

Game-server processes are *external* `AtlasReactor.exe` instances (configured via
`GameServerExecutable` in settings.yaml, or self-registering over `/BridgeServer` with
key-based auth). `AtlasReactorConfig.json` in the repo root is the config for the *game
client*, pointing it at `DirectoryServerAddress 127.0.0.1:6050`.

The source code for both client and server is available in a sibling repo `hc`.

## Startup sequence (`EvoS.Sandbox/Program.cs`)

1. Configure log4net, validate `EvosConfiguration` and `LoginManager` config (fail fast).
2. `DB.Get()` — force DB/DAO initialization.
3. `CentralServer.Init()` (`LobbyServer2/CentralServer.cs`):
   - ASP.NET Core `WebApplication` with two websocket-accepting routes
     (`LobbyEndpoints.Map`, which the scenario tests call too). Lobby services
     are registered by `LobbyServices.AddLobbyServices`. Right after the container is
     built, `LobbyServices.Activate` creates every lobby singleton (the group registry, game
     registry and matchmaking manager subscribe to events in their constructors), and
     `LobbyMetrics.Register` registers the Prometheus callbacks that read their state.
   - Starts the app, and with it its hosted services
     (`LobbyServices.AddLobbyBackgroundServices`, only the host registers them), one after
     another, and then listens. They stop in reverse order. A start that fails ends the process.
   - `DiscordManager` (doc 06) is the first hosted service: it subscribes to the events it
     mirrors and logs its bot in, and unsubscribes after the others have stopped.
   - Background work: `GroupRequestExpiryService` (5 s), `FriendListRefreshService` (5 s, doc 06),
     `MuteExpiryService` (5 min, lifts the mutes of online players that have run out), `MatchmakingService` (20 s, the matchmaking tick),
     `ServerStatisticsService` (30 min, the audience gauge), `WebhookDeliveryService` (1 s,
     doc 09), `ConfirmationPromptService` (5 s, doc 06) and `MapPickBanService` (5 s, doc
     06). They derive from `PeriodicService` (`Utils/`): one run at start, then one per
     period on an injected `TimeProvider`; a run that throws is logged and the next one
     happens on time; tests call `RunOnceAsync()`.
   - `ApiServersService`, the last hosted service, starts and stops `AdminApiServer`,
     `UserApiServer` and `ServiceApiServer` (separate Kestrel hosts; each stays off while its
     key is empty). One that cannot start (its port is taken) is logged, and the lobby runs
     without it.
4. DirectoryServer started on its own thread (its own Kestrel `WebHost`).
5. `CentralServer.MainLoop()` blocks on the app task. Shutdown goes through `LobbyShutdown`
   (`LobbyServer2/LobbyShutdown.cs`, a container singleton; an admin's request reaches it
   through `AdminManager`). Its `PendingShutdownType` states:
   `WaitForGamesToEnd` pauses matchmaking and custom games and stops the server when the
   last running game is unregistered (`IGameRegistry.OnGameUnregistered`);
   `WaitForPlayersToLeave` stops it when the last session ends (`OnSessionEnded`, which a
   disconnect and `KillSession` both raise; the stop is queued on the thread pool, out of
   the session lock, and checks again there that the state is unchanged and nobody is
   online, so a shutdown called off or a player logged in meanwhile wins). A wait whose
   condition already holds when it is requested (no game running, after the pause; nobody
   online) stops the server at once. `Now` stops the directory server, the games, notifies
   the sessions (`ISessionRegistry.NotifyServerShutdown`) and stops the app, once: the
   state is set before anything is done, and requests during a stop are ignored; a step
   that throws is logged and the next ones still run. `None` calls a pending shutdown off
   (and resumes the queue if it was waiting for games; not if the wait was switched to
   `WaitForPlayersToLeave` first, an open defect in doc 12, B9). The managers know nothing
   of it.

`Program.OnExecute` returns `Task<int>` and logs any startup/run failure as FATAL (exit code 1);
an `AppDomain.UnhandledException` handler logs exceptions escaping other threads (e.g. the
DirectoryServer thread) before the process dies.

## Client connection flow (happy path)

1. Client POSTs `AssignGameClientRequest` to DirectoryServer → auth (password / auth ticket /
   reconnection ticket) → `SessionManager.CreateSession` registers a *connecting* session →
   response carries lobby address + session tokens.
2. Client opens websocket to `/LobbyGameClientSessionManager` → `LobbyServerProtocol` →
   `RegisterGameClientRequest` → `SessionManager.OnPlayerConnect` promotes the connecting
   session to an active one; the group manager creates a solo group just before
   (`ISessionRegistry.OnSessionStarting`).
3. Client interacts via the message handlers registered by the `ILobbyModule`s that
   `LobbyServerProtocol` composes in its constructor (doc 03).
4. Queueing → matchmaking → `Game` orchestration over the bridge (docs 04–05).

## Deployment

- `Dockerfile`: self-contained single-file linux-x64 publish of `EvoS.Sandbox`
  (not trimmed — `EvosSerializer` discovers message types via reflection).
- `.github/workflows/docker-lobby.yml`: builds and pushes `ghcr.io/zheneq/evos` on `v*` tags.
