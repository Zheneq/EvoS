using System;
using CentralServer.LobbyServer.Chat;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using log4net;
using PendingShutdownType = CentralServer.CentralServer.PendingShutdownType;

namespace CentralServer.LobbyServer
{
    /// <summary>What admins do to players and to the server. Raises an event for each, which Discord listens to.</summary>
    public class AdminManager(
        AccountDao accounts,
        AdminMessageManager messages,
        ISessionRegistry sessions,
        IMatchmakingManager matchmaking,
        CustomGameManager customGames,
        IQueuePenaltyManager queuePenalties,
        ILobbyShutdown shutdown,
        TimeProvider time)
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(AdminManager));
        
        public event Action<long, AdminComponent.AdminActionRecord> OnAdminAction = delegate {};
        public event Action<long, long, string> OnAdminMessage = delegate {};
        // For these three, the admin's account comes first
        public event Action<long, bool> OnPauseQueue = delegate {};
        public event Action<long, PendingShutdownType> OnScheduleShutdown = delegate {};
        public event Action<long, long> OnClearQueuePenalties = delegate {};

        public bool Mute(long accountId, TimeSpan duration, string adminUsername, string description)
        {
            DateTime now = time.GetUtcNow().UtcDateTime;
            bool muted = duration.Ticks > 0;
            AdminComponent.AdminActionRecord record = new AdminComponent.AdminActionRecord
            {
                AdminUsername = adminUsername,
                ActionType = muted ? AdminComponent.AdminActionType.Mute : AdminComponent.AdminActionType.Unmute,
                Duration = duration,
                Description = description,
                Time = now,
            };
            PersistedAccountData account = accounts.Update(accountId, AccountParts.Admin, acc =>
            {
                acc.AdminComponent.AdminActions.Add(record);
                acc.AdminComponent.MutedUntil = now + duration;
                acc.AdminComponent.Muted = muted;
            });
            if (account == null)
            {
                log.Error($"Cannot mute: account {accountId} not found");
                return false;
            }
            
            string logString = muted
                ? $"MUTE {account.Handle} for {duration}"
                : $"UNMUTE {account.Handle}";
            log.Info($"{logString} by {adminUsername}: {description}");
            OnAdminAction(accountId, record);
            return true;
        }

        public bool Ban(long accountId, TimeSpan duration, string adminUsername, string description)
        {
            DateTime now = time.GetUtcNow().UtcDateTime;
            bool banned = duration.Ticks > 0;
            AdminComponent.AdminActionRecord record = new AdminComponent.AdminActionRecord
            {
                AdminUsername = adminUsername,
                ActionType = banned ? AdminComponent.AdminActionType.Lock : AdminComponent.AdminActionType.Unlock,
                Duration = duration,
                Description = description,
                Time = now,
            };
            PersistedAccountData account = accounts.Update(accountId, AccountParts.Admin, acc =>
            {
                acc.AdminComponent.AdminActions.Add(record);
                acc.AdminComponent.LockedUntil = now + duration;
                acc.AdminComponent.Locked = banned;
            });
            if (account == null)
            {
                log.Error($"Cannot ban: account {accountId} not found");
                return false;
            }
            
            string logString = banned
                ? $"BAN {account.Handle} for {duration}"
                : $"UNBAN {account.Handle}";
            log.Info($"{logString} by {adminUsername}: {description}");
            OnAdminAction(accountId, record);

            IClientConnection conn = sessions.GetClientConnection(accountId);
            if (conn != null)
            {
                log.Info($"KICK {account.Handle} by {adminUsername}: {description}");
                conn.CloseConnection();
            }
            else
            {
                log.Info($"{account.Handle} is currently offline");
            }

            return true;
        }

        public bool SendAdminMessage(long accountId, long adminAccountId, string msg)
        {
            PersistedAccountData account = accounts.GetAccount(accountId);
            if (account == null)
            {
                log.Error($"Cannot send admin message: account {accountId} not found");
                return false;
            }
            
            messages.SendAdminMessage(accountId, adminAccountId, msg);
            
            OnAdminMessage(accountId, adminAccountId, msg);
            return true;
        }

        public void PauseQueue(long adminAccountId, bool paused)
        {
            matchmaking.Enabled = !paused;
            customGames.Enabled = !paused;
            OnPauseQueue(adminAccountId, paused);
        }

        public void ScheduleShutdown(long adminAccountId, PendingShutdownType type)
        {
            shutdown.Request(type);
            OnScheduleShutdown(adminAccountId, type);
        }

        public bool ClearQueuePenalties(long adminAccountId, long accountId)
        {
            bool success = queuePenalties.ClearQueuePenalties(accountId);
            if (success)
            {
                OnClearQueuePenalties(adminAccountId, accountId);
            }
            return success;
        }
    }
}
