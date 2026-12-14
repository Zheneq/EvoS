using System.Collections.Generic;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Practice;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Tutorial;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.GameLifecycle;

public class GameLifecycleModule : ILobbyModule
{
    private static readonly ILog log = LogManager.GetLogger(typeof(GameLifecycleModule));
    private const string InviteTarget = "a custom game";
    private readonly IClientConnection _conn;
    private readonly ISessionRegistry _sessionRegistry;
    private readonly IGroupRegistry _groupRegistry;
    private readonly IGameRegistry _gameRegistry;
    private readonly CustomGameManager _customGames;
    private readonly IClientNotifier _notifier;
    private readonly GameTypeAvailabilityManager _availability;
    private readonly SubTypeCatalog _subTypes;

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
        ISessionRegistry sessionRegistry,
        IGroupRegistry groupRegistry,
        IGameRegistry gameRegistry,
        CustomGameManager customGames,
        IClientNotifier notifier,
        GameTypeAvailabilityManager availability,
        SubTypeCatalog subTypes)
    {
        _conn = conn;
        _sessionRegistry = sessionRegistry;
        _groupRegistry = groupRegistry;
        _gameRegistry = gameRegistry;
        _customGames = customGames;
        _notifier = notifier;
        _availability = availability;
        _subTypes = subTypes;
    }

    public void Register(IHandlerRegistry registry)
    {
        registry.Register<JoinGameRequest>(HandleJoinGameRequest);
        registry.Register<CreateGameRequest>(HandleCreateGameRequest);
        registry.Register<GameInfoUpdateRequest>(HandleGameInfoUpdateRequest);
        registry.Register<BalancedTeamRequest>(HandleBalancedTeamRequest);
        registry.Register<LeaveGameRequest>(HandleLeaveGameRequest);
        registry.Register<PreviousGameInfoRequest>(HandlePreviousGameInfoRequest);
        registry.Register<GameInvitationRequest>(HandleGameInvitationRequest);
        registry.Register<GameInviteConfirmationResponse>(HandleGameInviteConfirmationResponse);
        registry.Register<RankedLeaderboardOverviewRequest>(HandleRankedLeaderboardOverviewRequest);
        registry.Register<CalculateFreelancerStatsRequest>(HandleCalculateFreelancerStatsRequest);
        registry.Register<PlayerPanelUpdatedNotification>(HandlePlayerPanelUpdatedNotification);
        registry.Register<UseOverconRequest>(HandleUseOverconRequest);
        registry.Register<UseGGPackRequest>(HandleUseGGPackRequest);
        registry.Register<RejoinGameRequest>(HandleRejoinGameRequest);
        registry.Register<SubscribeToCustomGamesRequest>(HandleSubscribeToCustomGamesRequest);
        registry.Register<UnsubscribeFromCustomGamesRequest>(HandleUnsubscribeFromCustomGamesRequest);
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
            ChararacterInfo = DB.Get().AccountDao.GetAccount(_conn.AccountId).GetCharacterInfo(),
        });

        return true;
    }

    private void HandleJoinGameRequest(JoinGameRequest joinGameRequest)
    {
        _conn.ResetReadyState();

        string joinGameDisableReason = _availability.GetBlockReason(_conn.AccountId, DisableFlags.Games);
        if (joinGameDisableReason is not null)
        {
            _conn.Send(new JoinGameResponse
            {
                ResponseId = joinGameRequest.RequestId,
                LocalizedFailure = GameTypeAvailabilityManager.LocalizedFailure,
                Success = false
            });
            _conn.SendSystemMessage($"You cannot join matches due to {joinGameDisableReason}.");
            return;
        }

        Game game = _customGames.JoinGame(
            _conn.AccountId,
            joinGameRequest.GameServerProcessCode,
            joinGameRequest.AsSpectator,
            out LocalizationPayload failure);
        if (game == null)
        {
            _conn.Send(new JoinGameResponse
            {
                ResponseId = joinGameRequest.RequestId,
                LocalizedFailure = failure,
                Success = false
            });
            return;
        }

        EnterCustomGame(game);
        _conn.Send(new JoinGameResponse
        {
            ResponseId = joinGameRequest.RequestId
        });
    }

    private void EnterCustomGame(Game game)
    {
        JoinGame(game);
        game.SendGameInfoNotifications();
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
                HandleCreateCustomGameRequest(createGameRequest);
                break;
        }
    }

    private void HandleCreateCustomGameRequest(CreateGameRequest createGameRequest)
    {
        // The game takes in the creator's whole group (CustomGame), so it is not created unless every member can join
        // it: not blocked from games (the creator's own block is checked in HandleCreateGameRequest), and not in a game
        // already. Joining this one would take a player out of their game on the lobby's side while their client stays
        // in it: a match not launched yet would be cancelled with them as the dodger, and one in progress would lose
        // their chat. The stock client offers Custom whatever the members are doing.
        foreach (long groupMember in _groupRegistry.GetPlayerGroup(_conn.AccountId).Members)
        {
            string memberDisableReason = _availability.GetBlockReason(groupMember, DisableFlags.Games);
            if (memberDisableReason is not null)
            {
                _conn.Send(new CreateGameResponse
                {
                    ResponseId = createGameRequest.RequestId,
                    LocalizedFailure = GameTypeAvailabilityManager.LocalizedFailure,
                    Success = false
                });
                _conn.SendSystemMessage(
                    $"{LobbyServerUtils.GetHandle(groupMember)} cannot join matches due to {memberDisableReason}.");
                return;
            }

            if (_sessionRegistry.GetClientConnection(groupMember)?.IsInGame() == true)
            {
                log.Info($"{_conn.Handle} attempted to create a custom game "
                         + $"while {LobbyServerUtils.GetHandle(groupMember)} is in a game");
                // The client shows the failure in a popup
                _conn.Send(new CreateGameResponse
                {
                    ResponseId = createGameRequest.RequestId,
                    LocalizedFailure = CustomGameMessages.OtherPlayerInGame(groupMember),
                    Success = false
                });
                return;
            }
        }

        Game game = _customGames.CreateGame(
            _conn.AccountId,
            createGameRequest.GameConfig,
            _subTypes.Get(GameType.Custom),
            out LocalizationPayload error);
        if (game == null)
        {
            _conn.Send(new CreateGameResponse
            {
                ResponseId = createGameRequest.RequestId,
                LocalizedFailure = error,
                Success = false,
                AllowRetry = true,
            });
            return;
        }
        _groupRegistry.GetPlayerGroup(_conn.AccountId).Members
            .ForEach(groupMember => _sessionRegistry.GetClientConnection(groupMember)?.JoinGame(game));
        game.SendGameInfoNotifications();
        _conn.Send(new CreateGameResponse
        {
            ResponseId = createGameRequest.RequestId,
            AllowRetry = true,
        });
    }

    private void HandleCreateTutorialGameRequest(CreateGameRequest request)
    {
        TutorialGame game = TutorialManager.StartTutorial(_conn.AccountId, out LocalizationPayload error);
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
        PracticeGame game = PracticeManager.StartPractice(_conn.AccountId, out LocalizationPayload error, out bool allowRetry);
        _conn.Send(new CreateGameResponse
        {
            ResponseId = request.RequestId,
            LocalizedFailure = error,
            Success = game is not null,
            AllowRetry = allowRetry,
        });
    }

    private void HandleGameInfoUpdateRequest(GameInfoUpdateRequest gameInfoUpdateRequest)
    {
        Game game = _customGames.GetMyGame(_conn.AccountId);

        if (game.GameSubType.Mods.Contains(GameSubType.SubTypeMods.RankedFreelancerSelection)) {
            List<LobbyPlayerInfo> hasControllingPlayerId = gameInfoUpdateRequest.TeamInfo.TeamPlayerInfo.FindAll(p => p.ControllingPlayerId != 0);
            if (hasControllingPlayerId.Count > 0) {
                bool success1 = _customGames.BalanceTeams(_conn.AccountId, new List<BalanceTeamSlot>());
                _conn.Send(new BalancedTeamResponse
                {
                    Success = success1,
                    ResponseId = gameInfoUpdateRequest.RequestId,
                    Slots = new List<BalanceTeamSlot>()
                });
                _conn.Send(new ChatNotification
                {
                    ConsoleMessageType = ConsoleMessageType.SystemMessage,
                    Text = "Controlling multiple characters is not allowed in this mode. "
                           + "If you want to control multiple characters, please select Deathmatch mode. "
                           + "Normal bots are allowed, however."
                });
                return;
            }
        }

        bool success = _customGames.UpdateGameInfo(_conn.AccountId, gameInfoUpdateRequest.GameInfo, gameInfoUpdateRequest.TeamInfo);

        _conn.Send(new GameInfoUpdateResponse
        {
            Success = success,
            ResponseId = gameInfoUpdateRequest.RequestId,
            GameInfo = game?.GameInfo,
            TeamInfo = LobbyTeamInfo.FromServer(game?.TeamInfo, 0, new MatchmakingQueueConfig()),
        });
    }

    private void HandleBalancedTeamRequest(BalancedTeamRequest request)
    {
        bool success = _customGames.BalanceTeams(_conn.AccountId, request.Slots);
        _conn.Send(new BalancedTeamResponse
        {
            Success = success,
            ResponseId = request.RequestId,
            Slots = request.Slots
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

    private void HandleGameInvitationRequest(GameInvitationRequest request)
    {
        string inviteeHandle = InviteRules.CleanHandle(request.InviteeHandle);

        var response = new GameInvitationResponse
        {
            InviteeHandle = inviteeHandle,
            ResponseId = request.RequestId,
            Success = false
        };

        if (CurrentGame is not CustomGame game)
        {
            log.Info($"{_conn.Handle} attempted to invite {inviteeHandle} to a custom game while not being in one");
            response.LocalizedFailure = CustomGameMessages.NotInAGame;
            _conn.Send(response);
            return;
        }

        if (game.GameStatus != GameStatus.Assembling)
        {
            log.Info($"{_conn.Handle} attempted to invite {inviteeHandle} to custom game {game.ProcessCode} that has already launched");
            response.LocalizedFailure = CustomGameMessages.GameAlreadyLaunched;
            _conn.Send(response);
            return;
        }

        LocalizationPayload failure = InviteRules.ResolveInvitee(
            _conn, inviteeHandle, InviteTarget, out long inviteeAccountId);
        if (failure is not null)
        {
            response.LocalizedFailure = failure;
            _conn.Send(response);
            return;
        }

        PersistedAccountData account = DB.Get().AccountDao.GetAccount(_conn.AccountId);
        PersistedAccountData inviteeAccount = DB.Get().AccountDao.GetAccount(inviteeAccountId);

        if (account is null || inviteeAccount is null)
        {
            log.Error($"Failed to send game invite request: "
                      + $"account={account?.Handle} "
                      + $"inviteeAccount={inviteeAccount?.Handle}.");
            _conn.Send(response);
            return;
        }

        failure = InviteRules.CheckInvitee(
            account, inviteeAccount, inviteeHandle, InviteTarget, out bool shadowBanned, out IClientConnection invitee);
        if (shadowBanned)
        {
            response.Success = true;
            _conn.Send(response);
            return;
        }

        if (failure is not null)
        {
            response.LocalizedFailure = failure;
            _conn.Send(response);
            return;
        }

        if (invitee.IsInGame())
        {
            log.Info($"{_conn.Handle} attempted to invite {inviteeHandle} who is already in a game to a custom game");
            response.LocalizedFailure = CustomGameMessages.OtherPlayerInGame(inviteeAccountId);
            _conn.Send(response);
            return;
        }

        if (invitee.IsInQueue())
        {
            log.Info($"{_conn.Handle} attempted to invite {inviteeHandle} who is in a queue to a custom game");
            response.LocalizedFailure = CustomGameMessages.OtherPlayerAlreadyQueueing(inviteeAccountId);
            _conn.Send(response);
            return;
        }

        CustomGameInvite invite = _customGames.Invites.Create(
            _conn.AccountId, inviteeAccountId, game.ProcessCode, request.RequestId);
        if (invite is null)
        {
            log.Info($"{_conn.Handle} attempted to invite {inviteeHandle} to custom game {game.ProcessCode} "
                     + "while they have a pending invite to it");
            response.LocalizedFailure = CustomGameMessages.AlreadyInvitedPlayer(inviteeAccountId);
            _conn.Send(response);
            return;
        }

        invitee.Send(new GameInviteConfirmationRequest
        {
            RequestId = invite.InviteId,
            GameCreatorHandle = account.Handle,
            GameCreatorAccountId = account.AccountId,
            InitialRequestId = request.RequestId
        });
        if (EvosConfiguration.GetPingOnGroupRequest())
        {
            invitee.Send(new ChatNotification
            {
                SenderAccountId = _conn.AccountId,
                SenderHandle = account.Handle,
                ConsoleMessageType = ConsoleMessageType.WhisperChat,
                LocalizedText = CustomGameMessages.GameInvite
            });
        }

        log.Info($"{_conn.AccountId}/{account.Handle} invited {inviteeAccountId}/{inviteeHandle} "
                 + $"to custom game {game.ProcessCode} (invite {invite.InviteId})");
        response.Success = true;
        _conn.Send(response);
    }

    private void HandleGameInviteConfirmationResponse(GameInviteConfirmationResponse response)
    {
        CustomGameInvite invite = _customGames.Invites.Take(response.ResponseId, _conn.AccountId);
        if (invite is null)
        {
            log.Info($"{_conn.Handle} responded to unknown game invite {response.ResponseId} "
                     + $"from {LobbyServerUtils.GetHandle(response.GameCreatorAccountId)}: accepted={response.Accepted}");
            // The invite is gone if its game was removed, or if the player joined a game (then it's a stale popup)
            if (response.Accepted && CurrentGame is null)
            {
                _conn.SendSystemMessage(CustomGameMessages.GameNoLongerAvailable);
            }
            return;
        }

        string inviterHandle = LobbyServerUtils.GetHandle(invite.InviterAccountId);
        if (response.GameCreatorAccountId != invite.InviterAccountId
            || response.InitialRequestId != invite.InitialRequestId)
        {
            log.Warn($"{_conn.Handle} responded to game invite {invite.InviteId} from {inviterHandle} with wrong data: "
                     + $"GameCreatorAccountId={response.GameCreatorAccountId} (expected {invite.InviterAccountId}), "
                     + $"InitialRequestId={response.InitialRequestId} (expected {invite.InitialRequestId})");
            if (response.Accepted)
            {
                _conn.SendSystemMessage(CustomGameMessages.GameNoLongerAvailable);
            }
            return;
        }

        if (!response.Accepted)
        {
            log.Info($"{_conn.Handle} rejected game invite {invite.InviteId} to {invite.ProcessCode} from {inviterHandle}");
            _notifier.SendSystemMessage(
                invite.InviterAccountId,
                CustomGameMessages.OtherPlayerRejectedInvite(_conn.AccountId));
            return;
        }

        // Joining a game removes pending invites, so this is a race
        if (CurrentGame is not null)
        {
            log.Info($"{_conn.Handle} accepted game invite {invite.InviteId} to {invite.ProcessCode} from {inviterHandle} "
                     + $"while in {CurrentGame.ProcessCode}");
            _notifier.SendSystemMessage(
                invite.InviterAccountId,
                CustomGameMessages.FailedToJoinGame(_conn.AccountId));
            return;
        }

        if (_conn.IsInQueue())
        {
            log.Info($"{_conn.Handle} accepted game invite {invite.InviteId} to {invite.ProcessCode} from {inviterHandle} "
                     + "while in a queue");
            _conn.SendSystemMessage(CustomGameMessages.OtherPlayerAlreadyQueueing(_conn.AccountId));
            _notifier.SendSystemMessage(
                invite.InviterAccountId,
                CustomGameMessages.FailedToJoinGame(_conn.AccountId));
            return;
        }

        // The block can be set after the invite was sent
        string joinGameDisableReason = _availability.GetBlockReason(_conn.AccountId, DisableFlags.Games);
        if (joinGameDisableReason is not null)
        {
            log.Info($"{_conn.Handle} accepted game invite {invite.InviteId} to {invite.ProcessCode} from {inviterHandle} "
                     + "while blocked from games");
            _conn.SendSystemMessage($"You cannot join matches due to {joinGameDisableReason}.");
            _notifier.SendSystemMessage(
                invite.InviterAccountId,
                CustomGameMessages.FailedToJoinGame(_conn.AccountId));
            return;
        }

        _conn.ResetReadyState();
        Game game = _customGames.JoinGameAsInvitee(_conn.AccountId, invite.ProcessCode, out LocalizationPayload failure);
        if (game is null)
        {
            log.Info($"{_conn.Handle} accepted game invite {invite.InviteId} to {invite.ProcessCode} from {inviterHandle} "
                     + "but failed to join");
            _conn.SendSystemMessage(failure);
            _notifier.SendSystemMessage(
                invite.InviterAccountId,
                CustomGameMessages.FailedToJoinGame(_conn.AccountId));
            return;
        }

        log.Info($"{_conn.Handle} accepted game invite {invite.InviteId} to {invite.ProcessCode} from {inviterHandle}");
        EnterCustomGame(game);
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
        PersistedAccountData account = DB.Get().AccountDao.GetAccount(_conn.AccountId);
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

    private void HandleSubscribeToCustomGamesRequest(SubscribeToCustomGamesRequest request)
    {
        _customGames.Subscribe(_conn);
    }

    private void HandleUnsubscribeFromCustomGamesRequest(UnsubscribeFromCustomGamesRequest request)
    {
        _customGames.Unsubscribe(_conn);
    }
}
