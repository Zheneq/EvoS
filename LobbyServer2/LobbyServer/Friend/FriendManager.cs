using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using CentralServer.LobbyServer.Session;
using EvoS.Framework;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.Friend
{
    public enum PlayerOnlineStatus
    {
        Online,
        Away,
        Busy
    }
    
    public class FriendManager(AccountDao accounts, ISessionRegistry sessions, IClientNotifier notifier)
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(FriendManager));
        
        private static readonly Dictionary<string, PlayerOnlineStatus> StatusMap = Enum
            .GetValues<PlayerOnlineStatus>()
            .ToDictionary((PlayerOnlineStatus e) => e.ToString());
        
        private readonly ConcurrentDictionary<long, byte> _pendingUpdate = new();

        public const string Status_InGame = "In Game";

        public FriendStatusNotification GetFriendStatusNotification(long accountId)
        {
            FriendStatusNotification notification = new FriendStatusNotification()
            {
                FriendList = GetFriendList(accountId)
            };

            return notification;
        }

        public FriendList GetFriendList(long accountId)
        {
            SocialComponent socialComponent = accounts.GetAccount(accountId)?.SocialComponent;
            bool isVanilla = sessions.IsVanilla(accountId);
            FriendList friendList = new FriendList
            {
                Friends = GetFriends(accountId)
                    .Select(id => accounts.GetAccount(id))
                    .ToDictionary(acc => acc.AccountId,
                        acc =>
                        {
                            IClientConnection conn = sessions.GetClientConnection(acc.AccountId);
                            SocialComponent.FriendData data = null;
                            socialComponent?.FriendInfo.TryGetValue(acc.AccountId, out data);
                            return new FriendInfo
                            {
                                FriendAccountId = acc.AccountId,
                                FriendHandle = acc.Handle,
                                FriendStatus = GetFriendStatus(socialComponent, acc, isVanilla),
                                IsOnline = conn != null,
                                StatusString = GetStatusString(conn),
                                FriendNote = data?.LastSeenNote,
                                BannerID = acc.AccountComponent.SelectedBackgroundBannerID,
                                EmblemID = acc.AccountComponent.SelectedForegroundBannerID,
                                TitleID = acc.AccountComponent.SelectedTitleID,
                                TitleLevel = acc.AccountComponent.TitleLevels.GetValueOrDefault(acc.AccountComponent.SelectedTitleID, 0),
                                RibbonID = acc.AccountComponent.SelectedRibbonID,
                            };
                        }),
                IsDelta = false
            };

            return friendList;
        }

        private static FriendStatus GetFriendStatus(SocialComponent socialComponent, PersistedAccountData otherAccount, bool isVanilla)
        {
            if (socialComponent is null)
            {
                return FriendStatus.Unknown;
            }
            
            if (socialComponent.IsBlocked(otherAccount.AccountId))
            {
                return FriendStatus.Blocked;
            }

            if (socialComponent.GetIncomingFriendRequests().Contains(otherAccount.AccountId))
            {
                return FriendStatus.RequestReceived;
            }

            if (socialComponent.GetOutgoingFriendRequests().Contains(otherAccount.AccountId))
            {
                return FriendStatus.RequestSent;
            }

            if (isVanilla || socialComponent.FriendInfo.ContainsKey(otherAccount.AccountId))
            {
                return FriendStatus.Friend;
            }

            return FriendStatus.OnlineNonFriend;
        }

        public HashSet<long> GetFriends(long accountId)
        {
            SocialComponent socialComponent = accounts.GetAccount(accountId)?.SocialComponent;
            HashSet<long> result = socialComponent?.FriendInfo.Keys.ToHashSet() ?? new();

            if (socialComponent is not null)
            {
                result.UnionWith(socialComponent.GetIncomingFriendRequests());
                result.UnionWith(socialComponent.GetOutgoingFriendRequests());
                result.UnionWith(socialComponent.GetBlockedAccounts());
            }
            
            if (LobbyConfiguration.AreAllOnlineFriends())
            {
                result.UnionWith(sessions.GetOnlinePlayers().Where(id => id != accountId));
            }

            return result;
        }

        public static string GetStatusString(IClientConnection client)
        {
            if (client == null)
            {
                return "Offline";
            }
            if (client.IsInGame())
            {
                return client.IsInCharacterSelect() ? "Character Select" : Status_InGame;
            }
            if (client.IsInQueue())
            {
                return "Queued";
            }
            if (client.IsInGroup())
            {
                return "GroupChatRoom";  // No localization for "In Group" status so we have to borrow this one
            }
            return client.Status.ToString();
        }

        public PlayerUpdateStatusResponse OnPlayerUpdateStatusRequest(IClientConnection client, PlayerUpdateStatusRequest request)
        {
            bool success = StatusMap.TryGetValue(request.StatusString, out PlayerOnlineStatus status);
            PlayerUpdateStatusResponse response = new PlayerUpdateStatusResponse()
            {
                AccountId = client.AccountId,
                StatusString = request.StatusString,
                ResponseId = request.RequestId,
                Success = success
            };

            if (success)
            {
                client.Status = status;
                MarkForUpdate(client.AccountId);
            }

            return response;
        }

        public static string GetFailTerm(FriendOperation op)
        {
            switch (op)
            {
                case FriendOperation.Accept:
                    return "FailedFriendAccept";
                case FriendOperation.Add:
                    return "FailedFriendAdd";
                case FriendOperation.Reject:
                    return "FailedFriendReject";
                case FriendOperation.Remove:
                    return "FailedFriendRemove";
                case FriendOperation.Block:
                    return "FailedFriendBlock";
                default:
                    return null;
            }
        }

        public void MarkForUpdate(long accountId)
        {
            lock (_pendingUpdate)
            {
                _pendingUpdate.TryAdd(accountId, 0);
            }
        }

        public HashSet<long> GetAndResetPendingUpdate()
        {
            lock (_pendingUpdate)
            {
                HashSet<long> result = _pendingUpdate.Keys.ToHashSet();
                _pendingUpdate.Clear();
                return result;
            }
        }

        public bool AddFriendRequest(long requester, long requestee)
        {
            PersistedAccountData requesterAccount = accounts.GetAccount(requester);
            PersistedAccountData requesteeAccount = accounts.GetAccount(requestee);

            if (requesterAccount is null || requesteeAccount is null)
            {
                log.Error($"Add Friend Request failed: {requester} > {requestee}; {requesterAccount?.Handle} > {requesteeAccount?.Handle}");
                return false;
            }

            if (!TryUpdateBoth(
                    requestee, social => social.AddIncomingFriendRequest(requester),
                    requester, social => social.AddOutgoingFriendRequest(requestee)))
            {
                log.Info($"Add Friend Request failed: {requesterAccount.Handle} > {requesteeAccount.Handle}; no update");
                return false;
            }

            log.Info($"Add Friend Request: {requesterAccount.Handle} > {requesteeAccount.Handle}");
            return true;
        }
    
        public bool RemoveFriendRequest(long requester, long requestee)
        {
            PersistedAccountData requesterAccount = accounts.GetAccount(requester);
            PersistedAccountData requesteeAccount = accounts.GetAccount(requestee);

            if (requesterAccount is null || requesteeAccount is null)
            {
                log.Error($"Remove Friend Request failed: {requester} > {requestee}; {requesterAccount?.Handle} > {requesteeAccount?.Handle}");
                return false;
            }

            if (!TryUpdateBoth(
                    requestee, social => social.RemoveIncomingFriendRequest(requester),
                    requester, social => social.RemoveOutgoingFriendRequest(requestee)))
            {
                log.Info($"Remove Friend Request failed: {requesterAccount.Handle} > {requesteeAccount.Handle}; no update");
                return false;
            }

            log.Info($"Remove Friend Request: {requesterAccount.Handle} > {requesteeAccount.Handle}");
            return true;
        }

        public bool AddFriend(long accountIdA, long accountIdB)
        {
            PersistedAccountData accountA = accounts.GetAccount(accountIdA);
            PersistedAccountData accountB = accounts.GetAccount(accountIdB);

            if (accountA is null || accountB is null)
            {
                log.Error($"Add Friend failed: {accountIdA} + {accountIdB}; {accountA?.Handle} + {accountB?.Handle}");
                return false;
            }

            if (!TryUpdateBoth(
                    accountIdA, social => social.FriendInfo.TryAdd(accountIdB, SocialComponent.FriendData.of(accountB)),
                    accountIdB, social => social.FriendInfo.TryAdd(accountIdA, SocialComponent.FriendData.of(accountA))))
            {
                log.Info($"Add Friend failed: {accountA.Handle} + {accountB.Handle}; no update");
                return false;
            }

            log.Info($"Add Friend: {accountA.Handle} + {accountB.Handle}");
            return true;
        }
    
        public bool RemoveFriend(long accountIdA, long accountIdB)
        {
            PersistedAccountData accountA = accounts.GetAccount(accountIdA);
            PersistedAccountData accountB = accounts.GetAccount(accountIdB);

            if (accountA is null || accountB is null)
            {
                log.Error($"Remove Friend failed: {accountIdA} - {accountIdB}; {accountA?.Handle} - {accountB?.Handle}");
                return false;
            }

            if (!TryUpdateBoth(
                    accountIdA, social => social.FriendInfo.Remove(accountIdB),
                    accountIdB, social => social.FriendInfo.Remove(accountIdA)))
            {
                log.Info($"Remove Friend failed: {accountA.Handle} - {accountB.Handle}; no update");
                return false;
            }

            log.Info($"Remove Friend: {accountA.Handle} - {accountB.Handle}");
            return true;
        }

        // The accounts are changed one after the other, so that their locks are never held together. Returns whether
        // either changed.
        private bool TryUpdateBoth(
            long accountIdA,
            Func<SocialComponent, bool> changeA,
            long accountIdB,
            Func<SocialComponent, bool> changeB)
        {
            bool updated = TryUpdate(accountIdA, changeA);
            updated |= TryUpdate(accountIdB, changeB);
            if (updated)
            {
                notifier.RefreshFriendList(accountIdA);
                notifier.RefreshFriendList(accountIdB);
            }
            return updated;
        }

        // change: returns whether it changed anything
        public bool TryUpdate(long accountId, Func<SocialComponent, bool> change)
        {
            return accounts.TryUpdate(
                accountId, AccountParts.Social, account => change(account.SocialComponent), out _);
        }

        public bool SetFriendNote(long accountId, long friendAccountId, string note)
        {
            PersistedAccountData account = accounts.GetAccount(accountId);
            if (account is null)
            {
                log.Error($"Set Friend Note failed: {accountId} not found");
                return false;
            }
            
            if (!AreFriends(accountId, friendAccountId))
            {
                log.Error($"Set Friend Note failed: {account} is not friends with {friendAccountId}");
                return false;
            }
            
            accounts.Update(
                accountId, AccountParts.Social, acc => acc.SocialComponent.UpdateNote(friendAccountId, note));

            return true;
        }

        public string GetFriendNote(long accountId, long friendAccountId)
        {
            PersistedAccountData account = accounts.GetAccount(accountId);
            if (account is null)
            {
                log.Error($"Get Friend Note failed: {accountId} not found");
                return null;
            }
            
            return account.SocialComponent.GetFriendInfoOrNull(friendAccountId)?.LastSeenNote;
        }

        public bool AreFriends(long accountIdA, long accountIdB)
        {
            PersistedAccountData accountA = accounts.GetAccount(accountIdA);
            PersistedAccountData accountB = accounts.GetAccount(accountIdB);

            if (accountA is null || accountB is null)
            {
                log.Error($"Are Friends failed: {accountIdA} = {accountIdB}; {accountA?.Handle} = {accountB?.Handle}");
                return false;
            }

            bool areFriendsA = accountA.SocialComponent.FriendInfo.ContainsKey(accountIdB);
            bool areFriendsB = accountB.SocialComponent.FriendInfo.ContainsKey(accountIdA);

            if (areFriendsA != areFriendsB)
            {
                log.Error($"Are Friends: {accountIdA} = {accountIdB}; friendship is not mutual, fixing");
                RemoveFriendRequest(accountIdA, accountIdB);
                RemoveFriendRequest(accountIdB, accountIdA);
                AddFriend(accountIdA, accountIdB);
            }

            return areFriendsA || areFriendsB;
        }
    }
}
