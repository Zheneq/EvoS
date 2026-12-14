using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.CustomGames;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Constants.Enums;
using log4net;
using PendingShutdownType = CentralServer.CentralServer.PendingShutdownType;

namespace CentralServer;

public interface ILobbyShutdown
{
    PendingShutdownType Pending { get; }

    /// <summary>
    /// <see cref="PendingShutdownType.WaitForGamesToEnd"/> pauses matchmaking and custom games until the last running
    /// game ends, <see cref="PendingShutdownType.WaitForPlayersToLeave"/> waits for the last session to end,
    /// <see cref="PendingShutdownType.Now"/> stops the server, <see cref="PendingShutdownType.None"/> calls a pending
    /// shutdown off. A wait with nothing to wait for (no game running, nobody online) stops the server at once, and
    /// <see cref="Pending"/> is <see cref="PendingShutdownType.Now"/> afterwards.
    /// </summary>
    void Request(PendingShutdownType type);
}

/// <summary>
/// Owns the pending shutdown state. The managers do not know it: it listens to their events. Subscribes in its
/// constructor, so it is a singleton that <see cref="LobbyServices.Activate"/> creates.
/// </summary>
public class LobbyShutdown : ILobbyShutdown
{
    private static readonly ILog log = LogManager.GetLogger(typeof(LobbyShutdown));

    private readonly ISessionRegistry _sessions;
    private readonly IGameRegistry _games;
    private readonly IMatchmakingManager _matchmaking;
    private readonly CustomGameManager _customGames;
    private readonly Lock _lock = new();

    private Action _stopDirectoryServer = () => { };
    private Action _stopApp = () => { };
    private volatile PendingShutdownType _pending;

    public LobbyShutdown(
        ISessionRegistry sessions,
        IGameRegistry games,
        IMatchmakingManager matchmaking,
        CustomGameManager customGames)
    {
        _sessions = sessions;
        _games = games;
        _matchmaking = matchmaking;
        _customGames = customGames;
        _sessions.OnSessionEnded += OnSessionEnded;
        _games.OnGameUnregistered += OnGameUnregistered;
    }

    /// <summary>Set once by the host: how to stop the directory server and the lobby app.</summary>
    public void SetHost(Action stopDirectoryServer, Action stopApp)
    {
        _stopDirectoryServer = stopDirectoryServer;
        _stopApp = stopApp;
    }

    public PendingShutdownType Pending => _pending;

    // The state changes before anything is done about it, and a stop under way ignores further requests: stopping the
    // games unregisters them, and the last one would otherwise start the stop again from inside it
    public void Request(PendingShutdownType type)
    {
        PendingShutdownType previous;
        lock (_lock)
        {
            previous = _pending;
            if (previous == PendingShutdownType.Now)
            {
                log.Info($"Shutting down already, ignoring {type}");
                return;
            }
            _pending = type;
        }

        if (type == PendingShutdownType.Now)
        {
            Stop();
            return;
        }

        log.Info($"Pending shutdown state is now {type}");
        switch (type)
        {
            case PendingShutdownType.None:
                if (previous == PendingShutdownType.WaitForGamesToEnd)
                {
                    _matchmaking.Enabled = true;
                    _customGames.Enabled = true;
                }

                break;
            // A wait whose condition already holds stops at once: nothing might end later to trigger it
            case PendingShutdownType.WaitForGamesToEnd:
                // Paused before the check, so that no game starts through matchmaking in between
                _matchmaking.Enabled = false;
                _customGames.Enabled = false;
                StopIfStill(type, NoGameRunning);
                break;
            case PendingShutdownType.WaitForPlayersToLeave:
                StopIfStill(type, NobodyOnline);
                break;
        }
    }

    // Stops the server if the state is still the one the caller saw and its condition still holds. Both are checked
    // under the lock, so that a request made since (None, another kind of shutdown) wins. The condition runs under the
    // lock: it must not take a lock that is held while raising the events this class listens to.
    private void StopIfStill(PendingShutdownType expected, Func<bool> condition)
    {
        lock (_lock)
        {
            if (_pending != expected || !condition())
            {
                return;
            }
            _pending = PendingShutdownType.Now;
        }
        Stop();
    }

    private bool NobodyOnline() => !_sessions.GetOnlinePlayers().Any();

    // A custom game still in its lobby, or one already stopped, does not hold the server up
    private bool NoGameRunning() =>
        !_games.GetGames().Any(g => g.GameStatus is > GameStatus.Assembling and < GameStatus.Stopped);

    // Runs once, after the state became Now, outside the lock: stopping the games raises OnGameUnregistered back into
    // this class. A step that fails does not keep the next ones from running: the state is Now already, so nothing
    // would retry them, and what matters is that the app stops.
    private void Stop()
    {
        log.Info($"Pending shutdown state is now {PendingShutdownType.Now}");
        Step("stop the directory server", _stopDirectoryServer);
        Step("stop the games", _games.StopAllGames);
        Step("notify the players", _sessions.NotifyServerShutdown);
        Step("stop the lobby app", _stopApp);
    }

    private static void Step(string what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            log.Error($"Shutdown: failed to {what}", e);
        }
    }

    // Where OnSessionEnded queues its stop: the thread pool, unless a test holds the work back
    internal Func<Action, Task> RunLater { get; set; } = Task.Run;

    // Raised under the session lock, where stopping the server would send to every connection and stop the app: look
    // here, stop on the thread pool. The queued stop decides again, since the shutdown may have been called off or a
    // player may have logged in by the time it runs.
    private void OnSessionEnded(long accountId)
    {
        // A first look without the lock, so that an ordinary disconnect queues nothing
        if (_pending == PendingShutdownType.WaitForPlayersToLeave && NobodyOnline())
        {
            _ = RunLater(() =>
            {
                try
                {
                    StopIfStill(PendingShutdownType.WaitForPlayersToLeave, NobodyOnline);
                }
                catch (Exception e)
                {
                    log.Error("Failed to shut down after the last player left", e);
                }
            });
        }
    }

    private void OnGameUnregistered()
    {
        StopIfStill(PendingShutdownType.WaitForGamesToEnd, NoGameRunning);
    }
}
