using System;
using EvoS.Framework;
using EvoS.Framework.DataAccess.Daos;
using log4net;

namespace CentralServer.LobbyServer
{
    public class UsernameRequestManager(RegistrationCodeDao registrationCodes, LoginDao logins, TimeProvider time)
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(UsernameRequestManager));

        public event Action<RegistrationCodeDao.RegistrationCodeEntry> OnApproved = delegate { };
        public event Action<RegistrationCodeDao.RegistrationCodeEntry> OnDeclined = delegate { };

        public enum Result
        {
            Success,
            NotFound,
            UsernameTaken
        }

        public Result Approve(
            ulong discordUserId,
            string username,
            long adminAccountId,
            string adminLabel,
            out RegistrationCodeDao.RegistrationCodeEntry entry)
        {
            entry = registrationCodes.FindRequestByDiscordUser(discordUserId, username);
            if (entry is null || entry.State != RegistrationCodeDao.RegistrationState.Requested)
            {
                return Result.NotFound;
            }

            if (logins.Find(entry.IssuedTo) is not null)
            {
                return Result.UsernameTaken;
            }

            log.Info($"CONFIRM USERNAME REQUEST by {adminLabel}: {entry.IssuedTo}");
            entry.State = RegistrationCodeDao.RegistrationState.Issued;
            entry.IssuedBy = adminAccountId;
            entry.IssuedAt = time.GetUtcNow().UtcDateTime;
            entry.ExpiresAt = EvosConfiguration.GetRegistrationCodeLifetime().Ticks > 0
                ? entry.IssuedAt.Add(EvosConfiguration.GetRegistrationCodeLifetime())
                : DateTime.MaxValue;
            registrationCodes.Save(entry);

            OnApproved(entry);
            return Result.Success;
        }

        public Result Decline(
            ulong discordUserId,
            string username,
            string reason,
            long adminAccountId,
            string adminLabel,
            out RegistrationCodeDao.RegistrationCodeEntry entry)
        {
            entry = registrationCodes.FindRequestByDiscordUser(discordUserId, username);
            if (entry is null || entry.State != RegistrationCodeDao.RegistrationState.Requested)
            {
                return Result.NotFound;
            }

            log.Info($"DECLINE USERNAME REQUEST by {adminLabel}: {entry.IssuedTo}");
            entry.State = RegistrationCodeDao.RegistrationState.Declined;
            entry.IssuedBy = adminAccountId;
            entry.DeclineReason = reason;
            registrationCodes.Save(entry);

            OnDeclined(entry);
            return Result.Success;
        }
    }
}
