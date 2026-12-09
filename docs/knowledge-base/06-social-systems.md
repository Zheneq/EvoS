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

- `FriendManager` (static): friend list assembly (`FriendStatusNotification`), status
  strings, friend requests, friendship and notes on the accounts' `SocialComponent`s, and a
  set of accounts whose friends need a refresh (`MarkForUpdate`; a connection marks itself
  when its status changes or it closes). Subscribes to nothing.
- `FriendsTask`: a `PeriodicRunner` (5 s) that sends a friend list refresh to the online
  friends of every marked account.
- `FriendModule`: `FriendUpdateRequest` (add/accept/reject/remove/block/note, one long handler)
  and `PlayerUpdateStatusRequest`, through `FriendManager`.

## Chat (`LobbyServer2/LobbyServer/Chat/`)

- `ChatManager` (singleton via `Get()`, instantiated in `CentralServer.Init`): `ChatModule`
  hands it the connection's `ChatNotification`s and `GroupChatRequest`s. Routes
  global/whisper/group/game chat, blocked-account filtering, dev/mentor handle prefixes,
  chat history persistence (`ChatHistoryDao`), muted checks; raises `OnGlobalChatMessage`,
  `OnChatMessage` and `OnBroadcastMessage`, which `DiscordManager` mirrors.
- Chat bots: a whisper to a handle with `BotHandlePrefix` (a sprite tag) in front goes to no
  player but back to its sender, and to the callback the bot registered for that sender
  (`RegisterWhisperHandler`), if any, on the sender's connection. `SendSystemWhisper`
  whispers to a player as the bot. `IBotChat` is this side of `ChatManager`, which the
  container hands out as `ChatManager.Get()`, so that a bot in the container can be tested
  with a recording fake (doc 11). A reply to a bot's whisper carries the prefix (the client
  sends the character it renders the tag as, which counts too); a whisper typed to a bot's
  name without it is looked up as a player's and never reaches the bot (B9). The reserved
  usernames (`LoginManager`) include the bots' names, `confirm` and `maps`: a player who
  cannot reply types the bot's name, and no player may get that whisper. They are checked
  at registration only, so an account named so before keeps its name (B9).
- `MapPickBanSession`: map pick/ban voting session driven through chat commands.
- `ConfirmationPromptManager`: the `Confirm` bot (below).
- `AdminMessageManager`: pending admin messages delivered on login.

## Confirmation prompts (`Confirm` bot)

`ConfirmationPromptManager` (`LobbyServer/Chat/`, a container singleton) puts yes/no
questions to players for admins, through the admin API's `ConfirmationPromptController` and
the admin page's Prompts (`/prompts`), and for services, through the service API's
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
- A finished prompt is listed (`GetPrompts`, pending and finished ones, newest first) and
  read (`GetPrompt`) for a day after it finished (`ConfirmationPromptDao.FinishedLifetime`)
  and is gone after that: Mongo deletes it (a TTL index), and the manager treats one the
  in-memory DAO still has as gone.
- The manager raises `PromptFinished` for each prompt finished, whichever way, with the
  prompt as it finished; the sweep raises it for each prompt it expires, oldest first. It is
  raised after the lock is released, so a handler may call the manager; a handler that
  throws is logged, and the change stands. A refused cancellation or an answer not
  understood raises nothing. `ConfirmationPromptWebhooks` (doc 09, "Service API") sends it
  to the prompt's owner as a webhook.

## Discord (`LobbyServer2/LobbyServer/Discord/`)

- `DiscordManager` (singleton): channels for game log, lobby chat mirror, admin
  notifications, user/system/client reports. Uses `DiscordClientWrapper` (webhook) and
  `DiscordBotWrapper` (Discord.NET bot for two-way lobby↔Discord chat bridge).
- `DiscordLogAppender`: log4net appender forwarding warnings/errors to a channel.
- Configured via `Config/discordBot.yaml` + `DiscordConfiguration`.

## Trust War (`LobbyServer2/LobbyServer/TrustWar/`)

`TrustWarManager`: seasonal faction competition — per-player faction XP from games, ribbon
selection, global scores in `MiscDao`; toggled by `LobbyConfiguration.IsTrustWarEnabled`.

## Store & inventory

- `StoreModule` (`LobbyServer2/LobbyServer/Store/`): the purchase handlers; `StoreManager`
  next to it only builds the price list. `EvosStoreConfiguration` (Framework) decides what is
  free.
- `InventoryManager` (`EvoS.Framework/Server/Inventory/`, namespace `EvoS.DirectoryServer.Inventory`):
  unlock computations (emojis, banners, titles, overcons) used by both directory login
  patching and store logic.
