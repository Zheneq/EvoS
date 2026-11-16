using System;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.Admin;

/// <summary>
/// Clears bans and mutes that have run out. Depends on nothing but the account store and the clock, so the session
/// registry checks a ban on login through it without depending on <see cref="AdminManager"/>.
/// </summary>
public class AccountPenaltyExpiry(AccountDao accounts, TimeProvider time)
{
    private static readonly ILog log = LogManager.GetLogger(typeof(AccountPenaltyExpiry));

    public void Refresh(long accountId)
    {
        RefreshBan(accountId);
        RefreshMute(accountId);
    }

    public void RefreshBan(long accountId)
    {
        PersistedAccountData account = accounts.GetAccount(accountId);
        if (account == null)
        {
            log.Warn($"Cannot update banned status: account {accountId} not found");
            return;
        }

        if (account.AdminComponent.Locked && account.AdminComponent.LockedUntil <= time.GetUtcNow().UtcDateTime)
        {
            log.Info($"UNBAN {account.Handle}: time out");
            account.AdminComponent.Locked = false;
            accounts.UpdateAdminComponent(account);
        }
    }

    public void RefreshMute(long accountId)
    {
        PersistedAccountData account = accounts.GetAccount(accountId);
        if (account == null)
        {
            log.Warn($"Cannot update muted status: account {accountId} not found");
            return;
        }

        if (account.AdminComponent.Muted && account.AdminComponent.MutedUntil <= time.GetUtcNow().UtcDateTime)
        {
            log.Info($"UNMUTE {account.Handle}: time out");
            account.AdminComponent.Muted = false;
            accounts.UpdateAdminComponent(account);
        }
    }
}
