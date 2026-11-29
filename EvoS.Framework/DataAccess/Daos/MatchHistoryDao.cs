using System;
using System.Collections.Generic;
using System.Linq;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Network.Static;
using MongoDB.Bson.Serialization.Attributes;

namespace EvoS.Framework.DataAccess.Daos
{
    public interface MatchHistoryDao
    {
        public const int LIMIT = 100;
        
        public List<PersistedCharacterMatchData> Find(long accountId);
        public List<PersistedCharacterMatchData> Find(long accountId, bool isAfter, DateTime afterTime, int limit);

        /// <summary>
        /// The account's matches of the game type and sub type (as recorded:
        /// <see cref="MatchComponent.SubTypeLocTag"/>) in which it controlled
        /// <see cref="SubTypeQuery.NumControlledCharacters"/> characters
        /// (<see cref="CountControlledCharacters"/>), created at <see cref="SubTypeQuery.Since"/> or later
        /// (<see cref="PersistedCharacterMatchData.CreateDate"/>), newest first, at most
        /// <see cref="SubTypeQuery.Limit"/>. Unlike <see cref="Find(long)"/>, not limited to the latest matches of any
        /// kind.
        /// </summary>
        public List<PersistedCharacterMatchData> FindBySubType(SubTypeQuery query);

        public record SubTypeQuery(
            long AccountId,
            GameType GameType,
            string SubType,
            int NumControlledCharacters,
            DateTime Since,
            int Limit);

        /// <summary>
        /// The characters the account controlled in the match: its actors (the game server reports one for each
        /// character a player controls, the bots of a ControlAllBots sub type included). A match recorded without
        /// actors counts as one.
        /// </summary>
        public static int CountControlledCharacters(MatchComponent match)
        {
            return Math.Max(1, match.Actors?.Count(actor => actor.IsPlayer) ?? 0);
        }
        public PersistedCharacterMatchData FindByProcessCode(long accountId, string processCode);
        public PersistedCharacterMatchData FindByTimestamp(long accountId, string timestamp);
        public void Save(ICollection<MatchEntry> matchEntries);

        [BsonIgnoreExtraElements]
        public class MatchEntry
        {
            public long AccountId;
            public PersistedCharacterMatchData Data;

            public static List<MatchEntry> Cons(LobbyGameInfo gameInfo, LobbyGameSummary gameSummary, DateTime matchEndTime)
            {
                List<long> accountIds = gameSummary.PlayerGameSummaryList.Select(pgs => pgs.AccountId).Distinct().ToList();
                List<MatchEntry> result = new List<MatchEntry>();
                foreach (long accountId in accountIds)
                {
                    PlayerGameSummary playerGameSummary = gameSummary.PlayerGameSummaryList.First(pgs => pgs.AccountId == accountId);
                    result.Add(new MatchEntry
                    {
                        AccountId = accountId,
                        Data = new PersistedCharacterMatchData
                        {
                            CreateDate = new DateTime(gameInfo.CreateTimestamp),
                            GameServerProcessCode = gameInfo.GameServerProcessCode,
                            MatchComponent = new MatchComponent(gameInfo, gameSummary, accountId, matchEndTime),
                            MatchDetailsComponent = new MatchDetailsComponent(playerGameSummary),
                            MatchFreelancerStats = new MatchFreelancerStats(playerGameSummary),
                            SchemaVersion = new SchemaVersion<MatchSchemaChange>(),
                            UpdateDate = DateTime.UtcNow
                        }
                    });
                }

                return result;
            }
        }
    }
}