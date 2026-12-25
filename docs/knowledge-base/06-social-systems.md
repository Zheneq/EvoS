# 06 – Social Systems

## Groups (`LobbyServer2/LobbyServer/Group/`)

| Class | Notes |
|-------|-------|
| `GroupManager` | `IGroupRegistry` singleton, constructed with `ISessionRegistry` (creates each session's solo group on `OnSessionStarting`, reads member connections), `IClientNotifier`, `AccountDao` and a `TimeProvider` (request expiry); static forwarders (`GetGroupMembers`, `GetPlayerGroup`, `GetGroupInfo`) remain for callers not converted yet. State: `ActiveGroups`, `PlayerToGroup`, `GroupRequests` (invites), guarded by a private `_lock`. Create/join/leave/kick/promote/disband, group broadcast helpers. Raises `OnMembersChanged` when a group's members or leader change and `OnGameTypeChanged` when its game type changes; calls nothing in matchmaking |
| `GroupInfo` | Group state: id, leader, members, selected game type, effective sub-type mask, members' ready flags. The members and the ready set are immutable snapshots, swapped by the group manager under its lock and read without one; `SubTypeMask` is a plain property `MatchmakingManager` writes |
| `GroupRequestInfo` | Pending invite/join request with expiry |
| `GroupRequestExpiryService` | Hosted `PeriodicService` (5 s): `IGroupRegistry.PingGroupRequests`, which expires pending group requests |
| `GroupConfiguration` | Group size limits etc. (part of lobby config) |
| `GroupMessages` | Localization payload factory for the many group-related system messages |

Every online player is in exactly one group: the group manager creates a solo group when a
session starts (`ISessionRegistry.OnSessionStarting`), quietly, since the player is not
online yet, and takes the player out of their group when the session ends
(`ISessionRegistry.OnSessionEnded`: a disconnect, or a new login killing the old session),
telling the other members and forgetting the player's requested sub types. That is the only
way to leave a group without joining another: leaving is `CreateGroup`, a kick is
`KickMember`. A join, a leave or a promotion
raises `IGroupRegistry.OnMembersChanged`: matchmaking takes the group out of the queue
and filters its sub types again for the new members or leader (doc 05), then the group
manager refreshes the group with a ready-state reset. Client notifications go out through `IClientNotifier` (friend list and group refreshes,
system messages); a connection refreshing its group reads it back from the group
registry. A move from one group to another (join, create, a session's solo group) changes
the state under the group lock in one go, so an online player is in exactly one group
whenever anyone can look. Its notifications are sent after the lock is released: first
those for the group left, then those for the group joined. The player who left is
refreshed alone (`IClientNotifier.RefreshGroup`), without a lookup, because they may be in
no group (disconnected) and `GetPlayerGroup` would create one. A kick
(`IGroupRegistry.KickMember`, given the group to kick from) is a move too: into a new solo
group, and only if the player is still in that group. The fallback in
`GetPlayerGroup` (a solo group for an online player without one, logged as an error) is
for states that should not happen; it never runs in the middle of a move. A member's
ready flag is cleared by `GroupInfo.RemovePlayer`, so it never carries over into the next
group.

The group manager also keeps what the group queues for (not the members' connections):

- **Game type** — `GroupInfo.SelectedGameType`, set by the leader (`PlayerGroupInfoUpdateRequest`)
  or by a solo player (`PlayerInfoUpdateRequest`). `SetGameType` checks under the lock that the
  player leads their group, since a leader accepting their join request may have moved them
  into another group after the handler's check; a change raises
  `IGroupRegistry.OnGameTypeChanged`, on which matchmaking takes the group out of the queue
  and filters its sub types again (doc 05), then the group manager refreshes the group with a
  ready-state reset, as for a change of members. Clients, the leader's too, learn the game type
  only from that update. A leader's
  request to join a queue sets the group's game type to the queue's. A session starts with
  `PvP`. A player who
  leaves a group, or is kicked, continues with that group's game type in their new solo
  group. A player in no group (offline) has `GameType.None`.
- **Ready flags** — per member on `GroupInfo`. Leaving the group clears the flag; a
  disconnecting player's session ends, which takes them out of their group, so
  disconnecting clears it too. Resetting a flag (`IClientConnection.ResetReadyState`) tells
  no one; the client learns its own ready state, like everyone else's, from the group
  update. A refresh with a ready-state reset (`BroadcastRefreshGroup(true)`) resets every
  member before sending anyone the group, since each update lists everyone's flags.
- **Requested sub type mask** — per player and game type for the session
  (`GetRequestedSubTypeMask`), also while in someone else's group; 1 for a game type the
  player selected nothing for. Only the leader's, for the group's game type, applies to a
  group, filtered into `GroupInfo.SubTypeMask` by matchmaking (doc 05). The client keeps
  one selection per game type as well and sends it (`SetGameSubTypeRequest`, which names
  the game type) when the player changes it or switches game types, but not when the
  server changes their game type, e.g. when they leave a group. A selection is therefore
  never applied to another game type's sub types.

Invite flow is split awkwardly: `GroupModule.HandleGroupInviteRequest` (validation,
blocked users, pings) → `GroupManager.CreateGroupRequest` → recipient's
`GroupModule.HandleGroupConfirmationResponse` (a long handler) → `GroupManager.JoinGroup`.
The checks shared with custom game invites (doc 04) live in `Utils/InviteRules`: handle
cleanup, self-invite, blocks (an inviter blocked by the invitee gets a fake success), and
the invitee being online.

## Friends (`LobbyServer2/LobbyServer/Friend/`)

- `FriendManager` (container singleton): friend list assembly (`FriendStatusNotification`),
  status strings, friend requests, friendship and notes on the accounts' `SocialComponent`s,
  and a set of accounts whose friends need a refresh (`MarkForUpdate`; a connection marks
  itself when its status changes or it closes). Subscribes to nothing.
- `FriendListRefreshService`: a hosted service (5 s) that sends a friend list refresh to the
  online friends of every marked account.
- `FriendModule`: `FriendUpdateRequest` (add/accept/reject/remove/block/note, one long handler)
  and `PlayerUpdateStatusRequest`, through `FriendManager`.

## Chat (`LobbyServer2/LobbyServer/Chat/`)

- `ChatManager` (container singleton): `ChatModule`
  hands it the connection's `ChatNotification`s and `GroupChatRequest`s. Routes
  global/whisper/group/game chat, blocked-account filtering, dev/mentor handle prefixes,
  chat history persistence (`ChatHistoryDao`), muted checks; raises `OnGlobalChatMessage`,
  `OnChatMessage` and `OnBroadcastMessage`, which `DiscordManager` mirrors.
- Chat bots: a bot (`IChatBot`: its `Handle` and `OnWhisper`) registers with the chat when
  it is built (`IChatBotPlatform.RegisterBot`), and from then on gets every player's whisper
  to its name, on the sender's connection; it ignores the ones it expects nothing from. A
  whisper goes to a bot when its recipient, a sprite or dev tag stripped, is the bot's name
  in any case, typed or in a reply to the bot's whisper (which carries `BotHandlePrefix`, a
  sprite tag, or the character the client renders it as), and then to no player, even one of
  that name; the sender sees it back with the bot's sprite. A whisper with the sprite before
  a name no bot has, as a reply to an admin's whisper sent as anyone (`AdminController`),
  goes back to its sender only. `SendSystemWhisper` whispers to a player as the bot; once
  the whisper is sent, a failure to save it in the chat history or in an `OnChatMessage`
  handler is logged, not thrown, so that the bot's change goes on.
  `IChatBotPlatform` is this side of `ChatManager`, so that a bot in the container can be tested with a recording fake
  (doc 11). The reserved usernames (`LoginManager`) include the bots' names, `confirm`,
  `maps` and `tournament`, so that no player looks like a bot. They are checked at
  registration only: an account named so before keeps its name, but no whisper by that name
  reaches it.
- `MapPickBanManager`: the `Maps` bot (below).
- `ConfirmationPromptManager`: the `Confirm` bot (below).
- `TournamentManager` and `TournamentBot`: the tournament and the `Tournament` bot (below).
- `AdminMessageManager` (container singleton): pending admin messages delivered on login.

## Confirmation prompts (`Confirm` bot)

`ConfirmationPromptManager` (`LobbyServer/Chat/`, a container singleton) puts yes/no
questions to players for admins, through the admin API's `ConfirmationPromptController` and
the admin page's Events (`/events`), and for services, through the service API's
`ServiceApiPromptController` (doc 09). The `Confirm` bot whispers a prompt to its player,
who answers by whispering back `yes` or `1`, `no` or `0` (any case, trimmed); anything else
is answered with "Sorry, I didn't understand" and the question again. Prompts are stored
(`ConfirmationPromptDao`, doc 07), so a pending one lasts across restarts.

A prompt's states (`ConfirmationPromptState`): `Pending` until it is finished, as
`Confirmed` or `Declined` by the player's answer, `Cancelled` by an admin or the service
that created it, or `Expired` when its lifetime is over. Each change is one conditional
write from Pending, made under the manager's one lock with what it does to the player, so an
answer, a cancellation and an expiry cannot both take effect.

- Creating one takes the player's account id, the text (trimmed, at most 500 characters)
  and a lifetime from 1 minute to 7 days, 1 day if none is given; refused as
  `InvalidRequest` for no text, a text too long or a lifetime out of range, and as
  `UnknownPlayer` for an account that does not exist. The creator is kept: the admin's
  account id (`CreatedByAccountId`), or the service token's id and name (`Owner`, fixed for
  the prompt's life). A service's prompt is its token's: on the service API only that token
  sees it, cancels it and gets its webhook. Admins see and cancel every prompt, and the admin
  page names a service's prompt's token. An admin's prompt has no owner and sends no
  webhook. A player's prompts are shown in the order they were created, whoever created
  them.
- A service token may have at most `ConfirmationPromptServiceMaxPendingPerPlayer` (3)
  prompts pending for one player and `ConfirmationPromptServiceMaxPending` (1000) in all
  (`lobby.yaml`), so that a service that runs away cannot pile them up: one more is refused
  as `TooManyPendingForPlayer` or `TooManyPending`, storing and whispering nothing, until
  one of them is finished. An admin's prompts are neither capped nor counted. The counts
  and the insert are made under the manager's lock, so two creations at once cannot both
  pass a cap.
- A player is shown one prompt at a time, their oldest pending one that has not run out:
  when it is created if they are online and are shown none, and again at each login
  (`ISessionRegistry.OnSessionReady`) until it is finished. Which prompt each player is
  shown is kept in memory, after they log out too: the manager does not handle
  `OnSessionEnded`, which is raised under the session registry's lock. A login drops it
  and shows the oldest pending prompt again.
- When the prompt shown finishes, the bot tells the player ("Confirmed.", "Declined.", "The
  request was cancelled.", "This request has expired."), if they are online, and shows their
  next prompt `ConfirmationPromptNextDelay` (5 s, `lobby.yaml`) later, so that whoever
  reads the answer can cancel the prompts it made moot first. A prompt that was not shown
  finishes without a word to the player.
- `ConfirmationPromptService` (a `PeriodicService`) calls `ProcessDue` every 5 seconds:
  it expires the pending prompts whose time is up and shows the players whose wait is over
  their next prompt, so either can be up to 5 seconds late. An answer to a prompt whose time
  is up expires it instead.
- `Cancel` finishes a pending prompt (`NotFound` for no such prompt, `NotPending` for one
  finished already).
- A finished prompt is listed (`GetPrompts`, pending and finished ones, newest first: every
  prompt, or a service token's only, filtered in the database) and read (`GetPrompt`) for a
  day after it finished (`ConfirmationPromptDao.FinishedLifetime`) and is gone after that:
  Mongo deletes it (a TTL index), and the manager treats one the in-memory DAO still has as
  gone.
- The manager raises `PromptFinished` for each prompt finished, whichever way, with the
  prompt as it finished; the sweep raises it for each prompt it expires, oldest first. It is
  raised after the lock is released, so a handler may call the manager; a handler that
  throws is logged, and the change stands. A refused cancellation or an answer not
  understood raises nothing. `ConfirmationPromptWebhooks` (doc 09, "Service API") sends it
  to the prompt's owner as a webhook.

## Map pick/ban (`Maps` bot)

`MapPickBanManager` (`LobbyServer/Chat/`, a container singleton) runs map drafts for
admins, through the admin API's `MapPickBanController` and the admin page's Events
(`/events`), and for services, through the service API's `ServiceApiMapPickBanController`
(doc 09): two captains take turns banning and picking maps from a pool until the maps of
their match are set. The `Maps` bot whispers the captain whose turn it is the maps left,
numbered, and how long they have; they answer by whispering back a number, a map's display
name or its name in the game (any case, trimmed). Anything else is answered with what was
wrong and the maps again, with the time left. A captain who whispers out of turn is told
whose turn it is. Sessions are kept in memory only, so a restart drops them.

- Starting one takes the two captains' account ids, how many maps the match needs (1, 3 or
  5), a pool of 7 different maps of `Maps.GetMapName` by their names in the game (the first
  seven if none is given) and how long a captain has for each turn, from 30 seconds to 10
  minutes (2 minutes if none is given). Refused as `InvalidRequest` for another count, pool
  or time, or one captain twice, as `UnknownPlayer` for an account that does not exist, as `CaptainBusy`
  for a captain in another session in progress, whoever started it, and as
  `CaptainOffline` for a captain not online. The creator is kept: the admin's account id
  (`StartedByAccountId`), or the service token's id and name (`Owner`, fixed for the
  session's life). A service's session is its token's: on the service API only that token
  sees it, aborts it and gets its webhooks. Admins see and abort every session, and the
  admin page names a service's session's token. An admin's session has no owner and sends
  no webhook.
- Six turns, captain A first, then alternating: for 1 map six bans; for 3, two bans, two
  picks, two bans; for 5, two bans and four picks. The maps of the match are the picks in
  order, then the map left.
- Each step has a deadline, the step time from the end of the one before. A captain who does
  not answer in time has a map chosen for them at random, so every session ends, completed
  or aborted. `MapPickBanService` (a `PeriodicService`) calls `ProcessDue` every 5 seconds,
  so a random choice can be up to 5 seconds late; an answer after the deadline makes the
  random choice instead of the captain's.
- Everyone in either captain's group, the captains included, is told by a system message
  (`IClientNotifier.SendSystemMessage`) that the session started, each ban and pick (a
  random one as "did not answer in time"), and the maps of the match at the end, each with
  who picked it and whether at random. An offline captain's group is not told: an offline
  player is in no group.
- A captain who logs out during a session stays in it, and their time runs on. At login
  (`ISessionRegistry.OnSessionReady`) they are asked again with the time left if it is their
  turn, or told whose turn it is if not. An offline captain is not whispered to; their turn
  is taken at random when the time is up.
- `Abort` ends a session in progress with no maps and tells both groups (`NotFound` for no
  such session, `NotInProgress` for one completed or aborted already).
- A captain is in one session in progress at a time, and the bot takes their whispers only
  while they are. A finished session is listed (`GetSessions`, newest first) and read
  (`GetSession`) with its bans, picks and result for a day after it finished, then dropped.
- Every change is made under the manager's one lock, with what it tells the players, so a
  captain's answer, the random choice and an abort cannot cross. `MapPickBanSession` is one
  session's state and texts, used under that lock.
- The manager raises `ChoiceMade` for each ban or pick, the random ones included, with the
  session as the choice left it (the choice its last one), and `SessionFinished` when a
  session is completed or aborted, with the session as it finished; the last turn raises
  both, the choice first, each with the session completed. They are raised after the lock
  is released, in the order of the changes, so a handler may call the manager; a handler
  that throws is logged, and the change stands. A refused start or abort, or a whisper out
  of turn or naming no map left, raises nothing. `MapPickBanWebhooks` (doc 09, "Service
  API") sends them to the session's owner as webhooks.

## Tournament registration (`Tournament` bot)

`TournamentManager` (`LobbyServer/Chat/`, a container singleton) keeps the tournament the
`Tournament` bot takes players' commands for: one at a time. A service creates it through
the service API's `ServiceApiTournamentController` (doc 09) and runs it: the bot sends each
command to the service's webhook as a call and whispers the answer back. The service keeps
the teams and decides (whether registration is open, team sizes, who may do what); the
lobby keeps no team state. An admin may create one to try the bot out, through the admin
API's `TournamentController` and the admin page's Events (`/events`): the lobby
takes its commands itself.

- The tournament is an id (a new GUID), a name (trimmed, at most 100 characters), when it
  was created, and its creator: the service token's id and name (`Owner`), or the admin's
  account id (`CreatedByAccountId`). Nothing else. It is a `MiscDao` entry
  (`TournamentEntry`, key `ActiveTournament`, doc 07), loaded when the manager is built, so
  it lasts across restarts. Each change is saved before it is taken, under the manager's
  one lock, so a failed save changes nothing.
- `Create` is refused as `InvalidRequest` for no name or one too long, then as `NoWebhook`
  for a service token with no webhook URL, then as `TournamentExists` while one exists,
  whoever created it. `Rename` keeps the rest; `End` deletes the tournament (`NotFound` for
  another id). On the service API a token sees and changes only its own; admins see, rename
  and end either.
- The manager raises `Ended` with the tournament as it was, after its lock is released; a
  handler that throws is logged, and the end stands. `TournamentWebhooks` (doc 09) sends
  it to the owner as `tournament.ended`.

`TournamentBot` (a container singleton) is the bot:

- It gets every player's whisper to it, at any time. With no tournament it answers that
  none is running. The command is the first word, in any case:
  - `register <team name>`: the rest of the whisper, trimmed, 1 to 50 characters.
  - `add-player <player> ...` and `remove-player <player> ...`: up to 10 players by handle
    or user name, found as the service API finds a player (the user name, lower-cased, in
    `LoginDao`), each once however often or however it is named. A player added must be an
    accepted friend of the sender (`SocialComponent.FriendInfo`) not blocked: not a friend
    request, nor anyone the friends list shows only for being online (`AllOnlineAreFriends`,
    a vanilla client). A player removed may be anyone.
  - `status` and `withdraw`.
  - anything else: the tournament's name and the commands.

  A command that fails a check is refused with every reason, one a line, and nothing is
  sent.
- A player has one command with the organizers at a time: another while one waits is
  answered that the bot is still waiting. The checks run on the sender's connection; the
  call runs on the thread pool (doc 12, rule F), and the bot whispers the answer when it
  comes, to a player still online. The player is free for the next command before they are
  told.
- The answer is the organizers' message if they gave one, or else the bot's own ("<team>
  are registered for <tournament>.", "Added.", "Removed.", "The organizers have nothing to
  tell you.", "You have withdrawn from <tournament>."), or "The organizers could not be
  reached. Try again later." when they were not reached or the call failed.
- An admin's tournament calls no one: the lobby takes each command as done without a
  message, and logs it.
- `ITournamentCalls` is the bot's side of the calls (`TournamentCalls`, doc 09), so that its
  tests use a fake.

## Discord (`LobbyServer2/LobbyServer/Discord/`)

- `DiscordManager` (container singleton): channels for game log, lobby chat mirror, admin
  notifications, user/system/client reports. Uses `DiscordClientWrapper` (webhook) and
  `DiscordBotWrapper` (Discord.NET bot for two-way lobby↔Discord chat bridge). It only
  listens: `Start` subscribes to the events of the managers it mirrors (chat, admin, client
  reports, username requests, game reports, queue penalties, game server keys), and none of
  them knows it. Only the user API calls it, when a player has registered.
- `DiscordLogAppender`: log4net appender forwarding warnings/errors to a channel. log4net
  creates it, and errors can come before there is a container, so it has a channel of its own
  (`DiscordErrorLog`), created on the first error.
- Configured via `Config/discordBot.yaml` + `DiscordConfiguration`.

## Trust War (`LobbyServer2/LobbyServer/TrustWar/`)

`TrustWarManager` (container singleton): seasonal faction competition — per-player faction XP from games, ribbon
selection, global scores in `MiscDao`; toggled by `LobbyConfiguration.IsTrustWarEnabled`.

## Store & inventory

- `StoreModule` (`LobbyServer2/LobbyServer/Store/`): the purchase handlers; `StoreManager`
  next to it only builds the price list. `EvosStoreConfiguration` (Framework) decides what is
  free.
- `InventoryManager` (`EvoS.Framework/Server/Inventory/`, namespace `EvoS.DirectoryServer.Inventory`):
  unlock computations (emojis, banners, titles, overcons) used by both directory login
  patching and store logic.
