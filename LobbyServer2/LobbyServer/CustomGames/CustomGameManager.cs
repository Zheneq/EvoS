using CentralServer.LobbyServer.Gamemode;
using System;
using System.Collections.Generic;
using System.Linq;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;
using ILog = log4net.ILog;

namespace CentralServer.LobbyServer.CustomGames
{
    public static class CustomGameManager
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(CustomGameManager));

        private static readonly Dictionary<long, CustomGame> Games = new Dictionary<long, CustomGame>();
        private static readonly Dictionary<string, CustomGame> GamesByCode = new Dictionary<string, CustomGame>();
        private static readonly Dictionary<long, IClientConnection> Subscribers = new Dictionary<long, IClientConnection>();

        public static bool Enabled { get; set; } = true;

        public static CustomGameInvites Invites { get; } = new();

        public static Game CreateGame(
            long accountId,
            LobbyGameConfig gameConfig,
            SubTypeSnapshot subTypes,
            out LocalizationPayload error)
        {
            error = LocalizationPayload.Create("UnknownErrorTryAgain@Frontend");
            CustomGame game;
            lock (Games)
            {
                DeleteGame(accountId);
                if (!Enabled)
                {
                    log.Info("Custom games are currently disabled");
                    error = LocalizationPayload.Create("DisabledByAdmin@Matchmaking");
                    return null;
                }
                try
                {
                    game = new CustomGame(accountId, gameConfig, subTypes);
                    Games.Add(accountId, game);
                    GamesByCode.Add(game.ProcessCode, game);
                    if (!GameManager.RegisterGame(game.ProcessCode, game))
                    {
                        log.Error("Failed to register a custom game");
                        return null;
                    }
                }
                catch (Exception e)
                {
                    log.Error("Failed to create a custom game", e);
                    return null;
                }
            }
            log.Info($"{LobbyServerUtils.GetHandle(accountId)} created a custom game {game.ProcessCode}");
            NotifyUpdate();
            return game;
        }

        public static void DeleteGame(long accountId)
        {
            lock (Games)
            {
                if (Games.Remove(accountId, out CustomGame oldGame))
                {
                    GamesByCode.Remove(oldGame.ProcessCode);
                    Invites.RemoveForGame(oldGame.ProcessCode);
                    log.Info($"Removing {oldGame.ProcessCode}");
                    oldGame.Terminate();
                }
            }
            NotifyUpdate();
        }

        private static CustomGame GetGame(string processCode)
        {
            if (processCode is null)
            {
                return null;
            }
            GamesByCode.TryGetValue(processCode, out CustomGame game);
            return game;
        }

        private static CustomGame GetGame(long accountId)
        {
            Games.TryGetValue(accountId, out CustomGame game);
            return game;
        }

        public static List<Game> GetGames()
        {
            return Games.Values.Select(x => (Game)x).ToList();
        }

        public static Game GetMyGame(long accountId)
        {
            Games.TryGetValue(accountId, out CustomGame game);
            return game;
        }

        public static void Subscribe(IClientConnection client)
        {
            lock (Subscribers)
            {
                Subscribers[client.AccountId] = client;
                client.Send(MakeNotification());
            }
        }

        public static void Unsubscribe(IClientConnection client)
        {
            lock (Subscribers)
            {
                Subscribers.Remove(client.AccountId);
            }
        }

        public static void NotifyUpdate()
        {
            LobbyCustomGamesNotification notify = MakeNotification();
            List<long> toRemove = new List<long>();
            lock (Subscribers)
            {
                foreach ((long key, IClientConnection value) in Subscribers)
                {
                    if (value is null || !value.IsConnected)
                    {
                        toRemove.Add(key);
                    }
                    else
                    {
                        value.Send(notify);
                    }
                }
                
                toRemove.ForEach(key => Subscribers.Remove(key));
            }
        }

        private static LobbyCustomGamesNotification MakeNotification()
        {
            return new LobbyCustomGamesNotification
            {
                CustomGameInfos = Games.Values.Select(g => g.GameInfo).ToList()
            };
        }

        public static bool UpdateGameInfo(long accountId, LobbyGameInfo gameInfo, LobbyTeamInfo teamInfo)
        {
            CustomGame game = GetGame(accountId);
            if (game is null) return false;
            try
            {
                game.UpdateGameInfo(gameInfo, teamInfo);
            }
            catch (Exception e)
            {
                log.Error("Failed to update game info", e);
                return false;
            }
            NotifyUpdate();
            return true;
        }

        public static bool BalanceTeams(long accountId, List<BalanceTeamSlot> slots)
        {
            CustomGame game = GetGame(accountId);
            if (game is null) return false;
            try
            {
                game.BalanceTeams(slots);
            }
            catch (Exception e)
            {
                log.Error("Failed to balance teams", e);
                return false;
            }
            return true;
        }

        public static Game JoinGame(long accountId, string processCode, bool asSpectator, out LocalizationPayload localizedFailure)
        {
            return JoinGame(accountId, processCode, asSpectator, false, out localizedFailure);
        }

        // Invited players take a player slot, or a spectator slot if the teams are full
        public static Game JoinGameAsInvitee(long accountId, string processCode, out LocalizationPayload localizedFailure)
        {
            return JoinGame(accountId, processCode, false, true, out localizedFailure);
        }

        private static Game JoinGame(
            long accountId,
            string processCode,
            bool asSpectator,
            bool spectateIfFull,
            out LocalizationPayload localizedFailure)
        {
            CustomGame game = GetGame(processCode);
            if (game == null)
            {
                localizedFailure = CustomGameMessages.GameNoLongerAvailable;
                return null;
            }
            if (!asSpectator && spectateIfFull && !HasFreeSlot(game, false))
            {
                asSpectator = true;
            }
            if (!HasFreeSlot(game, asSpectator))
            {
                localizedFailure = CustomGameMessages.GameNoLongerAvailable;
                return null;
            }

            if (game.Join(accountId, asSpectator))
            {
                localizedFailure = null;
                NotifyUpdate();
                return game;
            }
            else
            {
                localizedFailure = LocalizationPayload.Create("UnknownErrorTryAgain@Frontend");
                return null;
            }
        }

        private static bool HasFreeSlot(CustomGame game, bool asSpectator)
        {
            LobbyGameConfig gameConfig = game.GameInfo.GameConfig;
            return asSpectator
                ? game.TeamInfo.SpectatorInfo.Count() < gameConfig.Spectators
                : game.TeamInfo.TeamAPlayerInfo.Count() + game.TeamInfo.TeamBPlayerInfo.Count() < gameConfig.TotalPlayers;
        }
    }
}
