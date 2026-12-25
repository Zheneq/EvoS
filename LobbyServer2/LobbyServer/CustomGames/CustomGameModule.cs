using System.Collections.Generic;
using System.Collections.Immutable;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.CustomGames;

// A player's custom game requests: joining a game, its settings and teams, invites, and the custom game browser.
// Creating one is a CreateGameRequest, which GameLifecycleModule passes on (CreateGame). The player's current game is
// the connection's (GameLifecycleModule's).
public class CustomGameModule(
    IClientConnection conn,
    ISessionRegistry sessionRegistry,
    IGroupRegistry groupRegistry,
    CustomGameManager customGames,
    IClientNotifier notifier,
    GameTypeAvailabilityManager availability,
    SubTypeCatalog subTypes,
    AccountDao accounts) : ILobbyModule
{
    private static readonly ILog log = LogManager.GetLogger(typeof(CustomGameModule));
    private const string InviteTarget = "a custom game";

    public void Register(IHandlerRegistry registry)
    {
        registry.Register<JoinGameRequest>(HandleJoinGameRequest);
        registry.Register<GameInfoUpdateRequest>(HandleGameInfoUpdateRequest);
        registry.Register<BalancedTeamRequest>(HandleBalancedTeamRequest);
        registry.Register<GameInvitationRequest>(HandleGameInvitationRequest);
        registry.Register<GameInviteConfirmationResponse>(HandleGameInviteConfirmationResponse);
        registry.Register<SubscribeToCustomGamesRequest>(HandleSubscribeToCustomGamesRequest);
        registry.Register<UnsubscribeFromCustomGamesRequest>(HandleUnsubscribeFromCustomGamesRequest);
    }

    private void HandleJoinGameRequest(JoinGameRequest joinGameRequest)
    {
        conn.ResetReadyState();

        string joinGameDisableReason = availability.GetBlockReason(conn.AccountId, DisableFlags.Games);
        if (joinGameDisableReason is not null)
        {
            conn.Send(new JoinGameResponse
            {
                ResponseId = joinGameRequest.RequestId,
                LocalizedFailure = GameTypeAvailabilityManager.LocalizedFailure,
                Success = false
            });
            conn.SendSystemMessage($"You cannot join matches due to {joinGameDisableReason}.");
            return;
        }

        Game game = customGames.JoinGame(
            conn.AccountId,
            joinGameRequest.GameServerProcessCode,
            joinGameRequest.AsSpectator,
            out LocalizationPayload failure);
        if (game == null)
        {
            conn.Send(new JoinGameResponse
            {
                ResponseId = joinGameRequest.RequestId,
                LocalizedFailure = failure,
                Success = false
            });
            return;
        }

        EnterCustomGame(game);
        conn.Send(new JoinGameResponse
        {
            ResponseId = joinGameRequest.RequestId
        });
    }

    private void EnterCustomGame(Game game)
    {
        conn.JoinGame(game);
        game.SendGameInfoNotifications();
    }

    // A CreateGameRequest for a custom game, once GameLifecycleModule has checked that the player is not blocked
    public void CreateGame(CreateGameRequest createGameRequest)
    {
        // The game takes in the creator's whole group (CustomGame), so it is not created unless every member can join
        // it: not blocked from games (GameLifecycleModule has checked the creator's own block), and not in a game
        // already. Joining this one would take a player out of their game on the lobby's side while their client stays
        // in it: a match not launched yet would be cancelled with them as the dodger, and one in progress would lose
        // their chat. The stock client offers Custom whatever the members are doing.
        // Read once: the members checked are the ones on the team and in the game, however the group changes meanwhile.
        ImmutableList<long> members = groupRegistry.GetPlayerGroup(conn.AccountId).Members;
        foreach (long groupMember in members)
        {
            string memberDisableReason = availability.GetBlockReason(groupMember, DisableFlags.Games);
            if (memberDisableReason is not null)
            {
                conn.Send(new CreateGameResponse
                {
                    ResponseId = createGameRequest.RequestId,
                    LocalizedFailure = GameTypeAvailabilityManager.LocalizedFailure,
                    Success = false
                });
                conn.SendSystemMessage(
                    $"{LobbyServerUtils.GetHandle(groupMember)} cannot join matches due to {memberDisableReason}.");
                return;
            }

            if (sessionRegistry.GetClientConnection(groupMember)?.IsInGame() == true)
            {
                log.Info($"{conn.Handle} attempted to create a custom game "
                         + $"while {LobbyServerUtils.GetHandle(groupMember)} is in a game");
                // The client shows the failure in a popup
                conn.Send(new CreateGameResponse
                {
                    ResponseId = createGameRequest.RequestId,
                    LocalizedFailure = CustomGameMessages.OtherPlayerInGame(groupMember),
                    Success = false
                });
                return;
            }
        }

        Game game = customGames.CreateGame(
            conn.AccountId,
            members,
            createGameRequest.GameConfig,
            subTypes.Get(GameType.Custom),
            out LocalizationPayload error);
        if (game == null)
        {
            conn.Send(new CreateGameResponse
            {
                ResponseId = createGameRequest.RequestId,
                LocalizedFailure = error,
                Success = false,
                AllowRetry = true,
            });
            return;
        }
        members.ForEach(groupMember => sessionRegistry.GetClientConnection(groupMember)?.JoinGame(game));
        game.SendGameInfoNotifications();
        conn.Send(new CreateGameResponse
        {
            ResponseId = createGameRequest.RequestId,
            AllowRetry = true,
        });
    }

    private void HandleGameInfoUpdateRequest(GameInfoUpdateRequest gameInfoUpdateRequest)
    {
        Game game = customGames.GetMyGame(conn.AccountId);
        if (game is null)
        {
            log.Warn($"{conn.Handle} attempted to update a custom game while not owning one in its lobby");
            conn.Send(new GameInfoUpdateResponse
            {
                Success = false,
                ResponseId = gameInfoUpdateRequest.RequestId,
            });
            return;
        }

        if (game.GameSubType.Mods.Contains(GameSubType.SubTypeMods.RankedFreelancerSelection)) {
            List<LobbyPlayerInfo> hasControllingPlayerId = gameInfoUpdateRequest.TeamInfo.TeamPlayerInfo.FindAll(p => p.ControllingPlayerId != 0);
            if (hasControllingPlayerId.Count > 0) {
                bool success1 = customGames.BalanceTeams(conn.AccountId, new List<BalanceTeamSlot>());
                conn.Send(new BalancedTeamResponse
                {
                    Success = success1,
                    ResponseId = gameInfoUpdateRequest.RequestId,
                    Slots = new List<BalanceTeamSlot>()
                });
                conn.Send(new ChatNotification
                {
                    ConsoleMessageType = ConsoleMessageType.SystemMessage,
                    Text = "Controlling multiple characters is not allowed in this mode. "
                           + "If you want to control multiple characters, please select Deathmatch mode. "
                           + "Normal bots are allowed, however."
                });
                return;
            }
        }

        bool success = customGames.UpdateGameInfo(conn.AccountId, gameInfoUpdateRequest.GameInfo, gameInfoUpdateRequest.TeamInfo);

        conn.Send(new GameInfoUpdateResponse
        {
            Success = success,
            ResponseId = gameInfoUpdateRequest.RequestId,
            GameInfo = game.GameInfo,
            TeamInfo = LobbyTeamInfo.FromServer(game.TeamInfo, 0, new MatchmakingQueueConfig()),
        });
    }

    private void HandleBalancedTeamRequest(BalancedTeamRequest request)
    {
        bool success = customGames.BalanceTeams(conn.AccountId, request.Slots);
        conn.Send(new BalancedTeamResponse
        {
            Success = success,
            ResponseId = request.RequestId,
            Slots = request.Slots
        });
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

        if (conn.CurrentGame is not CustomGame game)
        {
            log.Info($"{conn.Handle} attempted to invite {inviteeHandle} to a custom game while not being in one");
            response.LocalizedFailure = CustomGameMessages.NotInAGame;
            conn.Send(response);
            return;
        }

        if (game.GameStatus != GameStatus.Assembling)
        {
            log.Info($"{conn.Handle} attempted to invite {inviteeHandle} to custom game {game.ProcessCode} that has already launched");
            response.LocalizedFailure = CustomGameMessages.GameAlreadyLaunched;
            conn.Send(response);
            return;
        }

        LocalizationPayload failure = InviteRules.ResolveInvitee(
            conn, inviteeHandle, InviteTarget, out long inviteeAccountId);
        if (failure is not null)
        {
            response.LocalizedFailure = failure;
            conn.Send(response);
            return;
        }

        PersistedAccountData account = accounts.GetAccount(conn.AccountId);
        PersistedAccountData inviteeAccount = accounts.GetAccount(inviteeAccountId);

        if (account is null || inviteeAccount is null)
        {
            log.Error($"Failed to send game invite request: "
                      + $"account={account?.Handle} "
                      + $"inviteeAccount={inviteeAccount?.Handle}.");
            conn.Send(response);
            return;
        }

        failure = InviteRules.CheckInvitee(
            sessionRegistry,
            account,
            inviteeAccount,
            inviteeHandle,
            InviteTarget,
            out bool shadowBanned,
            out IClientConnection invitee);
        if (shadowBanned)
        {
            response.Success = true;
            conn.Send(response);
            return;
        }

        if (failure is not null)
        {
            response.LocalizedFailure = failure;
            conn.Send(response);
            return;
        }

        if (invitee.IsInGame())
        {
            log.Info($"{conn.Handle} attempted to invite {inviteeHandle} who is already in a game to a custom game");
            response.LocalizedFailure = CustomGameMessages.OtherPlayerInGame(inviteeAccountId);
            conn.Send(response);
            return;
        }

        if (invitee.IsInQueue())
        {
            log.Info($"{conn.Handle} attempted to invite {inviteeHandle} who is in a queue to a custom game");
            response.LocalizedFailure = CustomGameMessages.OtherPlayerAlreadyQueueing(inviteeAccountId);
            conn.Send(response);
            return;
        }

        CustomGameInvite invite = customGames.Invites.Create(
            conn.AccountId, inviteeAccountId, game.ProcessCode, request.RequestId);
        if (invite is null)
        {
            log.Info($"{conn.Handle} attempted to invite {inviteeHandle} to custom game {game.ProcessCode} "
                     + "while they have a pending invite to it");
            response.LocalizedFailure = CustomGameMessages.AlreadyInvitedPlayer(inviteeAccountId);
            conn.Send(response);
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
                SenderAccountId = conn.AccountId,
                SenderHandle = account.Handle,
                ConsoleMessageType = ConsoleMessageType.WhisperChat,
                LocalizedText = CustomGameMessages.GameInvite
            });
        }

        log.Info($"{conn.AccountId}/{account.Handle} invited {inviteeAccountId}/{inviteeHandle} "
                 + $"to custom game {game.ProcessCode} (invite {invite.InviteId})");
        response.Success = true;
        conn.Send(response);
    }

    private void HandleGameInviteConfirmationResponse(GameInviteConfirmationResponse response)
    {
        CustomGameInvite invite = customGames.Invites.Take(response.ResponseId, conn.AccountId);
        if (invite is null)
        {
            log.Info($"{conn.Handle} responded to unknown game invite {response.ResponseId} "
                     + $"from {LobbyServerUtils.GetHandle(response.GameCreatorAccountId)}: accepted={response.Accepted}");
            // The invite is gone if its game was removed, or if the player joined a game (then it's a stale popup)
            if (response.Accepted && conn.CurrentGame is null)
            {
                conn.SendSystemMessage(CustomGameMessages.GameNoLongerAvailable);
            }
            return;
        }

        string inviterHandle = LobbyServerUtils.GetHandle(invite.InviterAccountId);
        if (response.GameCreatorAccountId != invite.InviterAccountId
            || response.InitialRequestId != invite.InitialRequestId)
        {
            log.Warn($"{conn.Handle} responded to game invite {invite.InviteId} from {inviterHandle} with wrong data: "
                     + $"GameCreatorAccountId={response.GameCreatorAccountId} (expected {invite.InviterAccountId}), "
                     + $"InitialRequestId={response.InitialRequestId} (expected {invite.InitialRequestId})");
            if (response.Accepted)
            {
                conn.SendSystemMessage(CustomGameMessages.GameNoLongerAvailable);
            }
            return;
        }

        if (!response.Accepted)
        {
            log.Info($"{conn.Handle} rejected game invite {invite.InviteId} to {invite.ProcessCode} from {inviterHandle}");
            notifier.SendSystemMessage(
                invite.InviterAccountId,
                CustomGameMessages.OtherPlayerRejectedInvite(conn.AccountId));
            return;
        }

        // Joining a game removes pending invites, so this is a race
        if (conn.CurrentGame is not null)
        {
            log.Info($"{conn.Handle} accepted game invite {invite.InviteId} to {invite.ProcessCode} from {inviterHandle} "
                     + $"while in {conn.CurrentGame.ProcessCode}");
            notifier.SendSystemMessage(
                invite.InviterAccountId,
                CustomGameMessages.FailedToJoinGame(conn.AccountId));
            return;
        }

        if (conn.IsInQueue())
        {
            log.Info($"{conn.Handle} accepted game invite {invite.InviteId} to {invite.ProcessCode} from {inviterHandle} "
                     + "while in a queue");
            conn.SendSystemMessage(CustomGameMessages.OtherPlayerAlreadyQueueing(conn.AccountId));
            notifier.SendSystemMessage(
                invite.InviterAccountId,
                CustomGameMessages.FailedToJoinGame(conn.AccountId));
            return;
        }

        // The block can be set after the invite was sent
        string joinGameDisableReason = availability.GetBlockReason(conn.AccountId, DisableFlags.Games);
        if (joinGameDisableReason is not null)
        {
            log.Info($"{conn.Handle} accepted game invite {invite.InviteId} to {invite.ProcessCode} from {inviterHandle} "
                     + "while blocked from games");
            conn.SendSystemMessage($"You cannot join matches due to {joinGameDisableReason}.");
            notifier.SendSystemMessage(
                invite.InviterAccountId,
                CustomGameMessages.FailedToJoinGame(conn.AccountId));
            return;
        }

        conn.ResetReadyState();
        Game game = customGames.JoinGameAsInvitee(conn.AccountId, invite.ProcessCode, out LocalizationPayload failure);
        if (game is null)
        {
            log.Info($"{conn.Handle} accepted game invite {invite.InviteId} to {invite.ProcessCode} from {inviterHandle} "
                     + "but failed to join");
            conn.SendSystemMessage(failure);
            notifier.SendSystemMessage(
                invite.InviterAccountId,
                CustomGameMessages.FailedToJoinGame(conn.AccountId));
            return;
        }

        log.Info($"{conn.Handle} accepted game invite {invite.InviteId} to {invite.ProcessCode} from {inviterHandle}");
        EnterCustomGame(game);
    }

    private void HandleSubscribeToCustomGamesRequest(SubscribeToCustomGamesRequest request)
    {
        customGames.Subscribe(conn);
    }

    private void HandleUnsubscribeFromCustomGamesRequest(UnsubscribeFromCustomGamesRequest request)
    {
        customGames.Unsubscribe(conn);
    }
}
