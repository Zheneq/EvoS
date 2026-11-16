# 06 – Social Systems

## Groups (`LobbyServer2/LobbyServer/Group/`)

| Class | Notes |
|-------|-------|
| `GroupManager` | `IGroupRegistry` singleton, constructed with `ISessionRegistry` (creates each session's solo group on `OnSessionStarting`, reads member connections), `IClientNotifier` and `AccountDao`; static forwarders remain for callers not converted yet. State: `ActiveGroups`, `PlayerToGroup`, `GroupRequests` (invites), guarded by a private `_lock`. Create/join/leave/kick/promote/disband, group broadcast helpers. Raises `OnMembersChanged` when a group's members or leader change and `OnGameTypeChanged` when its game type changes; calls nothing in matchmaking |
| `GroupInfo` | Group state: id, leader, members, selected game type, effective sub-type mask, members' ready flags |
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
manager refreshes the group with a ready-state reset. (Until 2026-11-14 a promotion only
re-filtered the sub types, so a queued group stayed queued when the mask did not change.)
Client notifications go out through `IClientNotifier` (friend list and group refreshes,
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
for states that should not happen; it never runs in the middle of a move. Until
2026-11-15 a move notified for the group left before adding the player to the new one,
which is how plan 16's defect happened. A member's ready flag is cleared by `GroupInfo.RemovePlayer`, so it never
carries over into the next group. (Until 2026-11-14 the manager called
`OnJoinGroup`/`OnLeaveGroup`/`OnGroupDisbanded` on the connection, which also cleared the
flag.)

The group manager also keeps what the group queues for (until 2026-11-14 this lived on
each member's connection):

- **Game type** — `GroupInfo.SelectedGameType`, set by the leader (`PlayerGroupInfoUpdateRequest`)
  or by a solo player (`PlayerInfoUpdateRequest`). `SetGameType` checks under the lock that the
  player leads their group, since a leader accepting their join request may have moved them
  into another group after the handler's check; a change raises
  `IGroupRegistry.OnGameTypeChanged`, on which matchmaking takes the group out of the queue
  and filters its sub types again (doc 05), then the group manager refreshes the group with a
  ready-state reset, as for a change of members. Clients, the leader's too, learn the game type
  only from that update. (Until 2026-11-21 the members were told only if the sub type mask
  changed; the stock client covered for it with the `PlayerInfoUpdateRequest` it sends for
  loadouts on a game type switch, whose handler always refreshes the group.) A leader's
  request to join a queue sets the group's game type to the queue's. A session starts with
  `PvP`. A player who
  leaves a group, or is kicked, continues with that group's game type in their new solo
  group. A player in no group (offline) has `GameType.None`.
- **Ready flags** — per member on `GroupInfo`. Leaving the group clears the flag; a
  disconnecting player's session ends, which takes them out of their group, so
  disconnecting clears it too. Resetting a flag (`IClientConnection.ResetReadyState`) tells
  no one; the client learns its own ready state, like everyone else's, from the group
  update. A refresh with a ready-state reset (`BroadcastRefreshGroup(true)`) resets every
  member before sending anyone the group, since each update lists everyone's flags. (Until
  2026-11-21 each member was reset just before their own update, so the members told
  first saw the others still ready.)
- **Requested sub type mask** — per player and game type for the session
  (`GetRequestedSubTypeMask`), also while in someone else's group; 1 for a game type the
  player selected nothing for. Only the leader's, for the group's game type, applies to a
  group, filtered into `GroupInfo.SubTypeMask` by matchmaking (doc 05). The client keeps
  one selection per game type as well and sends it (`SetGameSubTypeRequest`, which names
  the game type) when the player changes it or switches game types, but not when the
  server changes their game type, e.g. when they leave a group. Until 2026-11-14 the
  server kept a single mask and applied it to whatever the game type was then, so a
  selection made for one game type could be read as another game type's sub types.

Defects fixed by plans 16–17 (doc 12, B9; the plans are in the git history of `docs/plans/`):

- Fixed 2026-11-15 (plan 16): joining or leaving a group threw. The refresh sent to the
  leaving player (`BroadcastRefreshGroup`) looked their group up while they had none, and
  `GetPlayerGroup` creates a solo group for an online player without one — a fallback for
  states that should not happen. The move in progress then added the player a second
  time. The leaving player is now refreshed with `RefreshGroup`, which creates nothing.
- Fixed 2026-11-15 (plan 17): a kick only removed the player from the group, so they had
  no group until the fallback created one, with an error in the log. The remaining members
  also got the "kicked" message twice, once from the group manager and once from
  `GroupModule`.
- Fixed 2026-11-15 (plan 17): `HandleClose` made the player leave their group even when
  the closing socket was an old one and the account already had a new session. Only the
  session's end takes a player out of their group now.

Invite flow is split awkwardly: `GroupModule.HandleGroupInviteRequest` (validation,
blocked users, pings) → `GroupManager.CreateGroupRequest` → recipient's
`GroupModule.HandleGroupConfirmationResponse` (~175 lines) → `GroupManager.JoinGroup`.
The checks shared with custom game invites (doc 04) live in `Utils/InviteRules`: handle
cleanup, self-invite, blocks (an inviter blocked by the invitee gets a fake success), and
the invitee being online.

## Friends (`LobbyServer2/LobbyServer/Friend/`)

- `FriendManager`: friend list assembly (`FriendStatusNotification`), online status,
  friend-list refresh fan-out. Subscribes to session connect/disconnect events.
- `FriendsTask`: periodic refresh.
- Friend mutations (add/accept/block/note) live in
  `LobbyServerProtocol.HandleFriendUpdate`, mutating `SocialComponent` on accounts.

## Chat (`LobbyServer2/LobbyServer/Chat/`)

- `ChatManager` (singleton via `Get()`, instantiated in `CentralServer.Init`): subscribes to
  session events, registers per-connection `OnChatNotification`/`OnGroupChatRequest`.
  Routes global/whisper/group/game chat, blocked-account filtering, dev/mentor handle
  prefixes, chat history persistence (`ChatHistoryDao`), Discord mirroring, muted checks.
- Whisper interception hooks (`RegisterWhisperHandler`) allow admin bots to capture replies.
- `MapPickBanSession`: map pick/ban voting session driven through chat commands.
- `AdminMessageManager`: pending admin messages delivered on login.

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

- `StoreManager` (`LobbyServer2/LobbyServer/Store/`): thin — purchase handlers actually live
  in `LobbyServerProtocol`; `EvosStoreConfiguration` (Framework) decides what is free.
- `InventoryManager` (`EvoS.Framework/Server/Inventory/`, namespace `EvoS.DirectoryServer.Inventory`):
  unlock computations (emojis, banners, titles, overcons) used by both directory login
  patching and store logic.
