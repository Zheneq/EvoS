using CentralServer.LobbyServer.Session;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework;
using System.Collections.Generic;
using static EvoS.Framework.DataAccess.Daos.MiscDao;
using System.Linq;
using System.Threading;

namespace CentralServer.LobbyServer.TrustWar
{
    public class TrustWarManager(
        AccountDao accounts,
        MiscDao misc,
        ISessionRegistry sessions,
        IClientNotifier notifier)
    {
        public struct PlayerTrustWarDetails
        {
            public List<int> factions { get; set; }
            public int selectedRibbonID { get; set; }

            private static List<int> GetTotalXPByFactions(PersistedAccountData accountData)
            {
                List<int> factionIds = new() { 0, 1, 2 };
                return factionIds.Select(id => GetTotalXPByFactionID(accountData, id)).ToList();
            }

            public static PlayerTrustWarDetails Of(PersistedAccountData account)
            {
                return new PlayerTrustWarDetails
                {
                    factions = GetTotalXPByFactions(account),
                    selectedRibbonID = account.AccountComponent.SelectedRibbonID,
                };
            }
        }

        private static readonly Dictionary<int, int> RibbonToFaction = new()
        {
            {1, 1},
            {2, 0},
            {3, 2},
        };
        
        private readonly Lock _lock = new();

        public static int GetTotalXPByFactionID(PersistedAccountData account, int factionID)
        {
            if (account.AccountComponent.FactionCompetitionData.Count == 0) return 0;

            Dictionary<int, FactionPlayerData> factionData = account.AccountComponent.FactionCompetitionData[0].Factions;

            return factionData[factionID]?.TotalXP ?? 0;
        }

        public TrustWarEntry GetTrustWarEntry()
        {
            TrustWarEntry trustWar = misc.GetEntry("TrustWars-Season1") as TrustWarEntry;

            if (trustWar is not null)
            {
                return trustWar;
            }

            return new TrustWarEntry()
            {
                _id = "TrustWars-Season1",
                Points = new long[] { 0, 0, 0 }
            };
        }


        // humanPlayers: the game's humans: no bots, no characters controlled by another player, no spectators
        // (Game.GetHumanPlayerInfos)
        public void CalculateTrustWar(
            LobbyGameInfo gameInfo,
            IEnumerable<LobbyServerPlayerInfo> humanPlayers,
            LobbyGameSummary gameSummary)
        {
            if (!LobbyConfiguration.IsTrustWarEnabled()) return;

            if (gameInfo.GameConfig.GameType != GameType.PvP) return;

            Dictionary<int, long> factionScores = new();
            List<PlayerFactionContributionChangeNotification> notificationsToSend = new();

            lock (_lock)
            {
                TrustWarEntry trustWar = GetTrustWarEntry();

                foreach (LobbyServerPlayerInfo player in humanPlayers)
                {
                    PersistedAccountData account = accounts.GetAccount(player.AccountId);
                    if (RibbonToFaction.TryGetValue(account.AccountComponent.SelectedRibbonID, out int factionId))
                    {
                        bool isTeamAWinner = (gameSummary.GameResult == GameResult.TeamAWon && player.TeamId == Team.TeamA);
                        bool isTeamBWinner = (gameSummary.GameResult == GameResult.TeamBWon && player.TeamId == Team.TeamB);

                        int trustWarPoints = isTeamAWinner || isTeamBWinner ? LobbyConfiguration.GetTrustWarGameWonPoints() : LobbyConfiguration.GetTrustWarGamePlayedPoints();

                        trustWar.Points[factionId] += trustWarPoints;

                        account = accounts.Update(player.AccountId, AccountParts.Account, acc =>
                            acc.AccountComponent.FactionCompetitionData[0].Factions[factionId].TotalXP += trustWarPoints);

                        notificationsToSend.Add(new PlayerFactionContributionChangeNotification()
                        {
                            CompetitionId = 1,
                            FactionId = factionId,
                            AmountChanged = trustWarPoints,
                            TotalXP = GetTotalXPByFactionID(account, factionId),
                            AccountID = account.AccountId,
                        });
                    }
                }

                misc.SaveEntry(trustWar);

                factionScores = new()
                {
                    { 0, trustWar.Points[0] },
                    { 1, trustWar.Points[1] },
                    { 2, trustWar.Points[2] }
                };
            }

            foreach (PlayerFactionContributionChangeNotification notification in notificationsToSend)
            {
                notifier.Send(notification.AccountID, notification);
            }

            foreach (long playerAccountId in sessions.GetOnlinePlayers())
            {
                notifier.Send(playerAccountId, new FactionCompetitionNotification { ActiveIndex = 1, Scores = factionScores });
            }
        }
    }
}