#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CentralServer.LobbyServer.Session;
using EvoS.Framework;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using log4net;

namespace CentralServer.LobbyServer.Chat;

/// <summary>Why an operation on a confirmation prompt did nothing.</summary>
public enum ConfirmationPromptError
{
    None,
    InvalidRequest, // no text, a text too long, or a lifetime out of range
    UnknownPlayer,  // no such account
    NotFound,       // no such prompt, or it finished more than FinishedLifetime ago
    NotPending,     // the prompt was answered, cancelled or expired already
    TooManyPendingForPlayer, // the service token has as many prompts pending for the player as it may
    TooManyPending,          // the service token has as many prompts pending as it may, for all players
}

/// <summary>What an operation on a confirmation prompt did: the prompt after it, or why it did nothing.</summary>
public sealed record ConfirmationPromptResult(
    ConfirmationPromptDao.ConfirmationPrompt? Prompt,
    ConfirmationPromptError Error,
    string? Message)
{
    public bool Succeeded => Error == ConfirmationPromptError.None;

    internal static ConfirmationPromptResult Of(ConfirmationPromptDao.ConfirmationPrompt prompt) =>
        new(prompt, ConfirmationPromptError.None, null);

    internal static ConfirmationPromptResult Fail(ConfirmationPromptError error, string message) =>
        new(null, error, message);
}

/// <summary>
/// Confirmation prompts: yes/no questions an admin or a service puts to a player, which the <c>Confirm</c> chat bot
/// whispers to them. A service's prompt is its token's (<see cref="ConfirmationPromptDao.ConfirmationPrompt.Owner"/>).
/// A player is shown one prompt at a time, their oldest pending one: when it is created if they are online, and
/// again at each login until it is finished. They answer by whispering back yes or no (or 1 or 0), which confirms or
/// declines it. A prompt that is cancelled or expires is finished too, and the player is told if it was the one shown.
/// Their next prompt is shown <see cref="NextDelay"/> after that. The prompts are stored, so a pending one lasts
/// across restarts; which one each player is shown is kept in memory. A finished prompt is kept for
/// <see cref="ConfirmationPromptDao.FinishedLifetime"/>. It tells of each finished prompt (<see cref="PromptFinished"/>)
/// for the service API's webhooks. A service token may have only so many prompts pending, for each player and in all
/// (<see cref="ServiceMaxPendingPerPlayer"/>, <see cref="ServiceMaxPending"/>), so that one that runs away cannot pile
/// them up; an admin's are not counted.
/// </summary>
public sealed class ConfirmationPromptManager : IChatBot
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ConfirmationPromptManager));

    private const string BotHandle = "Confirm";

    /// <summary>How long a prompt lasts unless its creator says otherwise.</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromDays(1);
    public static readonly TimeSpan MinLifetime = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(7);
    public const int MaxTextLength = 500;
    /// <summary>
    /// The configuration's <c>ConfirmationPromptServiceMaxPendingPerPlayer</c> unless it sets another.
    /// </summary>
    public const int DefaultServiceMaxPendingPerPlayer = 3;
    /// <summary>The configuration's <c>ConfirmationPromptServiceMaxPending</c> unless it sets another.</summary>
    public const int DefaultServiceMaxPending = 1000;

    private readonly ConfirmationPromptDao _prompts;
    private readonly AccountDao _accounts;
    private readonly ISessionRegistry _sessions;
    private readonly IChatBotPlatform _chat;
    private readonly TimeProvider _time;

    // Every change to a prompt, its creation included, is made under it, along with what it does to the player, so
    // that an answer, a cancellation and an expiry cannot cross, nor two creations both pass a cap. Prompts change only
    // on an admin's or a service's request, a player's whisper, a login or the expiry, so one lock does.
    private readonly Lock _lock = new();
    // The prompt each player is shown, which their whispers to the bot answer. Kept when they log out, until it is
    // finished or they log in again.
    private readonly Dictionary<long, Guid> _shown = new();
    // The players whose prompt finished less than NextDelay ago, and when their next one may be shown
    private readonly Dictionary<long, DateTime> _waiting = new();

    /// <param name="nextDelay"><c>ConfirmationPromptNextDelay</c>, unless a test gives its own</param>
    /// <param name="serviceMaxPendingPerPlayer"><c>ConfirmationPromptServiceMaxPendingPerPlayer</c>, unless a test
    /// gives its own</param>
    /// <param name="serviceMaxPending"><c>ConfirmationPromptServiceMaxPending</c>, unless a test gives its own</param>
    public ConfirmationPromptManager(
        ConfirmationPromptDao prompts,
        AccountDao accounts,
        ISessionRegistry sessions,
        IChatBotPlatform chat,
        TimeProvider time,
        TimeSpan? nextDelay = null,
        int? serviceMaxPendingPerPlayer = null,
        int? serviceMaxPending = null)
    {
        _prompts = prompts;
        _accounts = accounts;
        _sessions = sessions;
        _chat = chat;
        _time = time;
        NextDelay = nextDelay ?? LobbyConfiguration.GetConfirmationPromptNextDelay();
        ServiceMaxPendingPerPlayer =
            serviceMaxPendingPerPlayer ?? LobbyConfiguration.GetConfirmationPromptServiceMaxPendingPerPlayer();
        ServiceMaxPending = serviceMaxPending ?? LobbyConfiguration.GetConfirmationPromptServiceMaxPending();
        // Once the client has logged in, so that it gets the whisper
        _sessions.OnSessionReady += OnSessionReady;
        _chat.RegisterBot(this);
    }

    /// <summary>
    /// How long after a player's prompt finished their next one is shown: whoever learns the answer has that long to
    /// cancel the prompts it made moot.
    /// </summary>
    public TimeSpan NextDelay { get; }

    /// <summary>How many prompts a service token may have pending for one player.</summary>
    public int ServiceMaxPendingPerPlayer { get; }

    /// <summary>How many prompts a service token may have pending, for all players.</summary>
    public int ServiceMaxPending { get; }

    /// <summary>
    /// A prompt was finished, whichever way: confirmed, declined, cancelled or expired. The argument is the prompt as it
    /// finished. Raised once the manager's lock is released, so that a handler may call out.
    /// </summary>
    public event Action<ConfirmationPromptDao.ConfirmationPrompt> PromptFinished = delegate { };

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// The pending prompts and the ones finished in the last <see cref="ConfirmationPromptDao.FinishedLifetime"/>,
    /// newest first.
    /// </summary>
    /// <param name="ownerId">Only the ones of the service token with that id; null for every prompt</param>
    public IReadOnlyList<ConfirmationPromptDao.ConfirmationPrompt> GetPrompts(string? ownerId = null)
    {
        return _prompts.FindRecent(UtcNow - ConfirmationPromptDao.FinishedLifetime, ownerId);
    }

    /// <summary>
    /// The prompt; null if there is none, or it finished more than <see cref="ConfirmationPromptDao.FinishedLifetime"/>
    /// ago.
    /// </summary>
    public ConfirmationPromptDao.ConfirmationPrompt? GetPrompt(Guid id)
    {
        ConfirmationPromptDao.ConfirmationPrompt? prompt = _prompts.Find(id);
        return prompt is null || IsGone(prompt, UtcNow) ? null : prompt;
    }

    /// <summary>
    /// Creates a prompt for the player, who is shown it at once if they are online and have no other prompt to answer.
    /// </summary>
    /// <param name="lifetime">How long it lasts, from <see cref="MinLifetime"/> to <see cref="MaxLifetime"/>; null for
    /// <see cref="DefaultLifetime"/>.</param>
    public ConfirmationPromptResult Create(long accountId, string? text, TimeSpan? lifetime, long adminAccountId)
    {
        return Create(accountId, text, lifetime, adminAccountId, null);
    }

    /// <summary>
    /// <see cref="Create(long, string?, TimeSpan?, long)"/> for a service: the prompt is the token's
    /// (<see cref="ConfirmationPromptDao.ConfirmationPrompt.Owner"/>). Refused if the token has
    /// <see cref="ServiceMaxPendingPerPlayer"/> prompts pending for the player already, or
    /// <see cref="ServiceMaxPending"/> in all.
    /// </summary>
    public ConfirmationPromptResult Create(
        long accountId,
        string? text,
        TimeSpan? lifetime,
        ConfirmationPromptDao.PromptOwner owner)
    {
        return Create(accountId, text, lifetime, null, owner);
    }

    // By an admin or a service, one of them
    private ConfirmationPromptResult Create(
        long accountId,
        string? text,
        TimeSpan? lifetime,
        long? adminAccountId,
        ConfirmationPromptDao.PromptOwner? owner)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return Invalid("A prompt needs a text");
        }
        if (text.Length > MaxTextLength)
        {
            return Invalid($"A prompt's text is {MaxTextLength} characters at most");
        }
        TimeSpan life = lifetime ?? DefaultLifetime;
        if (life < MinLifetime || life > MaxLifetime)
        {
            return Invalid("A prompt lasts from 1 minute to 7 days");
        }
        if (_accounts.GetAccount(accountId) is null)
        {
            return ConfirmationPromptResult.Fail(ConfirmationPromptError.UnknownPlayer, $"No player {accountId}");
        }

        DateTime now = UtcNow;
        ConfirmationPromptDao.ConfirmationPrompt prompt = new()
        {
            Id = Guid.NewGuid(),
            AccountId = accountId,
            Text = text,
            State = ConfirmationPromptState.Pending,
            CreatedAt = now,
            CreatedByAccountId = adminAccountId,
            Owner = owner,
            ExpiresAt = now + life,
        };
        // Counted and inserted under the lock, so that two requests at once cannot both pass a cap
        lock (_lock)
        {
            if (owner is not null && RefuseOverCap(accountId, owner) is { } refused)
            {
                return refused;
            }
            _prompts.Insert(prompt);
            string creator = owner is null ? $"{adminAccountId}" : $"service token {owner.Id} '{owner.Name}'";
            log.Info($"Confirmation prompt {prompt.Id} for {Who(accountId)} created by {creator}, "
                     + $"expires at {prompt.ExpiresAt:u}");

            ShowNext(accountId, now);
        }
        return ConfirmationPromptResult.Of(prompt);
    }

    // Under the lock. The refusal of one more prompt of the token's for the player; null if it may have one.
    private ConfirmationPromptResult? RefuseOverCap(long accountId, ConfirmationPromptDao.PromptOwner owner)
    {
        if (_prompts.FindPending(accountId).Count(p => p.Owner?.Id == owner.Id) >= ServiceMaxPendingPerPlayer)
        {
            return ConfirmationPromptResult.Fail(
                ConfirmationPromptError.TooManyPendingForPlayer,
                $"The token has {ServiceMaxPendingPerPlayer} prompts pending for player {accountId} already, "
                + "the most it may");
        }
        if (_prompts.CountPending(owner.Id) >= ServiceMaxPending)
        {
            return ConfirmationPromptResult.Fail(
                ConfirmationPromptError.TooManyPending,
                $"The token has {ServiceMaxPending} prompts pending already, the most it may");
        }
        return null;
    }

    /// <summary>Cancels a pending prompt. The player is told if it was the one shown.</summary>
    public ConfirmationPromptResult Cancel(Guid id)
    {
        DateTime now = UtcNow;
        List<ConfirmationPromptDao.ConfirmationPrompt> finished = [];
        ConfirmationPromptResult result;
        lock (_lock)
        {
            result = Cancel(id, now, finished);
        }
        RaisePromptFinished(finished);
        return result;
    }

    /// <summary>
    /// Expires the pending prompts whose time is up, and shows the players whose wait after their last prompt is over
    /// their next one. <see cref="ConfirmationPromptService"/> calls it every few seconds.
    /// </summary>
    public void ProcessDue()
    {
        DateTime now = UtcNow;
        List<ConfirmationPromptDao.ConfirmationPrompt> finished = [];
        lock (_lock)
        {
            foreach (ConfirmationPromptDao.ConfirmationPrompt prompt in _prompts.FindExpired(now))
            {
                Finish(prompt, ConfirmationPromptState.Expired, now, "This request has expired.", finished);
            }

            List<long> waited = _waiting.Where(w => w.Value <= now).Select(w => w.Key).ToList();
            foreach (long accountId in waited)
            {
                _waiting.Remove(accountId);
                ShowNext(accountId, now);
            }
        }
        RaisePromptFinished(finished);
    }

    // Under the lock
    private ConfirmationPromptResult Cancel(
        Guid id,
        DateTime now,
        List<ConfirmationPromptDao.ConfirmationPrompt> finished)
    {
        ConfirmationPromptDao.ConfirmationPrompt? prompt = _prompts.Find(id);
        if (prompt is null || IsGone(prompt, now))
        {
            return ConfirmationPromptResult.Fail(ConfirmationPromptError.NotFound, $"No prompt {id}");
        }
        if (prompt.State != ConfirmationPromptState.Pending)
        {
            return ConfirmationPromptResult.Fail(
                ConfirmationPromptError.NotPending,
                $"The prompt is {prompt.State.ToString().ToLowerInvariant()} already");
        }

        return Finish(prompt, ConfirmationPromptState.Cancelled, now, "The request was cancelled.", finished)
            ? ConfirmationPromptResult.Of(prompt)
            : ConfirmationPromptResult.Fail(
                ConfirmationPromptError.NotPending, "The prompt is not pending any more");
    }

    // A new session: the prompt shown to the player's last one is shown to it, unless they are waiting for their next
    private void OnSessionReady(IClientConnection conn)
    {
        lock (_lock)
        {
            _shown.Remove(conn.AccountId);
            ShowNext(conn.AccountId, UtcNow);
        }
    }

    string IChatBot.Handle => BotHandle;

    // A whisper to the bot, on the player's connection: the answer to the prompt they are shown, if any
    void IChatBot.OnWhisper(ChatNotification notification)
    {
        DateTime now = UtcNow;
        List<ConfirmationPromptDao.ConfirmationPrompt> finished = [];
        lock (_lock)
        {
            Answer(notification, now, finished);
        }
        RaisePromptFinished(finished);
    }

    // Under the lock
    private void Answer(
        ChatNotification notification,
        DateTime now,
        List<ConfirmationPromptDao.ConfirmationPrompt> finished)
    {
        long accountId = notification.SenderAccountId;
        if (!_shown.TryGetValue(accountId, out Guid id))
        {
            return;
        }
        ConfirmationPromptDao.ConfirmationPrompt? prompt = _prompts.Find(id);
        if (prompt is null || prompt.State != ConfirmationPromptState.Pending)
        {
            // Finished by something else than this manager
            Release(accountId, null, now);
            return;
        }
        // Before the next ProcessDue
        if (prompt.ExpiresAt <= now)
        {
            Finish(prompt, ConfirmationPromptState.Expired, now, "This request has expired.", finished);
            return;
        }

        bool? confirmed = ParseAnswer(notification.Text);
        if (confirmed is null)
        {
            _chat.SendSystemWhisper(BotHandle, accountId,
                $"Sorry, I didn't understand \"{notification.Text?.Trim()}\".\n\n{PromptText(prompt)}");
            return;
        }
        Finish(
            prompt,
            confirmed.Value ? ConfirmationPromptState.Confirmed : ConfirmationPromptState.Declined,
            now,
            confirmed.Value ? "Confirmed." : "Declined.",
            finished);
    }

    // Under the lock. Finishes a pending prompt, and if it was the one shown, tells the player, if they are online, and
    // has them wait for their next. Changes the prompt given to the finished one, and adds it to the finished, for
    // RaisePromptFinished once the lock is released. False if it was not pending any more, which only a change from
    // outside this manager makes it.
    private bool Finish(
        ConfirmationPromptDao.ConfirmationPrompt prompt,
        ConfirmationPromptState state,
        DateTime now,
        string tell,
        List<ConfirmationPromptDao.ConfirmationPrompt> finished)
    {
        if (!_prompts.Finish(prompt.Id, state, now))
        {
            log.Warn($"Confirmation prompt {prompt.Id} was not pending any more when it was to be {state}");
            return false;
        }
        prompt.State = state;
        prompt.FinishedAt = now;
        finished.Add(prompt);
        log.Info($"Confirmation prompt {prompt.Id} for {Who(prompt.AccountId)} {state.ToString().ToLowerInvariant()}");

        if (_shown.TryGetValue(prompt.AccountId, out Guid shown) && shown == prompt.Id)
        {
            Release(prompt.AccountId, tell, now);
        }
        return true;
    }

    // Outside the lock; a handler's failure is logged and stops nothing
    private void RaisePromptFinished(List<ConfirmationPromptDao.ConfirmationPrompt> finished)
    {
        foreach (ConfirmationPromptDao.ConfirmationPrompt prompt in finished)
        {
            PromptFinished.InvokeEach(prompt, $"Error in a handler of the end of confirmation prompt {prompt.Id}");
        }
    }

    // Under the lock. The player's prompt is not shown any more: tells them so, if they are online, and has them wait
    // for their next.
    private void Release(long accountId, string? tell, DateTime now)
    {
        _shown.Remove(accountId);
        if (tell is not null && _sessions.GetClientConnection(accountId) is not null)
        {
            _chat.SendSystemWhisper(BotHandle, accountId, tell);
        }
        _waiting[accountId] = now + NextDelay;
    }

    // Under the lock. Shows the player their oldest pending prompt, if they are online, are shown none and are not
    // waiting for their next.
    private void ShowNext(long accountId, DateTime now)
    {
        if (_shown.ContainsKey(accountId)
            || _waiting.ContainsKey(accountId)
            || _sessions.GetClientConnection(accountId) is null)
        {
            return;
        }
        // One whose time is up is left to ProcessDue to expire
        ConfirmationPromptDao.ConfirmationPrompt? next = _prompts.FindPending(accountId)
            .FirstOrDefault(p => p.ExpiresAt > now);
        if (next is null)
        {
            return;
        }

        _shown[accountId] = next.Id;
        _chat.SendSystemWhisper(BotHandle, accountId, PromptText(next));
        log.Info($"Confirmation prompt {next.Id} shown to {Who(accountId)}");
    }

    // Finished long enough ago to be deleted, which Mongo does within a minute and the in-memory DAO never does
    private static bool IsGone(ConfirmationPromptDao.ConfirmationPrompt prompt, DateTime now)
    {
        return prompt.FinishedAt < now - ConfirmationPromptDao.FinishedLifetime;
    }

    private static bool? ParseAnswer(string? text)
    {
        return text?.Trim().ToLowerInvariant() switch
        {
            "yes" or "1" => true,
            "no" or "0" => false,
            _ => null,
        };
    }

    private static string PromptText(ConfirmationPromptDao.ConfirmationPrompt prompt)
    {
        return prompt.Text + "\n\n(Reply \"yes\" or \"1\" to confirm, \"no\" or \"0\" to decline)";
    }

    private string Who(long accountId)
    {
        return $"{_accounts.GetAccount(accountId)?.Handle ?? "UNKNOWN"} ({accountId})";
    }

    private static ConfirmationPromptResult Invalid(string message)
    {
        return ConfirmationPromptResult.Fail(ConfirmationPromptError.InvalidRequest, message);
    }
}
