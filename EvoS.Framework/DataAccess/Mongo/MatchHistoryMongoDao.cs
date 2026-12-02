using System;
using System.Collections.Generic;
using System.Diagnostics;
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
            // FindBySubType: walks the account's matches of the sub type, newest first, from its start time on. Leading
            // with SubType, so that the start's check for the entries saved without it reads only the null keys.
            new CreateIndexModel<MatchHistoryDao.MatchEntry>(Builders<MatchHistoryDao.MatchEntry>.IndexKeys
                .Ascending(entry => entry.SubType)
                .Ascending(entry => entry.AccountId)
                .Ascending(entry => entry.Data.MatchComponent.GameType)
                .Descending(entry => entry.Data.CreateDate)))
        {
            DropIndexIfExists(new BsonDocument
            {
                { "AccountId", 1 },
                { "Data.MatchComponent.GameType", 1 },
                { "Data.MatchComponent.SubTypeLocTag", 1 },
                { "Data.CreateDate", -1 },
            });
            BackfillSubTypes();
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
            return c.Find(SubTypeFilter(query))
                .SortByDescending(e => e.Data.CreateDate)
                .Limit(query.Limit)
                .Project(e => e.Data)
                .ToList();
        }

        internal static FilterDefinition<MatchHistoryDao.MatchEntry> SubTypeFilter(MatchHistoryDao.SubTypeQuery query)
        {
            return f.And(
                f.Eq(e => e.SubType, query.SubType),
                f.Eq(e => e.AccountId, query.AccountId),
                f.Eq(e => e.Data.MatchComponent.GameType, query.GameType),
                f.Gte(e => e.Data.CreateDate, query.Since));
        }

        // The characters the account controlled in the match: its actors (the game server reports one for each
        // character a player controls, the bots of a ControlAllBots sub type included), at least one
        private static BsonDocument ControlledCharacters()
        {
            BsonDocument actors = new("$ifNull", new BsonArray { "$Data.MatchComponent.Actors", new BsonArray() });
            BsonDocument playerActors = new("$filter", new BsonDocument
            {
                { "input", actors },
                { "cond", "$$this.IsPlayer" },
            });
            return new BsonDocument("$max", new BsonArray { 1, new BsonDocument("$size", playerActors) });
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
        
        // Backfill the new fields
        internal static FilterDefinition<MatchHistoryDao.MatchEntry> MissingSubType => f.Exists(e => e.SubType, false);

        // Every PvP match since then has been recorded with its sub type (MatchComponent.SubTypeLocTag). The production
        // history's last one recorded without it is of 2025-09-03.
        internal static readonly DateTime SubTypesRecordedSince = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // What the start looks for to fill in: a PvP match since SubTypesRecordedSince saved without SubType, which only
        // Elo reads, for PvP only. The entries filled in with null (no sub type recorded: most of the production history
        // before then, and custom games now and then) share the index's null keys with the ones missing it; these
        // bounds skip them on the index without reading them. A build that leaves entries without SubType saves PvP
        // matches too, and the fill-in then takes every entry missing it.
        internal static FilterDefinition<MatchHistoryDao.MatchEntry> ToFillIn => f.And(
            MissingSubType,
            f.Eq(e => e.Data.MatchComponent.GameType, GameType.PvP),
            f.Gte(e => e.Data.CreateDate, SubTypesRecordedSince));

        // The asymmetric sub types of Config/GameSubTypes/AsymmetricPvP.json, by base and characters controlled: the
        // sub types of the PvP games saved without SubType that were recorded as the base or as one of them. Fixed, as
        // the entries are.
        internal static readonly (string Base, int NumControlledCharacters, string SubType)[] AsymmetricSubTypes =
        [
            ("Deathmatch@SubTypes", 2, "Asymmetric2Deathmatch@SubTypes"),
            ("Deathmatch@SubTypes", 3, "Asymmetric3Deathmatch@SubTypes"),
            ("Deathmatch@SubTypes", 4, "Asymmetric4Deathmatch@SubTypes"),
            ("RankedCustom@SubTypes", 2, "Asymmetric2Draft@SubTypes"),
            ("RankedCustom@SubTypes", 3, "Asymmetric3Draft@SubTypes"),
            ("RankedCustom@SubTypes", 4, "Asymmetric4Draft@SubTypes"),
        ];

        private void BackfillSubTypes()
        {
            try
            {
                if (!c.Find(ToFillIn).Limit(1).Any())
                {
                    return;
                }

                log.Info("Filling in the sub types played in the match history...");
                Stopwatch stopwatch = Stopwatch.StartNew();
                BsonDocument asymmetricBase = AsymmetricBase();
                // Both from the entry as it was
                PipelineDefinition<MatchHistoryDao.MatchEntry, MatchHistoryDao.MatchEntry> set = new[]
                {
                    new BsonDocument("$set", new BsonDocument
                    {
                        { "SubType", PlayedSubType(asymmetricBase) },
                        { "Data.MatchComponent.SubTypeLocTag", RecordedSubType(asymmetricBase) },
                    }),
                };
                UpdateResult result = c.UpdateMany(MissingSubType, u.Pipeline(set));
                log.Info($"Filled in the sub types played in {result.ModifiedCount} matches in {stopwatch.Elapsed}");
            }
            catch (Exception e)
            {
                log.Error("Failed to fill in the sub types played in the match history", e);
                throw;
            }
        }

        // The base (AsymmetricSubTypes) of a PvP match recorded as an asymmetric sub type or its base, else null. Until
        // 2026-11-28 a game was recorded as the sub type of the player last sent its game info, which made every
        // player's entry of an asymmetric game name the sub type of one of them; before 2026-07-10 an asymmetric game
        // was started as an asymmetric sub type.
        private BsonDocument AsymmetricBase()
        {
            BsonValue pvp = f.Eq(e => e.Data.MatchComponent.GameType, GameType.PvP)
                .Render(new RenderArgs<MatchHistoryDao.MatchEntry>(c.DocumentSerializer, c.Settings.SerializerRegistry))
                ["Data.MatchComponent.GameType"];
            BsonArray branches = new(AsymmetricSubTypes.GroupBy(asymmetric => asymmetric.Base).Select(family => new BsonDocument
            {
                {
                    "case", new BsonDocument("$and", new BsonArray
                    {
                        new BsonDocument("$eq", new BsonArray { "$Data.MatchComponent.GameType", pvp }),
                        new BsonDocument("$in", new BsonArray
                        {
                            "$Data.MatchComponent.SubTypeLocTag",
                            new BsonArray(family.Select(asymmetric => asymmetric.SubType).Prepend(family.Key)),
                        }),
                    })
                },
                { "then", family.Key },
            }));
            return new BsonDocument("$switch", new BsonDocument
            {
                { "branches", branches },
                { "default", BsonNull.Value },
            });
        }

        // For a match recorded as an asymmetric sub type or its base (asymmetricBase), the one the characters controlled
        // stand for, the base for one; else the sub type as recorded; null, not missing, if none was, so that the entry
        // is not filled in again
        private static BsonDocument PlayedSubType(BsonDocument asymmetricBase)
        {
            BsonArray branches = new(AsymmetricSubTypes.Select(asymmetric => new BsonDocument
            {
                {
                    "case", new BsonDocument("$and", new BsonArray
                    {
                        new BsonDocument("$eq", new BsonArray { "$$base", asymmetric.Base }),
                        new BsonDocument("$eq", new BsonArray { "$$characters", asymmetric.NumControlledCharacters }),
                    })
                },
                { "then", asymmetric.SubType },
            }));
            return new BsonDocument("$let", new BsonDocument
            {
                {
                    "vars", new BsonDocument
                    {
                        { "base", asymmetricBase },
                        { "characters", ControlledCharacters() },
                    }
                },
                {
                    "in", new BsonDocument("$switch", new BsonDocument
                    {
                        { "branches", branches },
                        {
                            "default", new BsonDocument("$ifNull", new BsonArray
                            {
                                "$$base",
                                new BsonDocument("$ifNull", new BsonArray { "$Data.MatchComponent.SubTypeLocTag", BsonNull.Value }),
                            })
                        },
                    })
                },
            });
        }

        // The sub type the match is recorded as, as a game is now: an asymmetric one as its base (asymmetricBase)
        private static BsonDocument RecordedSubType(BsonDocument asymmetricBase)
        {
            return new BsonDocument("$ifNull", new BsonArray { asymmetricBase, "$Data.MatchComponent.SubTypeLocTag" });
        }
    }
} 