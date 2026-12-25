using System;
using System.Collections.Generic;
using EvoS.Framework.DataAccess.Daos;

namespace CentralServer.LobbyServer.Chat;

/// <summary>Admins' messages to players, shown at their next login.</summary>
public class AdminMessageManager(AdminMessageDao messages, TimeProvider time)
{
    public string PopAdminMessage(long accountId)
    {
        AdminMessageDao.AdminMessage msg = messages.FindPending(accountId);
        if (msg is null)
        {
            return null;
        }

        msg.viewed = true;
        msg.viewedAt = time.GetUtcNow().UtcDateTime;
        messages.Save(msg);
        
        return msg.message;
    }

    public void SendAdminMessage(long accountId, long adminAccountId, string message)
    {
        AdminMessageDao.AdminMessage msg = new AdminMessageDao.AdminMessage
        {
            accountId = accountId,
            adminAccountId = adminAccountId,
            message = message,
            createdAt = time.GetUtcNow().UtcDateTime
        };
        messages.Save(msg);
    }

    public List<AdminMessageDao.AdminMessage> GetAdminMessages(long accountId)
    {
        return messages.Find(accountId);
    }
}