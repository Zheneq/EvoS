using System;
using EvoS.Framework.DataAccess;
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

        if (IsBanOver(account.AdminComponent)
            && TryUpdate(accountId, IsBanOver, admin => admin.Locked = false))
        {
            log.Info($"UNBAN {account.Handle}: time out");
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

        if (IsMuteOver(account.AdminComponent)
            && TryUpdate(accountId, IsMuteOver, admin => admin.Muted = false))
        {
            log.Info($"UNMUTE {account.Handle}: time out");
        }
    }

    private bool IsBanOver(AdminComponent admin) => admin.Locked && admin.LockedUntil <= time.GetUtcNow().UtcDateTime;

    private bool IsMuteOver(AdminComponent admin) => admin.Muted && admin.MutedUntil <= time.GetUtcNow().UtcDateTime;

    // Checks again on the copy: an admin may have set a new penalty since
    private bool TryUpdate(long accountId, Predicate<AdminComponent> isOver, Action<AdminComponent> lift)
    {
        return accounts.TryUpdate(
            accountId,
            AccountParts.Admin,
            account =>
            {
                if (!isOver(account.AdminComponent))
                {
                    return false;
                }
                lift(account.AdminComponent);
                return true;
            },
            out _);
    }
}
