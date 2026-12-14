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
    // The custom games in their lobby, before they start, which the custom game browser lists, and the invites to them
    public class CustomGameManager(IGameRegistry gameRegistry) : ICustomGameHost
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(CustomGameManager));

        private readonly Dictionary<long, CustomGame> _games = new Dictionary<long, CustomGame>();
        private readonly Dictionary<string, CustomGame> _gamesByCode = new Dictionary<string, CustomGame>();
        private readonly Dictionary<long, IClientConnection> _subscribers = new Dictionary<long, IClientConnection>();

        public bool Enabled { get; set; } = true;

        public CustomGameInvites Invites { get; } = new();

        public Game CreateGame(
            long accountId,
            IReadOnlyList<long> members,
            LobbyGameConfig gameConfig,
            SubTypeSnapshot subTypes,
            out LocalizationPayload error)
        {
            error = LocalizationPayload.Create("UnknownErrorTryAgain@Frontend");
            CustomGame game;
            lock (_games)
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
                    game = new CustomGame(this, accountId, members, gameConfig, subTypes);
                    _games.Add(accountId, game);
                    _gamesByCode.Add(game.ProcessCode, game);
                    if (!gameRegistry.RegisterGame(game.ProcessCode, game))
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

        public void DeleteGame(long accountId)
        {
            lock (_games)
            {
                if (_games.Remove(accountId, out CustomGame oldGame))
                {
                    _gamesByCode.Remove(oldGame.ProcessCode);
                    Invites.RemoveForGame(oldGame.ProcessCode);
                    log.Info($"Removing {oldGame.ProcessCode}");
                    oldGame.Terminate();
                }
            }
            NotifyUpdate();
        }

        private CustomGame GetGame(string processCode)
        {
            if (processCode is null)
            {
                return null;
            }
            lock (_games)
            {
                _gamesByCode.TryGetValue(processCode, out CustomGame game);
                return game;
            }
        }

        private CustomGame GetGame(long accountId)
        {
            lock (_games)
            {
                _games.TryGetValue(accountId, out CustomGame game);
                return game;
            }
        }

        public Game GetMyGame(long accountId) => GetGame(accountId);

        public void Subscribe(IClientConnection client)
        {
            // Made before taking the subscribers' lock, as in NotifyUpdate: CreateGame takes it while holding the games'
            LobbyCustomGamesNotification notification = MakeNotification();
            lock (_subscribers)
            {
                _subscribers[client.AccountId] = client;
                client.Send(notification);
            }
        }

        public void Unsubscribe(IClientConnection client)
        {
            lock (_subscribers)
            {
                _subscribers.Remove(client.AccountId);
            }
        }

        public void NotifyUpdate()
        {
            LobbyCustomGamesNotification notify = MakeNotification();
            List<long> toRemove = new List<long>();
            lock (_subscribers)
            {
                foreach ((long key, IClientConnection value) in _subscribers)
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

                toRemove.ForEach(key => _subscribers.Remove(key));
            }
        }

        private LobbyCustomGamesNotification MakeNotification()
        {
            lock (_games)
            {
                return new LobbyCustomGamesNotification
                {
                    CustomGameInfos = _games.Values.Select(g => g.GameInfo).ToList()
                };
            }
        }

        public bool UpdateGameInfo(long accountId, LobbyGameInfo gameInfo, LobbyTeamInfo teamInfo)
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

        public bool BalanceTeams(long accountId, List<BalanceTeamSlot> slots)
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

        public Game JoinGame(long accountId, string processCode, bool asSpectator, out LocalizationPayload localizedFailure)
        {
            return JoinGame(accountId, processCode, asSpectator, false, out localizedFailure);
        }

        // Invited players take a player slot, or a spectator slot if the teams are full
        public Game JoinGameAsInvitee(long accountId, string processCode, out LocalizationPayload localizedFailure)
        {
            return JoinGame(accountId, processCode, false, true, out localizedFailure);
        }

        private Game JoinGame(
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
