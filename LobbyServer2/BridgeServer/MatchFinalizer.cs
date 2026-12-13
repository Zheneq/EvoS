using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.BridgeServer;

// The end of a game: its result recorded (match history, Elo, accolades), the results and the reports sent, the leavers
// pardoned, the game server shut down. One entry point for each way a game ends: the game server reports the end or is
// lost (End), the match is cancelled (EndCancelled), the lobby shuts down (StopForShutdown). Reaches the game through
// IFinalizationHost, whose comment says which of its members are transitional.
// matchmaking: the Elo update (IMatchmakingManager.OnGameEnded); in 3d it subscribes to Game.OnGameFinished instead.
public class MatchFinalizer(
    IFinalizationHost game,
    FinalizationPolicy policy,
    MatchHistoryDao history,
    IMatchmakingManager matchmaking,
    IGameReports reports,
    TimeProvider timeProvider)
{
    private static readonly ILog log = LogManager.GetLogger(typeof(MatchFinalizer));

    // The game server reports the end of the game with its summary, or was lost (summary null). Runs on the bridge
    // receive loop, up to the results and the shutdown, which wait.
    public void End(LobbyGameSummary summary)
    {
        DateTime matchEndTime = timeProvider.GetUtcNow().UtcDateTime;
        // Counted from the end, as the results are, however long the history save and the Elo update below take
        game.StopTime = matchEndTime.Add(TimeSpan.FromSeconds(8));
        LobbyGameInfo gameInfo = game.GameInfo;
        if (gameInfo is not null) // we can end up here before the game started assembling
        {
            gameInfo.GameResult = summary?.GameResult ?? GameResult.TieGame;

            if (gameInfo.GameResult is GameResult.NoResult or GameResult.TieGame)
            {
                try
                {
                    game.GrantQueuePriorityToInnocents();
                }
                catch (Exception e)
                {
                    log.Error($"Failed to grant queue priority to the players of {game.ProcessCode}", e);
                }
            }
        }

        game.GameSummary = summary;

        Task matchResultsSent = Task.CompletedTask;
        if (summary != null)
        {
            log.Info($"Game {gameInfo?.Name} at {summary.GameServerAddress} finished " +
                     $"({summary.NumOfTurns} turns), " +
                     $"{summary.GameResult} {summary.TeamAPoints}-{summary.TeamBPoints}");

            bool hasGameResult = summary.GameResult is >= GameResult.TieGame and <= GameResult.TeamBWon;
            if (hasGameResult && policy.ProcessAccolades)
            {
                try
                {
                    summary.BadgeAndParticipantsInfo = AccoladeUtils.ProcessGameSummary(summary);
                }
                catch (Exception ex)
                {
                    log.Error("Failed to process game summary", ex);
                }
            }

            // Once the accolades are in, which the results carry. Started before the history save and the Elo update,
            // so that they don't hold the results up: the client gives up waiting for them soon after the GG window.
            matchResultsSent = SendMatchResultsAfterGG(summary);

            if (hasGameResult)
            {
                try
                {
                    history.Save(MatchHistoryDao.MatchEntry.Cons(
                        gameInfo,
                        summary,
                        matchEndTime,
                        game.Players
                            .DistinctBy(data => data.AccountId)
                            .ToDictionary(data => data.AccountId, data => data.GetSubType(gameInfo.GameConfig)),
                        unrated: game.SkipEloUpdate));
                }
                catch (Exception e)
                {
                    log.Error($"Failed to save the match history of {game.ProcessCode}", e);
                }
            }
        }
        else
        {
            log.Info($"Game {gameInfo?.Name} at {game.ServerName} ({game.ServerAddress}) finished abruptly");
        }
        if (!game.SkipEloUpdate)
        {
            try
            {
                matchmaking.OnGameEnded(gameInfo, summary, game.GameSubType, game.Players.ToList(), game.SubTypeSnapshot);
            }
            catch (Exception e)
            {
                log.Error("Failed to update elo", e);
            }
        }

        game.RaiseGameFinished();

        if (gameInfo is not null) // we can end up here before the game started assembling
        {
            gameInfo.GameStatus = GameStatus.Stopped;
        }

        try
        {
            game.PardonQueuePenalties();
        }
        catch (Exception e)
        {
            log.Error($"Failed to pardon the queue penalties of {game.ProcessCode}", e);
        }

        _ = FinalizeGame(summary, matchResultsSent);
    }

    // The match is cancelled (Game.CancelMatch), which has told the players and blamed the dodger: there is no result to
    // record
    public void EndCancelled()
    {
        game.RaiseGameFinished();
        game.Terminate();
    }

    // The lobby shuts down (IGameRegistry.StopAllGames): a game still running ends now, with no result
    public void StopForShutdown()
    {
        game.RaiseGameFinished();
        LobbyGameInfo gameInfo = game.GameInfo;
        if (gameInfo is not null)
        {
            bool wasRunning = gameInfo.GameStatus != GameStatus.Stopped;
            gameInfo.GameStatus = GameStatus.Stopped;
            if (wasRunning)
            {
                // Stopped before the game server could send the summary, so the game has no result
                game.PardonQueuePenalties();
            }
            game.SendGameInfoNotifications();
            foreach (IClientConnection conn in game.GetClients())
            {
                conn?.SendGameUnassignmentNotification();
            }
        }
        game.Terminate();
    }

    // Sends the results to the players when the GG window ends. Nothing observes a failure but the log: FinalizeGame
    // waits for this and carries on.
    private async Task SendMatchResultsAfterGG(LobbyGameSummary summary)
    {
        try
        {
            //Wait 5 seconds for gg Usages
            // TODO game server is supposed to send game summary after GGs (see ObjectivePoints.EndGame)
            TimeSpan ggWindow = policy.HasGGWindow ? LobbyConfiguration.GetServerGGTime() : TimeSpan.Zero;
            await Task.Delay(ggWindow, timeProvider);

            foreach (IClientConnection client in game.GetClients())
            {
                MatchResultsNotification response = new MatchResultsNotification
                {
                    BadgeAndParticipantsInfo = summary.BadgeAndParticipantsInfo,
                    //Todo xp and stuff
                    BaseXpGained = 0,
                    CurrencyRewards = new List<MatchResultsNotification.CurrencyReward>()
                };
                client?.Send(response);
            }
        }
        catch (Exception e)
        {
            log.Error($"Failed to send the match results of {game.ProcessCode}", e);
        }
    }

    // Nothing in the end of the game waits for the reports, so a slow stats API or a failing report does not hold it
    // up; a failure is logged.
    private async Task SendReports(LobbyGameSummary summary)
    {
        try
        {
            await reports.SendAsync(game, summary, policy.SendStats);
        }
        catch (Exception e)
        {
            log.Error($"Failed to send the reports of {game.ProcessCode}", e);
        }
    }

    private async Task FinalizeGame(LobbyGameSummary summary, Task matchResultsSent)
    {
        if (summary != null)
        {
            _ = SendReports(summary);

            await matchResultsSent;

            //Wait a bit so people can look at stuff but we do have to send it so server can restart
            await Task.Delay(LobbyConfiguration.GetServerShutdownTime(), timeProvider);
        }

        try
        {
            game.SendGameInfoNotifications(); // sending GameStatus.Stopped to the client triggers leaving the game
        }
        catch (Exception e)
        {
            log.Error($"Failed to send the stopped game {game.ProcessCode} to its players", e);
        }

        // Whatever failed before. A game left registered also leaves the lobby's wait for the games to end (LobbyShutdown)
        // waiting, if it was the last: the wait checks again when a game is unregistered.
        game.Terminate();
    }
}
