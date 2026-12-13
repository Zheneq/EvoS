# 10 – Configuration

## Layers

| Source | Loaded by | Contents | Reloadable |
|--------|-----------|----------|------------|
| `Config/settings.yaml` | `EvosConfiguration` (`EvoS.Framework/EvosConfiguration.cs`) | Ports, addresses, DB, auth keys, registration policy, game-server executable/pick order | No (static `Lazy`, read once from CWD) |
| `Config/lobby.yaml` | `LobbyConfiguration` (`LobbyServer2/LobbyServer/Config/LobbyConfiguration.cs`) | Motd/messages, group sizes, GG/shutdown timings, Trust War toggle, server reserve size, queue penalty tunables (`MatchAbandoningPenalty`, `QueuePenalty*` — doc 05), the wait before a player's next confirmation prompt (`ConfirmationPromptNextDelay`, 5 s — doc 06), how many confirmation prompts a service token may have pending, for one player and in all (`ConfirmationPromptServiceMaxPendingPerPlayer`, 3, and `ConfirmationPromptServiceMaxPending`, 1000 — doc 06) | No |
| `Config/discordBot.yaml` | `DiscordBotConfiguration` (`LobbyServer2/LobbyServer/Discord/DiscordBotConfiguration.cs`) | Bot token, channel IDs, admin user IDs, welcome message | **Yes** (file-watch + debounce via `ReloadableConfig`) |
| `Config/proxy.yaml` | `ProxyConfiguration` (`LobbyServer2/Proxy/`) | Known proxies → alternate lobby addresses | **Yes** (via `POST /api/admin/proxy/reload`) |
| `Config/storeSettings.yaml` | `EvosStoreConfiguration` (Framework) | What's free/unlocked by default | No |
| `Config/Matchmaking/PvP.json` | `SubTypeLoader`, into the PvP sub type snapshot (`SubTypeCatalog`) | Matchmaker weights per sub-type (`MatchmakingConfigBundle`) | **Yes** (file-watch via `SubTypeCatalog`; a match keeps the config it was made with) |
| `Config/GameSubTypes/*` | `SubTypeLoader`, into a snapshot per game type (`SubTypeCatalog`; doc 05, "Sub types") | Sub types: `DeathMatch.json` and `AsymmetricPvP.json` (PvP), `Coop.json`, `Custom.json` | **Yes** (file-watch via `SubTypeCatalog`; a match keeps the sub types it was made with) |
| `Config/GameData/GameWideData.json`, `defaultEquip.json` | `GameWideData` etc. | Game content snapshot | No |
| `AtlasReactorConfig.json` (repo root) | game client/server | Points client at directory server | — |

## Patterns

- `EvosConfiguration` exposes static getters (`GetLobbyServerPort()` etc.) over a
  YAML-deserialized instance; startup validation (`ValidateConfiguration`) enforces
  DevMode-vs-persistent-DB exclusivity and API-key strength (min 32 chars; `AdminApiKey`,
  `UserApiKey`, `ServiceApiKey`, `TicketAuthKey`; an empty key turns its feature off, so the
  service API, on `ServiceApiPort` (3003), runs only once `ServiceApiKey` is set).
  Changing `ServiceApiKey` invalidates every service token's JWT and changes every
  webhook secret, which are derived from it (doc 09, "Service API"); a token's new secret
  is shown only when an admin sets its webhook URL again.
  `ServiceTokenLifetimeDays` (365) is how long a service token lasts unless the admin who
  creates it says otherwise, and the longest it may. Tests
  (`EvosConfigurationTest`) target the internal validation overloads because the static
  instance itself can't be substituted.
- Reloading on change is built on `IConfigFiles` (`LobbyServer2/LobbyServer/Utils/`): `ReadText`
  (null for a missing file; a file still being written is read again a few times) and `Watch`
  (one call per burst of changes, as an editor makes when it saves, on a thread of its own;
  calls may overlap, and one that throws is logged). `ConfigFiles` is the real one, a
  `FileSystemWatcher` per watch, under `Config` relative to the working directory; the
  container builds one and disposes it at shutdown, which stops its watches. Tests use
  `FakeConfigFiles` (doc 11). Two things use it:
  - `ReloadableConfig<T>` (`ReloadableConfig.cs`): one YAML file, loaded on the first `Get()`
    and again when it changes. A load that fails keeps the previous config, and so does a
    removed file; a registry stops the watches on exit (`ShutdownAll`). Used by
    `DiscordBotConfiguration`.
  - `SubTypeCatalog`: the sub types and the PvP matchmaking config, several files per game
    type, swapped whole, with a `Changed` event the lobby acts on (doc 05, "Sub types").

  The other configs are read once, `proxy.yaml` again on an admin's request (above).
- `DiscordConfiguration` (webhooks, channel handles) is a distinct POJO embedded inside
  `LobbyConfiguration` — its settings live in `lobby.yaml`, not `discordBot.yaml`.
- `DebugParameters` (Framework Misc) — runtime-tweakable debug flags.

## Concerns

- Config access is static and read from the *current working directory* — processes must be
  launched from the right folder; tests need real files or must avoid touching config paths.
- Five different config file formats/loaders with inconsistent reload semantics.
- Some knobs live in code (e.g. matchmaking queue map in `MatchmakingManager`).
