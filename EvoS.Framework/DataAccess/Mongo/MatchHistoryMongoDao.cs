using System;
using System.Collections.Generic;
using System.Linq;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.Static;
using log4net;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EvoS.Framework.DataAccess.Mongo
{
    public class MatchHistoryMongoDao : MongoDao<long, MatchHistoryDao.MatchEntry>, MatchHistoryDao
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(MatchHistoryMongoDao));
        
        public MatchHistoryMongoDao() : base(
            "match_history", 
            new CreateIndexModel<MatchHistoryDao.MatchEntry>(Builders<MatchHistoryDao.MatchEntry>.IndexKeys
                .Ascending(entry => entry.AccountId)
                .Descending(entry => entry.Data.CreateDate)),
            new CreateIndexModel<MatchHistoryDao.MatchEntry>(Builders<MatchHistoryDao.MatchEntry>.IndexKeys
                .Ascending(entry => entry.AccountId)
                .Ascending(entry => entry.Data.GameServerProcessCode)),
            // FindBySubType: walks the sub type's matches of the account, newest first, from its start time on
            new CreateIndexModel<MatchHistoryDao.MatchEntry>(Builders<MatchHistoryDao.MatchEntry>.IndexKeys
                .Ascending(entry => entry.AccountId)
                .Ascending(entry => entry.Data.MatchComponent.GameType)
                .Ascending(entry => entry.Data.MatchComponent.SubTypeLocTag)
                .Descending(entry => entry.Data.CreateDate)))
        {
        }

        public List<PersistedCharacterMatchData> Find(long accountId)
        {
            return c.Find(
                f.Eq("AccountId", accountId))
                .SortByDescending(m => m.Data.CreateDate)
                .Limit(MatchHistoryDao.LIMIT)
                .Project(m => m.Data)
                .ToList();
        }

        public List<PersistedCharacterMatchData> FindBySubType(MatchHistoryDao.SubTypeQuery query)
        {
            return c.Find(f.And(
                    f.Eq(e => e.AccountId, query.AccountId),
                    f.Eq(e => e.Data.MatchComponent.GameType, query.GameType),
                    f.Eq(e => e.Data.MatchComponent.SubTypeLocTag, query.SubType),
                    f.Gte(e => e.Data.CreateDate, query.Since),
                    ControlledCharacters(query.NumControlledCharacters)))
                .SortByDescending(e => e.Data.CreateDate)
                .Limit(query.Limit)
                .Project(e => e.Data)
                .ToList();
        }

        // Counted as MatchHistoryDao.CountControlledCharacters does: the actors that are the player's, at least one
        private static FilterDefinition<MatchHistoryDao.MatchEntry> ControlledCharacters(int count)
        {
            BsonDocument actors = new("$ifNull", new BsonArray { "$Data.MatchComponent.Actors", new BsonArray() });
            BsonDocument playerActors = new("$filter", new BsonDocument
            {
                { "input", actors },
                { "cond", "$$this.IsPlayer" },
            });
            BsonDocument controlled = new("$max", new BsonArray { 1, new BsonDocument("$size", playerActors) });
            return new BsonDocument("$expr", new BsonDocument("$eq", new BsonArray { controlled, count }));
        }

        public PersistedCharacterMatchData FindByProcessCode(long accountId, string processCode)
        {
            return c.Find(
                f.And(
                        f.Eq("AccountId", accountId),
                        f.Eq("Data.GameServerProcessCode", processCode)))
                .Project(m => m.Data)
                .FirstOrDefault();
        }

        public PersistedCharacterMatchData FindByTimestamp(long accountId, string timestamp)
        {
            DateTime? date = GameUtils.ParseGameId(timestamp);
            if (!date.HasValue)
            {
                log.Error($"Invalid timestamp: {timestamp}");
                return null;
            }
            
            return c.Find(
                    f.And(
                        f.Eq(e => e.AccountId, accountId),
                        f.Gte(e => e.Data.CreateDate, date)))
                .SortBy(e => e.Data.CreateDate)
                .Project(m => m.Data)
                .FirstOrDefault();
        }

        public List<PersistedCharacterMatchData> Find(long accountId, bool isAfter, DateTime time, int limit)
        {
            if (isAfter)
            {
                return c
                    .Find(f.And(
                        f.Gte(e => e.Data.CreateDate, time),
                        f.Eq(e => e.AccountId, accountId)
                    ))
                    .Sort(s.Ascending(e => e.Data.CreateDate))
                    .Limit(limit)
                    .ToList()
                    .Select(e => e.Data)
                    .ToList();
            }
            else
            {
                List<PersistedCharacterMatchData> entries = c
                    .Find(f.And(
                        f.Lte(e => e.Data.CreateDate, time),
                        f.Eq(e => e.AccountId, accountId)
                    ))
                    .Sort(s.Descending(e => e.Data.CreateDate))
                    .Limit(limit)
                    .ToList()
                    .Select(e => e.Data)
                    .ToList();
                entries.Reverse();
                return entries;
            }
        }

        public void Save(ICollection<MatchHistoryDao.MatchEntry> matchEntries)
        {
            if (!matchEntries.IsNullOrEmpty())
            {
                c.InsertMany(matchEntries);
            }
        }
    }
} 