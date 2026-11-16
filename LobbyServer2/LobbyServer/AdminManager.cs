using System;
using System.Threading;
using System.Threading.Tasks;
using CentralServer.LobbyServer.Admin;
using CentralServer.LobbyServer.Chat;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer
{
    class AdminManager
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(AdminManager));
        
        public event Action<long, AdminComponent.AdminActionRecord> OnAdminAction = delegate {};
        public event Action<long, long, string> OnAdminMessage = delegate {};
        
        private readonly CancellationTokenSource cancelTokenSource = new CancellationTokenSource();
        private AccountPenaltyExpiry _penaltyExpiry;

        private static AdminManager _instance;

        public static AdminManager Get()
        {
            return _instance ??= new AdminManager();
        }
        
        // The container's instance, from CentralServer.Init
        public void Start(AccountPenaltyExpiry penaltyExpiry)
        {
            _penaltyExpiry = penaltyExpiry;
            _ = UpdateMutedLoop(cancelTokenSource.Token);
        }

        private async Task UpdateMutedLoop(CancellationToken cancelToken)
        {
            while (true)
            {
                if (cancelToken.IsCancellationRequested) return;
                UpdateMuted();
                await Task.Delay(300_000, cancelToken);
            }
        }

        private void UpdateMuted()
        {
            foreach (long accountId in SessionManager.GetOnlinePlayers())
            {
                _penaltyExpiry.RefreshMute(accountId);
            }
        }

        public bool Mute(long accountId, TimeSpan duration, string adminUsername, string description)
        {
            PersistedAccountData account = DB.Get().AccountDao.GetAccount(accountId);
            if (account == null)
            {
                log.Error($"Cannot mute: account {accountId} not found");
                return false;
            }
            
            DateTime time = DateTime.UtcNow;
            bool muted = duration.Ticks > 0;
            AdminComponent.AdminActionRecord record = new AdminComponent.AdminActionRecord
            {
                AdminUsername = adminUsername,
                ActionType = muted ? AdminComponent.AdminActionType.Mute : AdminComponent.AdminActionType.Unmute,
                Duration = duration,
                Description = description,
                Time = time,
            };
            account.AdminComponent.AdminActions.Add(record);
            account.AdminComponent.MutedUntil = time + duration;
            account.AdminComponent.Muted = muted;
            DB.Get().AccountDao.UpdateAdminComponent(account);
            
            string logString = muted
                ? $"MUTE {account.Handle} for {duration}"
                : $"UNMUTE {account.Handle}";
            log.Info($"{logString} by {adminUsername}: {description}");
            OnAdminAction(accountId, record);
            return true;
        }

        public bool Ban(long accountId, TimeSpan duration, string adminUsername, string description)
        {
            PersistedAccountData account = DB.Get().AccountDao.GetAccount(accountId);
            if (account == null)
            {
                log.Error($"Cannot ban: account {accountId} not found");
                return false;
            }
            
            DateTime time = DateTime.UtcNow;
            bool banned = duration.Ticks > 0;
            AdminComponent.AdminActionRecord record = new AdminComponent.AdminActionRecord
            {
                AdminUsername = adminUsername,
                ActionType = banned ? AdminComponent.AdminActionType.Lock : AdminComponent.AdminActionType.Unlock,
                Duration = duration,
                Description = description,
                Time = time,
            };
            account.AdminComponent.AdminActions.Add(record);
            account.AdminComponent.LockedUntil = time + duration;
            account.AdminComponent.Locked = banned;
            DB.Get().AccountDao.UpdateAdminComponent(account);
            
            string logString = banned
                ? $"BAN {account.Handle} for {duration}"
                : $"UNBAN {account.Handle}";
            log.Info($"{logString} by {adminUsername}: {description}");
            OnAdminAction(accountId, record);

            IClientConnection conn = SessionManager.GetClientConnection(accountId);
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
            PersistedAccountData account = DB.Get().AccountDao.GetAccount(accountId);
            if (account == null)
            {
                log.Error($"Cannot send admin message: account {accountId} not found");
                return false;
            }
            
            AdminMessageManager.SendAdminMessage(accountId, adminAccountId, msg);
            
            OnAdminMessage(accountId, adminAccountId, msg);
            return true;
        }
    }
}
