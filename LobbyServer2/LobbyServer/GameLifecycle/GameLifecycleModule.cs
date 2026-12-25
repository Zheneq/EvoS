using System.Collections.Generic;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.SoloGames;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.GameLifecycle;

public class GameLifecycleModule : ILobbyModule
{
    private static readonly ILog log = LogManager.GetLogger(typeof(GameLifecycleModule));
    private readonly IClientConnection _conn;
    private readonly IGameRegistry _gameRegistry;
    private readonly CustomGameManager _customGames;
    private readonly CustomGameModule _customGameModule;
    private readonly GameTypeAvailabilityManager _availability;
    private readonly SoloGameLauncher _soloGames;
    private readonly AccountDao _accounts;

    private Game _currentGame;

    public Game CurrentGame
    {
        get => _currentGame;
        private set
        {
            if (_currentGame != value)
            {
                _currentGame = value;
                _conn.BroadcastRefreshFriendList();
                _conn.BroadcastRefreshGroup();
            }
        }
    }

    public bool IsInGame() => CurrentGame != null;

    public bool IsInCharacterSelect() => CurrentGame != null && CurrentGame.GameStatus <= GameStatus.FreelancerSelecting;

    public LobbyServerPlayerInfo PlayerInfo => CurrentGame?.GetPlayerInfo(_conn.AccountId);

    public GameLifecycleModule(
        IClientConnection conn,
        IGameRegistry gameRegistry,
        CustomGameManager customGames,
        CustomGameModule customGameModule,
        GameTypeAvailabilityManager availability,
        SoloGameLauncher soloGames,
        AccountDao accounts)
    {
        _conn = conn;
        _gameRegistry = gameRegistry;
        _customGames = customGames;
        _customGameModule = customGameModule;
        _availability = availability;
        _soloGames = soloGames;
        _accounts = accounts;
    }

    public void Register(IHandlerRegistry registry)
    {
        registry.Register<CreateGameRequest>(HandleCreateGameRequest);
        registry.Register<LeaveGameRequest>(HandleLeaveGameRequest);
        registry.Register<PreviousGameInfoRequest>(HandlePreviousGameInfoRequest);
        registry.Register<RankedLeaderboardOverviewRequest>(HandleRankedLeaderboardOverviewRequest);
        registry.Register<CalculateFreelancerStatsRequest>(HandleCalculateFreelancerStatsRequest);
        registry.Register<PlayerPanelUpdatedNotification>(HandlePlayerPanelUpdatedNotification);
        registry.Register<UseOverconRequest>(HandleUseOverconRequest);
        registry.Register<UseGGPackRequest>(HandleUseGGPackRequest);
        registry.Register<RejoinGameRequest>(HandleRejoinGameRequest);
    }

    public void JoinGame(Game game)
    {
        Game prevServer = CurrentGame;
        CurrentGame = game;
        // Players in a game can't accept invites, and the client closes invite popups when a match loads
        _customGames.Invites.RemoveForInvitee(_conn.AccountId);
        log.Info($"{LobbyServerUtils.GetHandle(_conn.AccountId)} joined {game?.ProcessCode} (was in {prevServer?.ProcessCode ?? "lobby"})");
    }

    public bool LeaveGame(Game game)
    {
        if (game == null)
        {
            log.Error($"{_conn.AccountId} is asked to leave null server (current server = {CurrentGame?.ProcessCode ?? "null"})");
            return false;
        }
        if (CurrentGame == null)
        {
            log.Debug($"{_conn.AccountId} is asked to leave {game.ProcessCode} while they are not on any server");
            return false;
        }
        if (CurrentGame != game)
        {
            log.Debug($"{_conn.AccountId} is asked to leave {game.ProcessCode} while they are on {CurrentGame.ProcessCode}. Ignoring.");
            return false;
        }

        CurrentGame = null;
        log.Info($"{LobbyServerUtils.GetHandle(_conn.AccountId)} leaves {game.ProcessCode}");

        // forcing catalyst panel update -- otherwise it would show catas for the character from the last game
        _conn.Send(new ForcedCharacterChangeFromServerNotification
        {
            ChararacterInfo = _accounts.GetAccount(_conn.AccountId).GetCharacterInfo(),
        });

        return true;
    }

    private void HandleCreateGameRequest(CreateGameRequest createGameRequest)
    {
        _conn.ResetReadyState();

        // Every game type, Practice and Tutorial included: a blocked player plays nothing. The stock client takes a
        // refused tutorial badly, which is accepted: with no AllowRetry it enters the landing page that the tutorial
        // loading screen took down (see HandleCreateTutorialGameRequest); AllowRetry would keep it re-requesting.
        string createGameDisableReason = _availability.GetBlockReason(_conn.AccountId, DisableFlags.Games);
        if (createGameDisableReason is not null)
        {
            _conn.Send(new CreateGameResponse
            {
                ResponseId = createGameRequest.RequestId,
                LocalizedFailure = GameTypeAvailabilityManager.LocalizedFailure,
                Success = false
            });
            _conn.SendSystemMessage($"You cannot create matches due to {createGameDisableReason}.");
            return;
        }

        switch (createGameRequest.GameConfig?.GameType)
        {
            case GameType.Tutorial:
                HandleCreateTutorialGameRequest(createGameRequest);
                break;
            case GameType.Practice:
                HandleCreatePracticeGameRequest(createGameRequest);
                break;
            default:
                _customGameModule.CreateGame(createGameRequest);
                break;
        }
    }

    private void HandleCreateTutorialGameRequest(CreateGameRequest request)
    {
        SoloGame game = _soloGames.StartTutorial(_conn.AccountId, out LocalizationPayload error);
        if (game is null)
        {
            // The client keeps the loading screen up and re-requests in 5 seconds. Without AllowRetry it crashes:
            // it enters the landing page without reloading the frontend UI that the tutorial loading screen destroyed.
            _conn.Send(new CreateGameResponse
            {
                ResponseId = request.RequestId,
                LocalizedFailure = error,
                Success = false,
                AllowRetry = true,
            });
            return;
        }
        _conn.Send(new CreateGameResponse
        {
            ResponseId = request.RequestId,
            AllowRetry = true,
        });
    }

    // The client requests a practice game once the lobby has acknowledged its ready state
    private void HandleCreatePracticeGameRequest(CreateGameRequest request)
    {
        SoloGame game = _soloGames.StartPractice(_conn.AccountId, out LocalizationPayload error, out bool allowRetry);
        _conn.Send(new CreateGameResponse
        {
            ResponseId = request.RequestId,
            LocalizedFailure = error,
            Success = game is not null,
            AllowRetry = allowRetry,
        });
    }

    private void HandleLeaveGameRequest(LeaveGameRequest request)
    {
        Game game = CurrentGame;
        log.Info($"{_conn.AccountId} leaves game {game?.ProcessCode}");
        if (game != null)
        {
            LeaveGame(game);
            game.DisconnectPlayer(_conn.AccountId);
        }
        _conn.Send(new LeaveGameResponse
        {
            Success = true,
            ResponseId = request.RequestId
        });
        _conn.Send(new GameStatusNotification
        {
            GameServerProcessCode = game?.ProcessCode,
            GameStatus = GameStatus.Stopped
        });
        _conn.SendGameUnassignmentNotification();
    }
    
    private void HandlePreviousGameInfoRequest(PreviousGameInfoRequest request)
    {
        Game game = _gameRegistry.GetGameWithPlayer(_conn.AccountId);
        LobbyGameInfo lobbyGameInfo = null;

        if (game != null && game.Server != null && game.Server.IsConnected)
        {
            if (game.GameStatus != GameStatus.Stopped && !game.GetPlayerInfo(_conn.AccountId).ReplacedWithBots)
            {
                game.DisconnectPlayer(_conn.AccountId);
                log.Info($"{LobbyServerUtils.GetHandle(_conn.AccountId)} was in game {game.ProcessCode}, requesting disconnect");
            }
            else
            {
                log.Info($"{LobbyServerUtils.GetHandle(_conn.AccountId)} was in game {game.ProcessCode}");
            }
            lobbyGameInfo = game.GameInfo;
        }
        else
        {
            log.Info($"{LobbyServerUtils.GetHandle(_conn.AccountId)} wasn't in any game");
        }

        PreviousGameInfoResponse response = new PreviousGameInfoResponse
        {
            PreviousGameInfo = lobbyGameInfo,
            ResponseId = request.RequestId
        };
        _conn.Send(response);
    }

    private void HandleRankedLeaderboardOverviewRequest(RankedLeaderboardOverviewRequest request)
    {
        _conn.Send(new RankedLeaderboardOverviewResponse
        {
            GameType = GameType.PvP,
            TierInfoPerGroupSize = new Dictionary<int, PerGroupSizeTierInfo>(),
            Success = false,
            ResponseId = request.RequestId
        });
    }

    private void HandleCalculateFreelancerStatsRequest(CalculateFreelancerStatsRequest request)
    {
        _conn.Send(new CalculateFreelancerStatsResponse
        {
            GlobalPercentiles = new Dictionary<StatDisplaySettings.StatType, PercentileInfo>(),
            FreelancerSpecificPercentiles = new Dictionary<int, PercentileInfo>(),
            Success = false,
            ResponseId = request.RequestId
        });
    }

    private void HandlePlayerPanelUpdatedNotification(PlayerPanelUpdatedNotification msg)
    {
    }

    private void HandleUseOverconRequest(UseOverconRequest request)
    {
        UseOverconResponse response = new UseOverconResponse()
        {
            ActorId = request.ActorId,
            OverconId = request.OverconId,
            ResponseId = request.RequestId
        };
        _conn.Send(response);
        if (CurrentGame != null)
        {
            response.ResponseId = 0;
            foreach (IClientConnection client in CurrentGame.GetClients())
            {
                if (client.AccountId != _conn.AccountId)
                {
                    client.Send(response);
                }
            }
        }
    }

    private void HandleUseGGPackRequest(UseGGPackRequest request)
    {
        PersistedAccountData account = _accounts.GetAccount(_conn.AccountId);
        UseGGPackResponse response = new UseGGPackResponse()
        {
            GGPackUserName = account.Handle,
            GGPackUserBannerBackground = account.AccountComponent.SelectedBackgroundBannerID,
            GGPackUserBannerForeground = account.AccountComponent.SelectedForegroundBannerID,
            GGPackUserRibbon = account.AccountComponent.SelectedRibbonID,
            GGPackUserTitle = account.AccountComponent.SelectedTitleID,
            GGPackUserTitleLevel = 1,
            ResponseId = request.RequestId
        };
        _conn.Send(response);
        Game game = CurrentGame;
        if (game != null)
        {
            int numGGPacksUsed = game.OnPlayerUsedGGPack(_conn.AccountId);
            foreach (IClientConnection client in game.GetClients())
            {
                if (client.AccountId != _conn.AccountId)
                {
                    UseGGPackNotification useGGPackNotification = new UseGGPackNotification()
                    {
                        GGPackUserName = account.Handle,
                        GGPackUserBannerBackground = account.AccountComponent.SelectedBackgroundBannerID,
                        GGPackUserBannerForeground = account.AccountComponent.SelectedForegroundBannerID,
                        GGPackUserRibbon = account.AccountComponent.SelectedRibbonID,
                        GGPackUserTitle = account.AccountComponent.SelectedTitleID,
                        GGPackUserTitleLevel = 1,
                        NumGGPacksUsed = numGGPacksUsed
                    };
                    client.Send(useGGPackNotification);
                }
            }
        }
    }

    private void HandleRejoinGameRequest(RejoinGameRequest request)
    {
        if (request.PreviousGameInfo == null || request.Accept == false)
        {
            _conn.Send(new RejoinGameResponse() { ResponseId = request.RequestId, Success = false });
            return;
        }

        log.Info($"{_conn.UserName} wants to reconnect to game {request.PreviousGameInfo.GameServerProcessCode}");

        Game game = _gameRegistry.GetGameWithPlayer(_conn.AccountId);

        if (game == null || game.Server == null || !game.Server.IsConnected)
        {
            // the game is over
            _conn.Send(new RejoinGameResponse() { ResponseId = request.RequestId, Success = false });
            log.Info($"Game {request.PreviousGameInfo.GameServerProcessCode} not found");
            return;
        }

        LobbyServerPlayerInfo playerInfo = game.GetPlayerInfo(_conn.AccountId);
        if (playerInfo == null)
        {
            // no longer in the game
            _conn.Send(new RejoinGameResponse { ResponseId = request.RequestId, Success = false });
            log.Info($"{_conn.UserName} was not in game {request.PreviousGameInfo.GameServerProcessCode}");
            return;
        }

        _conn.Send(new RejoinGameResponse { ResponseId = request.RequestId, Success = true });
        log.Info($"Reconnecting {_conn.UserName} to game {game.GameInfo.GameServerProcessCode} ({game.ProcessCode})");
        _conn.ResetReadyState();
        game.ReconnectPlayer(_conn);
    }
}
