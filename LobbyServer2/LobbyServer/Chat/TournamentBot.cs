#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.Chat;

/// <summary>
/// The <c>Tournament</c> chat bot: players whisper it commands for the tournament (<see cref="TournamentManager"/>),
/// and it sends each to whoever runs it (<see cref="ITournamentCalls"/>) and whispers back their answer. The organizers
/// keep the teams and decide: the lobby checks only what it must to send a command, and refuses one that fails a
/// check, with every reason, sending nothing. A player has one command with the organizers at a time. An admin's
/// tournament has no organizers: the lobby takes each command itself, and logs it.
/// <para>
/// The commands, the first word of the whisper in any case: <c>register &lt;team name&gt;</c>, <c>add-player</c> and
/// <c>remove-player</c> with up to <see cref="MaxPlayers"/> players each, by handle or user name (to add, the player's
/// friends only), <c>status</c> and <c>withdraw</c>; anything else is answered with the list of commands.
/// </para>
/// </summary>
public sealed class TournamentBot : IChatBot
{
    private static readonly ILog log = LogManager.GetLogger(typeof(TournamentBot));

    private const string BotHandle = "Tournament";

    public const int MaxTeamNameLength = 50;
    public const int MaxPlayers = 10;

    internal const string NoTournamentText = "No tournament is running.";
    internal const string WaitingText = "Still waiting for the organizers to answer your last command.";
    internal const string NotReachedText = "The organizers could not be reached. Try again later.";

    private readonly TournamentManager _tournaments;
    private readonly AccountDao _accounts;
    private readonly LoginDao _logins;
    private readonly ISessionRegistry _sessions;
    private readonly IChatBotPlatform _chat;
    private readonly ITournamentCalls _calls;

    private readonly Lock _lock = new();
    // The players whose command is with the organizers, and when it is answered: done when the player is free
    private readonly Dictionary<long, Task> _waiting = new();

    public TournamentBot(
        TournamentManager tournaments,
        AccountDao accounts,
        LoginDao logins,
        ISessionRegistry sessions,
        IChatBotPlatform chat,
        ITournamentCalls calls)
    {
        _tournaments = tournaments;
        _accounts = accounts;
        _logins = logins;
        _sessions = sessions;
        _chat = chat;
        _calls = calls;
        _chat.RegisterBot(this);
    }

    string IChatBot.Handle => BotHandle;

    // On the player's connection: the checks are made here, and the call goes out on the thread pool
    void IChatBot.OnWhisper(ChatNotification whisper)
    {
        long accountId = whisper.SenderAccountId;
        Tournament? tournament = _tournaments.Get();
        if (tournament is null)
        {
            Whisper(accountId, NoTournamentText);
            return;
        }
        PersistedAccountData? account = _accounts.GetAccount(accountId);
        if (account is null)
        {
            log.Error($"Tournament command from {accountId}, who has no account data");
            return;
        }

        string text = whisper.Text?.Trim() ?? "";
        string command = text.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        string rest = text[command.Length..].Trim();
        List<string> refusals = [];
        TournamentCommand? taken = command.ToLowerInvariant() switch
        {
            "register" => Register(rest, refusals),
            "add-player" => Players(TournamentCommandKind.AddPlayers, account, rest, refusals),
            "remove-player" => Players(TournamentCommandKind.RemovePlayers, account, rest, refusals),
            "status" => new TournamentCommand(TournamentCommandKind.Status),
            "withdraw" => new TournamentCommand(TournamentCommandKind.Withdraw),
            _ => null,
        };
        if (refusals.Count > 0)
        {
            Whisper(accountId, string.Join("\n", refusals));
        }
        else if (taken is null)
        {
            Whisper(accountId, HelpText(tournament));
        }
        else
        {
            Send(tournament, new TournamentPlayer(accountId, account.Handle), taken);
        }
    }

    /// <summary>When every command now with the organizers is answered, and its player told.</summary>
    internal Task WhenAnswered()
    {
        lock (_lock)
        {
            return Task.WhenAll(_waiting.Values.ToList());
        }
    }

    private static TournamentCommand? Register(string teamName, List<string> refusals)
    {
        if (teamName.Length == 0)
        {
            refusals.Add("Name your team: register <team name>");
        }
        else if (teamName.Length > MaxTeamNameLength)
        {
            refusals.Add($"A team name is {MaxTeamNameLength} characters at most.");
        }
        return refusals.Count == 0
            ? new TournamentCommand(TournamentCommandKind.Register, TeamName: teamName)
            : null;
    }

    // To add, each a friend of the player's; to remove, anyone. Each once, however many times or ways it is named.
    private TournamentCommand? Players(
        TournamentCommandKind kind,
        PersistedAccountData account,
        string names,
        List<string> refusals)
    {
        bool adding = kind == TournamentCommandKind.AddPlayers;
        List<string> given = names
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (given.Count == 0)
        {
            refusals.Add($"Name the players: {(adding ? "add-player" : "remove-player")} <player> ...");
            return null;
        }
        if (given.Count > MaxPlayers)
        {
            refusals.Add($"{MaxPlayers} players at most.");
            return null;
        }

        List<TournamentPlayer> players = [];
        foreach (string name in given)
        {
            PersistedAccountData? player = Find(name);
            if (player is null)
            {
                refusals.Add($"No player {name}.");
            }
            else if (adding && !IsFriend(account, player.AccountId))
            {
                refusals.Add($"{player.Handle} is not on your friend list.");
            }
            else if (players.All(taken => taken.AccountId != player.AccountId))
            {
                players.Add(new TournamentPlayer(player.AccountId, player.Handle));
            }
        }
        return refusals.Count == 0
            ? new TournamentCommand(kind, Players: players)
            : null;
    }

    // By handle or username, as the service API finds a player
    private PersistedAccountData? Find(string name)
    {
        long? accountId = _logins.Find(LobbyServerUtils.ExtractUsername(name).ToLower())?.AccountId;
        return accountId is { } id ? _accounts.GetAccount(id) : null;
    }

    // An accepted friend, not blocked: not a friend request, nor anyone the friends list shows only because they are
    // online (AllOnlineAreFriends, a vanilla client)
    private static bool IsFriend(PersistedAccountData account, long otherAccountId)
    {
        return account.SocialComponent?.FriendInfo.ContainsKey(otherAccountId) == true
               && !account.SocialComponent.IsBlocked(otherAccountId);
    }

    private void Send(Tournament tournament, TournamentPlayer player, TournamentCommand command)
    {
        TaskCompletionSource answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool free;
        lock (_lock)
        {
            free = _waiting.TryAdd(player.AccountId, answered.Task);
        }
        if (!free)
        {
            Whisper(player.AccountId, WaitingText);
            return;
        }
        // Off the player's connection: the organizers may take seconds to answer
        _ = Task.Run(() => CallAsync(tournament, player, command, answered));
    }

    // Never throws
    private async Task CallAsync(
        Tournament tournament,
        TournamentPlayer player,
        TournamentCommand command,
        TaskCompletionSource answered)
    {
        string answer;
        try
        {
            TournamentCallResult result;
            if (tournament.Owner is null)
            {
                log.Info($"Tournament {tournament.Id} '{tournament.Name}', an admin's: {player.Handle} "
                         + $"({player.AccountId}): {command}: taken by the lobby");
                result = new TournamentCallResult(TournamentCallOutcome.Done, null);
            }
            else
            {
                result = await _calls.CallAsync(tournament, player, command);
            }
            answer = AnswerText(tournament, command, result);
        }
        catch (Exception e)
        {
            log.Error($"Tournament {tournament.Id}: {player.Handle} ({player.AccountId}): {command} failed", e);
            answer = NotReachedText;
        }

        // Free before told, so that the player's next command is not refused as waiting
        lock (_lock)
        {
            _waiting.Remove(player.AccountId);
        }
        Whisper(player.AccountId, answer);
        answered.SetResult();
    }

    private static string AnswerText(Tournament tournament, TournamentCommand command, TournamentCallResult result)
    {
        return result.Outcome switch
        {
            TournamentCallOutcome.NotReached => NotReachedText,
            _ when result.Message is { } message => message,
            TournamentCallOutcome.Done => command.Kind switch
            {
                TournamentCommandKind.Register => $"{command.TeamName} are registered for {tournament.Name}.",
                TournamentCommandKind.AddPlayers => "Added.",
                TournamentCommandKind.RemovePlayers => "Removed.",
                TournamentCommandKind.Status => "The organizers have nothing to tell you.",
                TournamentCommandKind.Withdraw => $"You have withdrawn from {tournament.Name}.",
                _ => throw new ArgumentOutOfRangeException(nameof(command), command.Kind, null),
            },
            // A refusal with no reason, which no call answers
            _ => NotReachedText,
        };
    }

    internal static string HelpText(Tournament tournament) =>
        $"{tournament.Name}. Whisper me:\n"
        + "  register <team name>: register a team, with you as its captain\n"
        + $"  add-player <player> ...: add friends to your team, up to {MaxPlayers} at once\n"
        + $"  remove-player <player> ...: take players off your team, up to {MaxPlayers} at once\n"
        + "  status: what the organizers have to tell you\n"
        + "  withdraw: leave the tournament";

    // An offline player is not whispered to, which would only log an error
    private void Whisper(long accountId, string text)
    {
        if (_sessions.GetClientConnection(accountId) is not null)
        {
            _chat.SendSystemWhisper(BotHandle, accountId, text);
        }
    }
}
