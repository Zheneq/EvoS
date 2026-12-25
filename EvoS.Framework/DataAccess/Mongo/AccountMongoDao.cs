using System;
using System.Collections.Generic;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;
using MongoDB.Driver;

namespace EvoS.Framework.DataAccess.Mongo
{
    public class AccountMongoDao : MongoDao<long, PersistedAccountData>, AccountStore
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(AccountMongoDao));
        
        public AccountMongoDao() : base("accounts")
        {
        }

        public PersistedAccountData GetAccount(long accountId)
        {
            return findById(accountId);
        }

        public void CreateAccount(PersistedAccountData data)
        {
            log.Info($"New player {data.AccountId}: {data}");
            insert(data.AccountId, data);
        }

        public void Save(PersistedAccountData data, AccountParts parts)
        {
            List<UpdateDefinition<PersistedAccountData>> updates = [u.Set(x => x.UpdateDate, data.UpdateDate)];
            if (parts.HasFlag(AccountParts.Account))
            {
                updates.Add(u.Set(x => x.AccountComponent, data.AccountComponent));
            }
            if (parts.HasFlag(AccountParts.Admin))
            {
                updates.Add(u.Set(x => x.AdminComponent, data.AdminComponent));
            }
            if (parts.HasFlag(AccountParts.Bank))
            {
                updates.Add(u.Set(x => x.BankComponent, data.BankComponent));
            }
            if (parts.HasFlag(AccountParts.Social))
            {
                updates.Add(u.Set(x => x.SocialComponent, data.SocialComponent));
            }
            if (parts.HasFlag(AccountParts.Experience))
            {
                updates.Add(u.Set(x => x.ExperienceComponent, data.ExperienceComponent));
            }
            if (parts.HasFlag(AccountParts.Characters))
            {
                updates.Add(u.Set(x => x.CharacterData, data.CharacterData));
            }
            if (parts.HasFlag(AccountParts.ApiKey))
            {
                updates.Add(u.Set(x => x.ApiKey, data.ApiKey));
            }
            c.UpdateOne(Key(data.AccountId), u.Combine(updates));
        }

        public long GetUserCountWithLoginsSince(DateTime dateTime)
        {
            return c.CountDocuments(f.Gte("AdminComponent.LastLogin", dateTime));
        }
        
        public long GetUserCount()
        {
            return c.CountDocuments(f.Empty);
        }
    }
} 