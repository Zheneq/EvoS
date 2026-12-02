# 07 – Data Access

## Architecture

Clean three-layer DAO pattern in `EvoS.Framework/DataAccess/`:

```
DB (process-wide set: DB.Get(); a fresh in-memory set: DB.CreateInMemory())
 ├─ interface per aggregate:   Daos/*Dao.cs          (AccountDao, LoginDao, MatchHistoryDao, ...)
 ├─ Mongo implementations:     Mongo/*MongoDao.cs    (via MongoDB.Driver; MongoDB.cs builds the client)
 ├─ In-memory implementations: Mock/*MockDao.cs      (used when Database.Type = None; kept until the process ends)
 └─ Caching decorators:        Daos/*DaoCached.cs    (wrap either impl; LRU/dictionary caches)
```

`DB.Get()` wires the graph once, based on `EvosConfiguration.GetDBConfig().Type`
(`Mongo` | `None`). The Mock DAOs are the "no database" runtime mode and the tests' store:
they keep what they are given in memory (accounts, logins, match history, ...) and answer the
lookups as the Mongo DAOs do, behind the same cached decorators. They store and return the
instances they are given, as the cached DAOs do. `DB.CreateInMemory()` builds a set of
its own that shares nothing with `DB.Get()`, for a test that needs isolated data.

Each Mongo DAO names its collection and its indexes (`MongoDao`). The collection is created
if it is missing, and the indexes on every start, so that an index added to a DAO reaches a
database that exists already; one that is there is left as it is. One that conflicts with an
index there (the same keys under another name or with other options, or its name taken by
other keys) fails the start, as any error creating them does. An index is built before the
DAO is used, which on a large collection makes the first start after it is added slower.
Two DAOs starting at once both create a missing collection; the second finds it there. An
index a DAO no longer creates is not dropped by that: a DAO whose index was replaced by one
on other keys drops the old one at its start (`MongoDao.DropIndexIfExists`: the same fields
in the same order and directions, under any name, a direction `1.0` from the shell matching
`1`; a failure is logged), as `MatchHistoryMongoDao` does for its `FindBySubType` index
from before `MatchEntry.SubType`. A rolled-back build creates its index again, and the
next start drops it again. `MongoDaoIndexTest`.

`match_history` entries keep the sub type each player played the match as
(`MatchEntry.SubType`: the one they queued for, `MatchPlayerData.GetSubType`, set by `Game`),
which `FindBySubType` looks up and its index leads with. An asymmetric game's
`MatchComponent.SubTypeLocTag` records its base. Not in `MatchComponent`, which reaches the
client (`PlayerMatchDataResponse`), and ignored by an older build
(`[BsonIgnoreExtraElements]`). At its start the Mongo DAO fills it in for the entries saved
without it, by a build before it or one rolled back to, in one update over the whole
collection, logging how many and how long: a PvP match recorded as the base of asymmetric
sub types or as one of them gets the one with as many characters as the player's actors, the
base for one (`MatchHistoryMongoDao.AsymmetricSubTypes`, a fixed copy of
`AsymmetricPvP.json`), and its `SubTypeLocTag` becomes the base; any other gets the sub type it
was recorded as. Until 2026-11-28 a game was recorded as the sub type of the player last sent
its game info (`Game.SendGameInfo` set it on the game's config), so every entry of an
asymmetric game could name the asymmetric sub type of one of its players; before 2026-07-10
an asymmetric game was started as one. A failure fails the start, since Elo would take those
roles as never played. An entry recorded with no sub type gets null: on production, the
history before 2025-09-03 (about 393,000 of its 529,000 entries when it was filled in), and
custom games now and then. Null shares the index's null keys with a missing field, so the
start does not look for any entry missing it, only for a PvP one since 2025-09-04
(`MatchHistoryMongoDao.ToFillIn`, `SubTypesRecordedSince`): Elo reads the field for PvP only,
and every PvP match since then has a sub type recorded. Those bounds skip the null entries
on the index, so a start with none to fill reads no entries. A build that leaves entries
without the field saves PvP matches too, and the fill-in then takes every entry missing it,
custom games included. Older ones are not looked for, being past Elo's window (180 days by
default). The first start after the field was added builds the index and fills in every
entry. `MatchHistoryBackfillTest`.

`LobbyServices.AddLobbyServices(db)` registers all twelve DAOs in the lobby's container, as
the instances of the given set (`DB.Get()` when none is given, resolved on first use so that
building the service collection does not open the database). Classes still call `DB.Get()`
until they are converted (doc 12, B1).

## Aggregates

| DAO | Data |
|-----|------|
| `AccountDao` | `PersistedAccountData` — the big player aggregate (account/character/experience/bank/social/admin components, from the original game's data model). Partial-update methods like `UpdateAdminComponent` exist alongside whole-account `UpdateAccount` |
| `LoginDao` | Username → accountId + password hash + linked accounts |
| `MatchHistoryDao` | Per-player match history entries |
| `GameServerKeyDao` | Game-server public-key approval records |
| `RegistrationCodeDao` | Invite codes |
| `AdminMessageDao`, `ChatHistoryDao`, `UserFeedbackDao`, `ClientErrorDao`, `ClientErrorReportDao`, `UserMetadataDao`, `MiscDao` | Moderation, telemetry, misc key-value (Trust War scores etc.) |

`AccountManager` (`DataAccess/AccountManager.cs`, namespace `EvoS.DirectoryServer.Account`)
creates default accounts; distinct from `LoginManager` which owns credentials.

## Caching

`*DaoCached` decorators keep hot entities in memory (accounts are read constantly by chat,
friends, matchmaking). Consequence: **`GetAccount` returns a shared mutable object** — code
all over the lobby mutates the cached instance and then calls `UpdateAccount`/`Update*`;
there is no unit-of-work or concurrency control beyond convention.

## Concerns

- `DB.Get()` is referenced from ~everywhere (handlers, managers, Framework, DirectoryServer),
  so most logic reads the process-wide set; only classes that take their DAOs as
  parameters can be tested on a set of their own.
- The **memory note** (`flaky-log4net-test-teardown`) records a past race in `DB.Get()`
  affecting tests — singletons initialized lazily under concurrency are fragile.
- Schema migration is ad-hoc: `DirectoryServer.PatchAccountData` runs on every login and
  rewrites the account unconditionally.
- Tests exist for a few DAOs (`Tests/DataAccess/*`: mongo DAOs run against a test framework
  in `DbTestFramework.cs`, cached decorators tested in isolation, the in-memory DAOs in
  `InMemoryDaoTest`).
