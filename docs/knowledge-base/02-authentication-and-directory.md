# 02 – Authentication & Directory

## Responsibilities

Authenticate a game client and hand it the lobby address plus session tokens. Also: account
registration, password hashing, linked third-party accounts (Steam), registration codes,
and JWT-based auth for the REST APIs and launcher tickets.

## Key classes

| Class | Location | Notes |
|-------|----------|-------|
| `DirectoryServer` / `Program` | `EvoS.DirectoryServer/DirectoryServer.cs` | The whole HTTP endpoint: one `app.Run` lambda, JSON in/out. Its container hands out the lobby's services (`AddLobbyServicesFrom`, with the lobby's container from `CentralServer.Init` through `Program.Main`); `Configure` takes the session registry, the game registry and the `AccountDao`, and the request methods use them |
| `LoginManager` | `EvoS.Framework/DataAccess/LoginManager.cs` | **Namespace `EvoS.DirectoryServer.Account` despite living in Framework/DataAccess.** Registration, password verify/upgrade, linked accounts, registration codes |
| `EvosAuth` | `EvoS.Framework/Auth/EvosAuth.cs` | JWT create/validate (HMAC-SHA512), separate `Context`s: TICKET_AUTH, ADMIN_API, USER_API, SERVICE_API. A service token's JWT (`GenerateServiceToken`) is no account's: audience `AtlasReactorService`, signed with `ServiceApiKey` (which `ServiceTokenManager` passes) and the token's own secret, its lifetime checked against the caller's clock (doc 09, "Service API") |
| `AuthTicket` | `EvoS.Framework/Auth/AuthTicket.cs` | Launcher auth-ticket format (XML-ish), parsed on directory login when `AllowTicketAuth` |
| `SessionTicketData` | `LobbyServer2/LobbyServer/Session/SessionTicketData.cs` | Reconnection ticket (accountId + session token + reconnect token) |
| `GameServerAuth` | `EvoS.Framework/Auth/GameServerAuth.cs` | Nonce challenge / signature verification for game-server registration (see doc 04) |
| `SteamWebApiConnector` | `EvoS.Framework/Auth/SteamWebApiConnector.cs` | Steam ticket validation for linked accounts |

## Login flow (`DirectoryServer.ProcessRequest`)

1. Protocol version gate (`ProtocolVersion.SUPPORTED_PROTO_VERSIONS`).
2. If the request carries a ticket:
   - Try `SessionTicketData` → reconnection path (`HandleReconnection`): validates both session
     token and reconnect token against the session registry's live/disconnected sessions.
   - Else if ticket auth enabled, try `AuthTicket` → `HandleConnectionWithToken`: JWT validation
     + account-id match + IP address check (loopback exemptions).
3. Fallback: username/password (`HandleConnectionWithPassword`, refused unless
   `AllowUsernamePasswordAuth`) → `LoginManager.RegisterOrLogin` (auto-registration if
   `AutoRegisterNewUsers`).
4. `HandleConnection`:
   - Waits for the account's previous session to end (`WaitForPreviousSessionToEnd`, up to
     `ConcurrentLoginWaitPeriod`; doc 03) and fails the login if it does not, then the
     authoritative atomic check inside `ISessionRegistry.CreateSession(rejectIfActive: true)`
     (throws `ConflictException`, e.g. when two logins waited out the same session).
   - Loads or creates the account. A DB exception propagates to the top-level handler,
     which fails the login with "Unexpected server error".
   - `PatchAccountData`: in-login data migration (placeholder-character loadouts,
     free-store unlocks, Trust War init). Applies patches then reports whether the account
     actually changed (JSON snapshot comparison), so the DB write is skipped on the common
     no-op path. Covered by `Tests/PatchAccountDataTest.cs`.

## Password handling (`LoginManager`)

- PBKDF2-HMAC-SHA512 via ASP.NET Identity `PasswordHasher`, 210k iterations, hashes prefixed
  `v2:`; legacy single-pass SHA-256 hashes verified then transparently upgraded on login.
- Pepper = `Database.Salt` config value; the insecure default (`"salt"`) is rejected outside
  DevMode (`ValidateConfiguration`).
- Dummy-hash verification for unknown users (timing-attack mitigation,
  `UnknownUserDummyHash`).
- Username validation regexes, banned username/password lists, min length from config.

## Trust boundaries

- Directory endpoint is anonymous by design; failed logins are rate-limited only by logging.
- `GetActualClientIpAddress` honors `ClientIpHeader` config for reverse-proxy deployments;
  proxy detection (`LobbyServer2/Proxy/`) can rewrite the advertised lobby address per client.
- REST APIs authenticate via JWTs signed with `AdminApiKey` / `UserApiKey` (doc 09); the
  service API's tokens are signed with `ServiceApiKey` and a secret of each token's own, and
  looked up on every request, so a revoked one is refused at once (doc 09, "Service API").
  Outbound, the lobby sends webhooks only to the URL an admin set on a service token,
  signed with a key derived from `ServiceApiKey` (doc 09, "Service API").
  Key strength is enforced at startup (`EvosConfiguration.ValidateApiKeyStrength`, min 32
  chars).
