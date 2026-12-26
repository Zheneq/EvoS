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

`MongoDao`'s writes and lookups by key (`findById`, `insert`, `UpdateField`, and `Key` for a
DAO's own filters) filter by the entry's id member (`[BsonId]`, or one named `Id` or `_id`),
so the key is written with the member's serializer, as the entry is stored: an id stored
otherwise than its type is by default (`[BsonRepresentation]`, such as a `Guid` as its
string) is found. By the name `_id` the driver would write it with its default serializer
and match nothing, or throw for a `Guid`, which has no default representation. `Key` throws
for an entry with no id member (`MatchEntry`: Mongo gives each document an `ObjectId`) or
one of another type than the DAO's key. The member is looked up at the DAO's start, after
`MongoDB.GetDatabase` has registered the conventions: looking a class map up freezes it.
`MongoDaoKeyTest`.

A TTL index (`CreateIndexOptions.ExpireAfter`) has Mongo delete a document some time after
the date in a field; a document with no date there is kept. Mongo looks for such documents
every 60 seconds, so one can outlive its time by a minute or more.
`ConfirmationPromptMongoDao` deletes a prompt a day after it finished that way. Its time is
one of the index's options, so changing it in the code conflicts with the index there and
fails the start: drop the index first (`DropIndexIfExists`). The in-memory DAOs delete
nothing; a manager whose data has such a lifetime checks it itself.

`match_history` entries keep the sub type each player played the match as
(`MatchEntry.SubType`: the one they queued for, `MatchPlayerData.GetSubType`, set by `Game`),
which `FindBySubType` looks up and its index leads with. An unrated game (`SkipEloUpdate`) is
recorded as `Unrated:` and the sub type (`MatchEntry.UnratedSubType`), which no Elo key's
confidence looks up. An asymmetric game's
`MatchComponent.SubTypeLocTag` records its base. Not in `MatchComponent`, which reaches the
client (`PlayerMatchDataResponse`), and ignored by an older build
(`[BsonIgnoreExtraElements]`).

At its start the Mongo DAO fills `SubType` in for entries saved without it (by an older
build, or one rolled back to), in one update over the whole collection, logging how many and
how long: a PvP match recorded as the base of asymmetric sub types or as one of them gets the
one with as many characters as the player's actors, the base for one
(`MatchHistoryMongoDao.AsymmetricSubTypes`, a fixed copy of `AsymmetricPvP.json`), and its
`SubTypeLocTag` becomes the base (older builds recorded an asymmetric game under one of its
players' sub types); any other gets the sub type it was recorded as, or null if none was
recorded (most production history before 2025-09-03, custom games now and then). A failure
fails the start, since Elo would take those roles as never played. Whether to fill in is
decided by looking only for a PvP entry missing the field since `SubTypesRecordedSince`
(2026-01-01; `MatchHistoryMongoDao.ToFillIn`): the null entries share the index's null keys
with a missing field, and these bounds skip them on the index, so a start with nothing to
fill reads no entries. Elo reads the field for PvP only and within its window (180 days by
default). `MatchHistoryBackfillTest`.

`LobbyServices.AddLobbyServices(db)` registers every DAO in the lobby's container, as
the instances of the given set (`DB.Get()` when none is given, resolved on first use so that
building the service collection does not open the database). Classes still call `DB.Get()`
until they are converted (doc 12, B1).

## Aggregates

| DAO | Data |
|-----|------|
| `AccountDao` | `PersistedAccountData` — the big player aggregate (account/character/experience/bank/social/admin components, from the original game's data model). Changed only through `Update`/`TryUpdate` ("Changing an account" below). `AccountDaoCached` is the only implementation; it saves to an `AccountStore` (`AccountMongoDao`, or `AccountMockDao` in memory) |
| `LoginDao` | Username → accountId + password hash + linked accounts |
| `MatchHistoryDao` | Per-player match history entries |
| `GameServerKeyDao` | Game-server public-key approval records |
| `ServiceTokenDao` | The service API's tokens (`service_tokens`; doc 09, "Service API"): scopes (stored by name), lifetime, secret, who created and revoked them, and the webhook's URL and salt (`WebhookUrl`, `WebhookSalt`; a document without them has no webhook). Revoking, renewing and setting the webhook are each one conditional write: revoking only a token not revoked, renewing only one that still has the secret the caller authenticated with, setting or clearing the webhook only of a token not revoked. The in-memory DAO stores and hands out copies, as the database does |
| `ConfirmationPromptDao` | The `Confirm` bot's prompts (`confirmation_prompts`; doc 06, "Confirmation prompts"): the player, the text, the state (stored by name), who created it (the admin's account id, or the service token's id and name, `Owner`, a sub-document whose class is `[BsonNoId]`: the driver would store a member named `Id` as `_id`, in a sub-document too), when it was created, expires and finished. Its id is a `Guid`, stored as its string (`[BsonRepresentation(BsonType.String)]`). Finishing a prompt is one conditional write, from Pending only. Lookups: a player's pending prompts and the pending ones whose time is up, oldest first; the pending ones and the ones finished since a time, newest first, of every prompt or of a service token only; how many of a token's are pending. A token's prompts are indexed by `Owner.Id` and state. Mongo deletes a prompt a day after it finished (`FinishedLifetime`, a TTL index on `FinishedAt`). The in-memory DAO stores and hands out copies, as the database does |
| `RegistrationCodeDao` | Invite codes |
| `MiscDao` | Key-value entries of a few kinds (`misc`; `Entry` subclasses, in its `BsonKnownTypes`): Trust War scores, a text, the server message, and the tournament (`TournamentEntry`, key `ActiveTournament`; doc 06, "Tournament registration"): its id (a `Guid`, stored as its string), name, when it was created, and its creator (the admin's account id, or the service token's id and name, `ServiceTokenOwner`, `[BsonNoId]` as the prompts' owner is). `DeleteEntry` deletes an entry. The in-memory DAO is cached (`MiscDaoCached`, which drops a deleted entry too) and hands out the objects it stores; Mongo's is not cached |
| `AdminMessageDao`, `ChatHistoryDao`, `UserFeedbackDao`, `ClientErrorDao`, `ClientErrorReportDao`, `UserMetadataDao` | Moderation, telemetry |

`AccountManager` (`DataAccess/AccountManager.cs`, namespace `EvoS.DirectoryServer.Account`)
creates default accounts; distinct from `LoginManager` which owns credentials.

## Caching

`*DaoCached` decorators keep hot entities in memory (accounts are read constantly by chat,
friends, matchmaking). The accounts they hand out are shared by every thread and never change
once handed out; the other cached entities (logins, registration codes, `misc` entries) are
still changed in place and then saved.

## Changing an account

`AccountDao.TryUpdate(accountId, parts, change, out account, character)`, or `Update` for a
change that is always saved:

1. takes the account's lock, which loads of an account that is not cached take too;
2. copies the parts named (`AccountParts`: a component, every character, the API key), and the
   data of one `character` if given. The rest is shared with the original (`AccountCopy`);
3. runs `change` on the copy. If it returns false, nothing is saved. Debug builds compare the
   rest of the account before and after, and throw if `change` touched it
   (`AccountCopy.CheckUndeclared`); release builds do not, as it is as slow as copying it all;
4. saves the parts in one write. If that throws, nothing has changed, in memory either;
5. caches the copy, which is the account from then on.

What follows from it:

- An account read before a change stays as it was: read it again, or use the one `TryUpdate`
  returns.
- `change` runs under the lock, so it changes the account and nothing else: no sends, no other
  account. A friendship is two updates, one after the other.
- Name one character rather than `AccountParts.Characters`: copying them all takes about 20 ms,
  a component or one character well under 1 ms. Only the login patch copies them all.
- Copies go through BSON, so they are what the database would give back (dates to the
  millisecond). JSON would leave out what the client is not sent, such as the blocked accounts.

## Concerns

- `DB.Get()` is referenced from ~everywhere (handlers, managers, Framework, DirectoryServer),
  so most logic reads the process-wide set; only classes that take their DAOs as
  parameters can be tested on a set of their own.
- Schema migration is ad-hoc: `DirectoryServer.PatchAccountData` runs on every login
  (writing the account only when a patch changed it), and `MatchHistoryMongoDao` fills in
  new fields at its start (above).
- Tests exist for a few DAOs (`Tests/DataAccess/*`: Mongo DAOs on Mongo2Go, started by
  `DbTestFramework.cs`; cached decorators tested in isolation; the in-memory DAOs in
  `InMemoryDaoTest`).
