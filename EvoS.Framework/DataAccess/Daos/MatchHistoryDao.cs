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
        /// The account's matches of the game type that it played as the sub type (<see cref="MatchEntry.SubType"/>),
        /// created at <see cref="SubTypeQuery.Since"/> or later (<see cref="PersistedCharacterMatchData.CreateDate"/>),
        /// newest first, at most <see cref="SubTypeQuery.Limit"/>. Unlike <see cref="Find(long)"/>, not limited to the
        /// latest matches of any kind.
        /// </summary>
        public List<PersistedCharacterMatchData> FindBySubType(SubTypeQuery query);

        public record SubTypeQuery(
            long AccountId,
            GameType GameType,
            string SubType,
            DateTime Since,
            int Limit);

        public PersistedCharacterMatchData FindByProcessCode(long accountId, string processCode);
        public PersistedCharacterMatchData FindByTimestamp(long accountId, string timestamp);
        public void Save(ICollection<MatchEntry> matchEntries);

        [BsonIgnoreExtraElements]
        public class MatchEntry
        {
            public long AccountId;
            // The sub type the account played the match as: the one it queued for. In an asymmetric game, a player
            // controlling several characters plays its asymmetric sub type, while the game is played, and recorded in
            // MatchComponent.SubTypeLocTag, as the base. An unrated match, one that changes no one's Elo, is recorded
            // as UnratedSubType(the sub type), which no Elo's confidence looks up (Elo.UpdateConfidence). Not in
            // MatchComponent, which is sent to the client.
            public string SubType;
            public PersistedCharacterMatchData Data;

            /// <summary>The <see cref="SubType"/> an unrated match of the sub type is recorded as.</summary>
            public static string UnratedSubType(string subType) => $"Unrated:{subType}";

            // subTypes: the sub type each account played the match as, by account; the game's for one not in it
            // unrated: the match changes no one's Elo
            public static List<MatchEntry> Cons(
                LobbyGameInfo gameInfo,
                LobbyGameSummary gameSummary,
                DateTime matchEndTime,
                IReadOnlyDictionary<long, string> subTypes,
                bool unrated)
            {
                List<long> accountIds = gameSummary.PlayerGameSummaryList.Select(pgs => pgs.AccountId).Distinct().ToList();
                List<MatchEntry> result = new List<MatchEntry>();
                foreach (long accountId in accountIds)
                {
                    PlayerGameSummary playerGameSummary = gameSummary.PlayerGameSummaryList.First(pgs => pgs.AccountId == accountId);
                    string subType = subTypes.GetValueOrDefault(accountId) ?? gameInfo.GameConfig.SelectedSubType?.LocalizedName;
                    result.Add(new MatchEntry
                    {
                        AccountId = accountId,
                        SubType = unrated ? UnratedSubType(subType) : subType,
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