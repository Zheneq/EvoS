using System;
using System.Collections.Generic;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Character;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.SoloGames;

/// <summary>
/// Starts practice and tutorial games. A failure comes back as the error to put into the <c>CreateGameResponse</c>.
/// </summary>
public class SoloGameLauncher(
    IGameFactory factory,
    IServerPool servers,
    IGameRegistry games,
    IGroupRegistry groups,
    AccountDao accounts)
{
    private static readonly ILog log = LogManager.GetLogger(typeof(SoloGameLauncher));

    public SoloGame StartPractice(long accountId, out LocalizationPayload error, out bool allowRetry)
    {
        if (!LobbyConfiguration.GetGameTypePracticeAvailable())
        {
            log.Info($"{LobbyServerUtils.GetHandle(accountId)} attempted to start a practice game while it is disabled");
            error = LocalizationPayload.Create("DisabledByAdmin@Matchmaking");
            allowRetry = false;
            return null;
        }

        // Shown in a popup, after which the client lets the player ready up again
        allowRetry = true;

        CharacterType characterType = accounts.GetAccount(accountId).AccountComponent.LastCharacter;
        error = CharacterRules.CheckCharacter(characterType, GameType.Practice);
        if (error is not null)
        {
            log.Warn($"{LobbyServerUtils.GetHandle(accountId)} attempted to start a practice game as {characterType}");
            return null;
        }

        return Start(
            accountId,
            GameType.Practice,
            Maps.VR_Practice,
            SoloSubTypes.Practice,
            account => LobbyServerPlayerInfo.Of(account),
            LocalizationPayload.Create("FailedStartGameServer@Frontend"),
            out error);
    }

    // The server is reserved before the CreateGameResponse is sent because the client ignores
    // an unassignment while waiting for a tutorial: failures must be reported in the response.
    public SoloGame StartTutorial(long accountId, out LocalizationPayload error)
    {
        return Start(
            accountId,
            GameType.Tutorial,
            Maps.CargoShip_Tutorial1,
            SoloSubTypes.Tutorial,
            CreateTutorialPlayer,
            // Shown on the loading screen while the client keeps retrying
            LocalizationPayload.Create(
                "WaitingForStatus",
                "Global",
                LocalizationArg_LocalizationPayload.Create(LocalizationPayload.Create("ServerResources", "Global"))),
            out error);
    }

    private static LobbyServerPlayerInfo CreateTutorialPlayer(PersistedAccountData account)
    {
        PersistedCharacterData charData = account.CharacterData.TryGetValue(CharacterType.Scoundrel, out var existing)
            ? existing
            : new PersistedCharacterData(CharacterType.Scoundrel);

        LobbyServerPlayerInfo playerInfo = LobbyServerPlayerInfo.Of(account);
        playerInfo.CharacterInfo = LobbyCharacterInfo.Of(charData);
        return playerInfo;
    }

    private SoloGame Start(
        long accountId,
        GameType gameType,
        string map,
        List<GameSubType> subTypes,
        Func<PersistedAccountData, LobbyServerPlayerInfo> createPlayer,
        LocalizationPayload noServerError,
        out LocalizationPayload error)
    {
        GroupInfo group = groups.GetPlayerGroup(accountId);
        if (group is not null && !group.IsSolo())
        {
            log.Warn($"{LobbyServerUtils.GetHandle(accountId)} attempted to start a {gameType} game "
                     + $"while in group {group.GroupId} of {group.Members.Count}");
            error = LocalizationPayload.Create(
                "BadGroupSizeForQueue",
                "Matchmaking",
                LocalizationArg_Int32.Create(group.Members.Count));
            return null;
        }

        BridgeServerProtocol server = servers.GetServer(true);
        if (server is null)
        {
            log.Warn($"No available server for the {gameType} game of {LobbyServerUtils.GetHandle(accountId)}");
            error = noServerError;
            return null;
        }

        LobbyServerPlayerInfo player = createPlayer(accounts.GetAccount(accountId));
        player.ReadyState = ReadyState.Ready;
        player.TeamId = Team.TeamA;
        player.PlayerId = 1;
        player.IsGameOwner = true;

        SoloGame game = factory.CreateSoloGame(accountId, server, gameType, map, subTypes, player);
        if (!games.RegisterGame(game.ProcessCode, game))
        {
            log.Error($"Failed to register the {gameType} game of {LobbyServerUtils.GetHandle(accountId)}");
            server.Shutdown();
            error = LocalizationPayload.Create("UnknownErrorTryAgain@Frontend");
            return null;
        }
        game.Start();
        error = null;
        return game;
    }
}
