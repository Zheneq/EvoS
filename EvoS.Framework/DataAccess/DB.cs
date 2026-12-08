using System;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.DataAccess.Mock;
using EvoS.Framework.DataAccess.Mongo;
using log4net;

namespace EvoS.Framework.DataAccess
{
    public class DB
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(DB));
        
        private static readonly Lazy<DB> Instance = new(() =>
        {
            EvosConfiguration.DBType type = EvosConfiguration.GetDBConfig().Type;
            log.Info(type == EvosConfiguration.DBType.Mongo
                ? "Using MongoDB"
                : "Not using any database, no data will be persisted");
            return new DB(type);
        });

        public readonly AccountDao AccountDao;
        public readonly LoginDao LoginDao;
        public readonly MatchHistoryDao MatchHistoryDao;
        public readonly RegistrationCodeDao RegistrationCodeDao;
        public readonly AdminMessageDao AdminMessageDao;
        public readonly MiscDao MiscDao;
        public readonly UserFeedbackDao UserFeedbackDao;
        public readonly ChatHistoryDao ChatHistoryDao;
        public readonly ClientErrorDao ClientErrorDao;
        public readonly ClientErrorReportDao ClientErrorReportDao;
        public readonly UserMetadataDao UserMetadataDao;
        public readonly GameServerKeyDao GameServerKeyDao;
        public readonly ServiceTokenDao ServiceTokenDao;
        public readonly ConfirmationPromptDao ConfirmationPromptDao;
        private DB(EvosConfiguration.DBType type)
        {
            switch (type)
            {
                case EvosConfiguration.DBType.Mongo:
                    AccountDao = new AccountDaoCached(new AccountMongoDao());
                    LoginDao = new LoginDaoCached(new LoginMongoDao());
                    MatchHistoryDao = new MatchHistoryDaoCached(new MatchHistoryMongoDao());
                    RegistrationCodeDao = new RegistrationCodeDaoCached(new RegistrationCodeMongoDao());
                    AdminMessageDao = new AdminMessageMongoDao();
                    MiscDao = new MiscMongoDao();
                    UserFeedbackDao = new UserFeedbackMongoDao();
                    ChatHistoryDao = new ChatHistoryMongoDao();
                    ClientErrorDao = new ClientErrorDaoCached(new ClientErrorMongoDao());
                    ClientErrorReportDao = new ClientErrorReportMongoDao();
                    UserMetadataDao = new UserMetadataMongoDao();
                    GameServerKeyDao = new GameServerKeyMongoDao();
                    ServiceTokenDao = new ServiceTokenMongoDao();
                    ConfirmationPromptDao = new ConfirmationPromptMongoDao();
                    break;
                case EvosConfiguration.DBType.None:
                    AccountDao = new AccountDaoCached(new AccountMockDao());
                    LoginDao = new LoginDaoCached(new LoginMockDao());
                    MatchHistoryDao = new MatchHistoryDaoCached(new MatchHistoryMockDao());
                    RegistrationCodeDao = new RegistrationCodeDaoCached(new RegistrationCodeMockDao());
                    AdminMessageDao = new AdminMessageDaoCached(new AdminMessageMockDao());
                    MiscDao = new MiscDaoCached(new MiscMockDao());
                    UserFeedbackDao = new UserFeedbackMockDao();
                    ChatHistoryDao = new ChatHistoryMockDao();
                    ClientErrorDao = new ClientErrorDaoCached(new ClientErrorMockDao());
                    ClientErrorReportDao = new ClientErrorReportMockDao();
                    UserMetadataDao = new UserMetadataMockDao();
                    GameServerKeyDao = new GameServerKeyMockDao();
                    ServiceTokenDao = new ServiceTokenMockDao();
                    ConfirmationPromptDao = new ConfirmationPromptMockDao();
                    break;
            }
        }

        public static DB Get()
        {
            return Instance.Value;
        }

        /// <summary>A fresh set of in-memory DAOs that shares nothing with <see cref="Get"/>.</summary>
        public static DB CreateInMemory()
        {
            return new DB(EvosConfiguration.DBType.None);
        }
    }
}