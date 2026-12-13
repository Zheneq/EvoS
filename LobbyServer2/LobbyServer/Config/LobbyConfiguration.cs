using System;
using System.IO;
using CentralServer.LobbyServer.Chat;
using CentralServer.LobbyServer.Discord;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Stats;
using YamlDotNet.Serialization;

namespace EvoS.Framework
{
    public class LobbyConfiguration
    {
        private static LobbyConfiguration Instance = null;

        public string MOTDPopUpText = "";
        public string MOTDText = "Lobby server version 2";

        public string PatchNotesHeader = "Evos Emulator";
        public string PatchNotesDescription = "";
        public string PatchNotesText = "Patch notes not available";
        public string PatchNotesCommitsUrl = "";

        public bool GameTypePracticeAvailable = false;
        public bool GameTypeCoopAvailable = true;
        public bool GameTypePvPAvailable = true;
        public bool GameTypeRankedAvailable = false;
        public bool GameTypeCustomAvailable = true;
        public bool MatchAbandoningPenalty = true;
        public TimeSpan QueuePenaltyPvPBaseDuration = TimeSpan.FromMinutes(5); // covers the reconnection period set by the game server
        public TimeSpan QueuePenaltyDraftBaseDuration = TimeSpan.FromMinutes(5);
        public TimeSpan QueuePenaltyCharacterSelectDuration = TimeSpan.FromSeconds(40); // flat, doesn't escalate
        public double QueuePenaltyEscalationRatio = 1.2;
        public TimeSpan QueuePenaltyEscalationCap = TimeSpan.FromMinutes(30);
        public TimeSpan QueuePenaltyParoleWindow = TimeSpan.FromDays(7);
        public int QueuePenaltyCollapseThreshold = 2;
        public TimeSpan QueuePenaltyLateLeaveWindow = TimeSpan.FromSeconds(30); // leavers are pardoned if the match is won within this long after their leave was reported; zero disables
        public TimeSpan QueuePriorityMatchAgeWindow = TimeSpan.FromMinutes(7);
        public TimeSpan QueuePriorityRequeueWindow = TimeSpan.FromMinutes(2);
        public int ServerReserveSize = 0;
        public TimeSpan ServerGGTime = TimeSpan.FromSeconds(5);
        public TimeSpan ServerShutdownTime = TimeSpan.FromMinutes(1);
        public TimeSpan ServerReconnectionTimeout = TimeSpan.FromSeconds(10);
        public DiscordConfiguration Discord = new DiscordConfiguration();
        public StatsConfiguration Stats = new StatsConfiguration();
        public bool EnableTrustWar = true;
        public int TrustWarGamePlayedPoints = 5;
        public int TrustWarGameWonPoints = 10;
        public GroupConfiguration GroupConfig = new GroupConfiguration();
        public bool AllOnlineAreFriends = true;
        // How long after a player's confirmation prompt finished their next one is shown
        public TimeSpan ConfirmationPromptNextDelay = TimeSpan.FromSeconds(5);
        // How many confirmation prompts a service token may have pending for one player, and in all; an admin's prompts
        // are not counted
        public int ConfirmationPromptServiceMaxPendingPerPlayer =
            ConfirmationPromptManager.DefaultServiceMaxPendingPerPlayer;
        public int ConfirmationPromptServiceMaxPending = ConfirmationPromptManager.DefaultServiceMaxPending;

        private static LobbyConfiguration GetInstance()
        {
            if (Instance == null)
            {
                var deserializer = new DeserializerBuilder()
                    .Build();

                Instance = deserializer.Deserialize<LobbyConfiguration>(File.ReadAllText("Config/lobby.yaml"));
            }

            return Instance;
        }

        public static string GetMOTDPopUpText()
        {
            return GetInstance().MOTDPopUpText;
        }

        public static string GetMOTDText()
        {
            return GetInstance().MOTDText;
        }

        public static string GetPatchNotesHeader()
        {
            return GetInstance().PatchNotesHeader;
        }

        public static string GetPatchNotesDescription()
        {
            return GetInstance().PatchNotesDescription;
        }

        public static string GetPatchNotesText()
        {
            return GetInstance().PatchNotesText;
        }

        public static string GetPatchNotesCommitsUrl()
        {
            return GetInstance().PatchNotesCommitsUrl;
        }

        public static bool GetGameTypePracticeAvailable()
        {
            return GetInstance().GameTypePracticeAvailable;
        }

        public static bool GetGameTypeCoopAvailable()
        {
            return GetInstance().GameTypeCoopAvailable;
        }

        public static bool GetGameTypePvPAvailable()
        {
            return GetInstance().GameTypePvPAvailable;
        }

        public static bool GetGameTypeRankedAvailable()
        {
            return GetInstance().GameTypeRankedAvailable;
        }

        public static bool GetGameTypeCustomAvailable()
        {
            return GetInstance().GameTypeCustomAvailable;
        }

        public static int GetMaxGroupSize()
        {
            return GetGroupConfiguration().MaxGroupSize > 5 ? 5 : GetGroupConfiguration().MaxGroupSize;
        }

        public static int GetServerReserveSize()
        {
            return GetInstance().ServerReserveSize;
        }

        public static TimeSpan GetServerGGTime()
        {
            return GetInstance().ServerGGTime;
        }

        public static TimeSpan GetServerShutdownTime()
        {
            return GetInstance().ServerShutdownTime;
        }

        public static TimeSpan GetServerReconnectionTimeout()
        {
            return GetInstance().ServerReconnectionTimeout;
        }

        public static DiscordConfiguration GetDiscordConfiguration()
        {
            return GetInstance().Discord;
        }

        public static StatsConfiguration GetStatsConfiguration()
        {
            return GetInstance().Stats;
        }

        public static bool GetMatchAbandoningPenalty()
        {
            return GetInstance().MatchAbandoningPenalty;
        }

        public static TimeSpan GetQueuePenaltyPvPBaseDuration()
        {
            return GetInstance().QueuePenaltyPvPBaseDuration;
        }

        public static TimeSpan GetQueuePenaltyDraftBaseDuration()
        {
            return GetInstance().QueuePenaltyDraftBaseDuration;
        }

        public static TimeSpan GetQueuePenaltyCharacterSelectDuration()
        {
            return GetInstance().QueuePenaltyCharacterSelectDuration;
        }

        public static double GetQueuePenaltyEscalationRatio()
        {
            return GetInstance().QueuePenaltyEscalationRatio;
        }

        public static TimeSpan GetQueuePenaltyEscalationCap()
        {
            return GetInstance().QueuePenaltyEscalationCap;
        }

        public static TimeSpan GetQueuePenaltyParoleWindow()
        {
            return GetInstance().QueuePenaltyParoleWindow;
        }

        public static int GetQueuePenaltyCollapseThreshold()
        {
            return GetInstance().QueuePenaltyCollapseThreshold;
        }

        public static TimeSpan GetQueuePenaltyLateLeaveWindow()
        {
            return GetInstance().QueuePenaltyLateLeaveWindow;
        }

        public static TimeSpan GetQueuePriorityMatchAgeWindow()
        {
            return GetInstance().QueuePriorityMatchAgeWindow;
        }

        public static TimeSpan GetQueuePriorityRequeueWindow()
        {
            return GetInstance().QueuePriorityRequeueWindow;
        }

        public static int GetTrustWarGamePlayedPoints()
        {
            return GetInstance().TrustWarGamePlayedPoints;
        }

        public static int GetTrustWarGameWonPoints()
        {
            return GetInstance().TrustWarGameWonPoints;
        }

        public static bool IsTrustWarEnabled()
        {
            return GetInstance().EnableTrustWar;
        }

        public static GroupConfiguration GetGroupConfiguration()
        {
            return GetInstance().GroupConfig;
        }

        public static bool AreAllOnlineFriends()
        {
            return GetInstance().AllOnlineAreFriends;
        }

        public static TimeSpan GetConfirmationPromptNextDelay()
        {
            return GetInstance().ConfirmationPromptNextDelay;
        }

        public static int GetConfirmationPromptServiceMaxPendingPerPlayer()
        {
            return GetInstance().ConfirmationPromptServiceMaxPendingPerPlayer;
        }

        public static int GetConfirmationPromptServiceMaxPending()
        {
            return GetInstance().ConfirmationPromptServiceMaxPending;
        }
    }
}
