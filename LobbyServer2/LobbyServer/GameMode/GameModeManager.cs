using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Practice;
using CentralServer.LobbyServer.Tutorial;
using EvoS.Framework;
using EvoS.Framework.Network.Static;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CentralServer.LobbyServer.Gamemode
{
    class GameModeManager
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(GameModeManager));
        private const string ConfigPath = @"Config/GameSubTypes/";
        private const string CustomSubTypesFile = "Custom.json";

        // Filled by the queues, from each snapshot of their sub types (SubTypeCatalog), and by every read of the custom
        // games' sub types, which they may do at the same time
        private static readonly ConcurrentDictionary<string, bool> LocalizedNameToBans = new();

        // The bans of the queue's sub types, for the draft. Until a game reads them from the snapshot its match was made
        // with.
        internal static void RememberBans(SubTypeSnapshot snapshot)
        {
            foreach (GameSubType subType in snapshot.SubTypes)
            {
                LocalizedNameToBans[subType.LocalizedName] = snapshot.HasBans(subType.LocalizedName);
            }
        }

        public static bool GetBans(string name)
        {
            if (LocalizedNameToBans.TryGetValue(name, out bool value))
            {
                return value;
            }
            return false;
        }


        public static Dictionary<GameType, GameTypeAvailability> GetGameTypeAvailabilities()
        {
            Dictionary<GameType, GameTypeAvailability> gameTypes = new Dictionary<GameType, GameTypeAvailability>();

            foreach (GameType gameType in new[]
                     {
                         GameType.Tutorial,
                         GameType.Practice,
                         GameType.Coop,
                         GameType.PvP,
                         GameType.Ranked,
                         GameType.Custom,
                         GameType.Solo
                     })
            {
                gameTypes.Add(gameType, GetGameTypeAvailability(gameType));
            }

            return gameTypes;
        }

        public static GameTypeAvailability GetGameTypeAvailability(GameType gameType)
        {
            return gameType switch
            {
                GameType.Tutorial => GetTutorialGameTypeAvailability(),
                GameType.Practice => GetPracticeGameTypeAvailability(),
                GameType.Coop => GetCoopGameTypeAvailability(),
                GameType.PvP => GetPvPGameTypeAvailability(),
                GameType.Ranked => GetRankedGameTypeAvailability(),
                GameType.Custom => GetCustomGameTypeAvailability(),
                GameType.Solo => GetSoloGameTypeAvailability(),
                _ => null
            };
        }

        private static GameTypeAvailability GetPracticeGameTypeAvailability()
        {
            GameTypeAvailability type = new GameTypeAvailability();
            type.MaxWillFillPerTeam = 0;
            type.IsActive = LobbyConfiguration.GetGameTypePracticeAvailable();
            type.QueueableGroupSizes = new Dictionary<int, RequirementCollection> { { 1, null } };
            type.TeamAPlayers = 1;
            type.SubTypes = PracticeGame.SubTypes;
            return type;
        }

        private static GameTypeAvailability GetTutorialGameTypeAvailability()
        {
            return new GameTypeAvailability
            {
                IsActive = true,
                MaxWillFillPerTeam = 0,
                SubTypes = TutorialGame.SubTypes
            };
        }

        private static GameTypeAvailability GetCoopGameTypeAvailability()
        {
            return new GameTypeAvailability
            {
                IsActive = LobbyConfiguration.GetGameTypeCoopAvailable(),
                MaxWillFillPerTeam = 4,
                SubTypes = MatchmakingManager.GetQueue(GameType.Coop).MatchmakingQueueInfo.GameConfig.SubTypes
            };
        }

        private static GameTypeAvailability GetPvPGameTypeAvailability()
        {
            return new GameTypeAvailability
            {
                IsActive = LobbyConfiguration.GetGameTypePvPAvailable(),
                MaxWillFillPerTeam = 4,
                SubTypes = MatchmakingManager.GetQueue(GameType.PvP).MatchmakingQueueInfo.GameConfig.SubTypes
            };
        }

/// <summary>
        /// Reads a json file that represents a GameSubType
        /// </summary>
        /// <param name="filename">File name inside the folder 'Config/GameSubTypes/'</param>
        /// <returns>List of GameSubTypes loaded from the file</returns>
        private static List<GameSubType> LoadGameSubTypes(string filename)
        {
            // We need to exract bans cause its has [NonSerialized] cause client cant have it, then map it based of LocalizedName witch should be unique for all game modes we have
            string jsonString = new StreamReader(ConfigPath + filename).ReadToEnd();
            JArray jsonArray = JArray.Parse(jsonString);

            foreach (JObject item in jsonArray)
            {
                JToken localizedNameToken = item["LocalizedName"];
                JToken bansToken = item["Bans"];

                if (localizedNameToken != null && bansToken != null &&
                    localizedNameToken.Type == JTokenType.String &&
                    bansToken.Type == JTokenType.Boolean)
                {
                    string localizedName = localizedNameToken.ToString();
                    bool bans = (bool)bansToken;

                    LocalizedNameToBans[localizedName] = bans;  // Update the static dictionary
                }
            }

            // TODO: this always read from file, it could be stored in a cache
            JsonReader reader = new JsonTextReader(new StreamReader(ConfigPath + filename));
            try
            {
                return new JsonSerializer().Deserialize<List<GameSubType>>(reader);
            }
            finally { reader.Close(); }
        }

        private static GameTypeAvailability GetRankedGameTypeAvailability()
        {
            GameTypeAvailability type = new GameTypeAvailability();
            type.IsActive = LobbyConfiguration.GetGameTypeRankedAvailable();
            type.MaxWillFillPerTeam = 0;
            type.SubTypes = new List<GameSubType>();
            return type;
        }

        private static GameTypeAvailability GetCustomGameTypeAvailability()
        {
            return new GameTypeAvailability
            {
                IsActive = LobbyConfiguration.GetGameTypeCustomAvailable(),
                MaxWillFillPerTeam = 5,
                SubTypes = LoadGameSubTypes(CustomSubTypesFile)
            };
        }

        // Never playable, but the client needs it. When every game type is inactive (a Games block), its play menu
        // selects the first clickable button, and the hidden Solo button counts as clickable for a player who is not
        // in a group. The client then looks Solo up in the queue status: without it, it throws. One sub type with no
        // maps gives it sub types to look at and none it can queue for.
        private static GameTypeAvailability GetSoloGameTypeAvailability()
        {
            return new GameTypeAvailability
            {
                IsActive = false,
                MaxWillFillPerTeam = 0,
                SubTypes = [new GameSubType { GameMapConfigs = [] }]
            };
        }
    }
}
