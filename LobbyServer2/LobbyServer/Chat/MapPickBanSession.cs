#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using EvoS.Framework.DataAccess.Daos;

namespace CentralServer.LobbyServer.Chat;

/// <summary>A map of a pick/ban session's pool: its name in the game and the name players see.</summary>
public sealed record MapOption(string Name, string DisplayName);

public enum MapPickBanAction
{
    Ban,
    Pick,
}

public enum MapPickBanState
{
    InProgress,
    Completed,
    Aborted,
}

/// <summary>
/// A ban or a pick of a session: by its captain, or for them at random once their time for it was up.
/// </summary>
public sealed record MapPickBanChoice(
    MapPickBanAction Action,
    long CaptainAccountId,
    MapOption Map,
    bool Random,
    DateTime At);

/// <summary>A map pick/ban session as it was when it was read.</summary>
/// <param name="StepTime">How long a captain has for each ban or pick</param>
/// <param name="StartedByAccountId">The admin who started it; null for a service's</param>
/// <param name="Owner">The service token it was started with; null for an admin's</param>
/// <param name="Choices">The bans and picks made so far, in order</param>
/// <param name="TotalSteps">How many bans and picks it has: six</param>
/// <param name="CurrentCaptainAccountId">Who bans or picks now; null once it is finished</param>
/// <param name="StepDeadline">When the current ban or pick is made at random; null once it is finished</param>
/// <param name="Result">The maps of the match once it is completed, in order: the picks, then the map left; empty
/// before and if it was aborted</param>
public sealed record MapPickBanStatus(
    Guid Id,
    long CaptainAAccountId,
    long CaptainBAccountId,
    int PickCount,
    IReadOnlyList<MapOption> Pool,
    TimeSpan StepTime,
    long? StartedByAccountId,
    ServiceTokenOwner? Owner,
    DateTime StartedAt,
    MapPickBanState State,
    IReadOnlyList<MapPickBanChoice> Choices,
    int TotalSteps,
    long? CurrentCaptainAccountId,
    MapPickBanAction? CurrentAction,
    DateTime? StepDeadline,
    IReadOnlyList<MapOption> Result,
    DateTime? FinishedAt);

/// <summary>
/// One map pick/ban session: its two captains take turns banning and picking maps of a pool of seven, six times in
/// all, until as many maps are left or picked as the match needs (<see cref="BuildSteps"/>). It holds what was chosen
/// so far and makes the texts the <c>Maps</c> bot sends. Not thread-safe: <see cref="MapPickBanManager"/> uses it
/// under its lock, and does the whispering.
/// </summary>
internal sealed class MapPickBanSession
{
    private sealed record Step(int CaptainIndex, MapPickBanAction Action);

    private readonly long[] _captains;
    private readonly string[] _handles;
    private readonly List<Step> _steps;
    private readonly List<MapOption> _remaining;
    private readonly List<MapPickBanChoice> _choices = [];

    public MapPickBanSession(
        long captainA,
        string handleA,
        long captainB,
        string handleB,
        int pickCount,
        IReadOnlyList<MapOption> pool,
        TimeSpan stepTime,
        long? startedByAccountId,
        ServiceTokenOwner? owner,
        DateTime now)
    {
        _captains = [captainA, captainB];
        _handles = [handleA, handleB];
        _steps = BuildSteps(pickCount);
        _remaining = pool.ToList();
        PickCount = pickCount;
        Pool = pool.ToList();
        StepTime = stepTime;
        StartedByAccountId = startedByAccountId;
        Owner = owner;
        StartedAt = now;
        StepDeadline = now + stepTime;
    }

    public Guid Id { get; } = Guid.NewGuid();
    public int PickCount { get; }
    public IReadOnlyList<MapOption> Pool { get; }
    public TimeSpan StepTime { get; }
    public long? StartedByAccountId { get; }
    public ServiceTokenOwner? Owner { get; }
    public DateTime StartedAt { get; }
    public MapPickBanState State { get; private set; } = MapPickBanState.InProgress;
    public DateTime? FinishedAt { get; private set; }

    /// <summary>When the current ban or pick is made at random; null once the session is finished.</summary>
    public DateTime? StepDeadline { get; private set; }

    public IReadOnlyList<long> Captains => _captains;
    public IReadOnlyList<MapOption> Remaining => _remaining;

    private Step? CurrentStep => State == MapPickBanState.InProgress ? _steps[_choices.Count] : null;

    /// <summary>Who bans or picks now; null once the session is finished.</summary>
    public long? CurrentCaptain => CurrentStep is { } step ? _captains[step.CaptainIndex] : null;

    public MapPickBanAction? CurrentAction => CurrentStep?.Action;

    public MapPickBanChoice LastChoice => _choices[^1];

    public string Handle(long captain) => _handles[Array.IndexOf(_captains, captain)];

    /// <summary>
    /// The current captain bans or picks the map, of the ones left; at random if their time was up. Completes the
    /// session after the last one, and otherwise gives the next one <see cref="StepTime"/> from now.
    /// </summary>
    public void Choose(MapOption map, bool random, DateTime now)
    {
        Step step = CurrentStep ?? throw new InvalidOperationException($"Map pick/ban session {Id} is {State}");
        if (!_remaining.Remove(map))
        {
            throw new ArgumentException($"{map.Name} is not left in map pick/ban session {Id}", nameof(map));
        }
        _choices.Add(new MapPickBanChoice(step.Action, _captains[step.CaptainIndex], map, random, now));
        if (_choices.Count == _steps.Count)
        {
            Finish(MapPickBanState.Completed, now);
        }
        else
        {
            StepDeadline = now + StepTime;
        }
    }

    public void Abort(DateTime now)
    {
        Finish(MapPickBanState.Aborted, now);
    }

    private void Finish(MapPickBanState state, DateTime now)
    {
        State = state;
        FinishedAt = now;
        StepDeadline = null;
    }

    /// <summary>
    /// The maps of the match, in order: the picks, then the map left. Only once the session is completed.
    /// </summary>
    public List<MapOption> Result()
    {
        if (State != MapPickBanState.Completed)
        {
            return [];
        }
        List<MapOption> result = _choices.Where(c => c.Action == MapPickBanAction.Pick).Select(c => c.Map).ToList();
        result.AddRange(_remaining);
        return result;
    }

    public MapPickBanStatus ToStatus()
    {
        return new MapPickBanStatus(
            Id,
            _captains[0],
            _captains[1],
            PickCount,
            Pool,
            StepTime,
            StartedByAccountId,
            Owner,
            StartedAt,
            State,
            _choices.ToList(),
            _steps.Count,
            CurrentCaptain,
            CurrentAction,
            StepDeadline,
            Result(),
            FinishedAt);
    }

    /// <summary>
    /// The map of the ones left that a captain's reply names: by its number in the list they were shown, the name they
    /// see or its name in the game, in any case. Null, with what to tell them, if it names none.
    /// </summary>
    public MapOption? Parse(string? text, out string? error)
    {
        error = null;
        text = text?.Trim() ?? "";

        if (int.TryParse(text, out int n))
        {
            if (n >= 1 && n <= _remaining.Count)
            {
                return _remaining[n - 1];
            }
            error = $"Number must be between 1 and {_remaining.Count}.";
            return null;
        }

        MapOption? match = _remaining.FirstOrDefault(m =>
                               string.Equals(m.DisplayName, text, StringComparison.OrdinalIgnoreCase))
                           ?? _remaining.FirstOrDefault(m =>
                               string.Equals(m.Name, text, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            error = "No map found. Use a number or the exact map name.";
        }
        return match;
    }

    /// <summary>What the current captain is asked, with the time they have left for it.</summary>
    public string PromptText(TimeSpan timeLeft)
    {
        string verb = Verb(CurrentAction!.Value);
        var sb = new StringBuilder();
        sb.Append($"{verb} a map:\n");
        for (int i = 0; i < _remaining.Count; i++)
        {
            sb.Append($"  {i + 1}. {_remaining[i].DisplayName}\n");
        }
        sb.Append($"(Reply with a number or map name within {Describe(timeLeft)}, "
                  + $"or a map is {Past(CurrentAction!.Value)} at random)");
        return sb.ToString();
    }

    public string StartText()
    {
        string count = PickCount == 1 ? "1 map" : $"{PickCount} maps";
        return $"{_handles[0]} and {_handles[1]} are picking {count} for this match";
    }

    /// <summary>What everyone is told of a ban or a pick, once it is made.</summary>
    public static string ChoiceText(MapPickBanChoice choice, string handle)
    {
        return choice.Random
            ? $"{handle} did not answer in time: {choice.Map.DisplayName} is {Past(choice.Action)} at random"
            : $"{handle} {Verb(choice.Action).ToLowerInvariant()}s {choice.Map.DisplayName}";
    }

    public string ResultText()
    {
        var sb = new StringBuilder();
        sb.Append("Map pick/ban complete! Result:\n");
        int index = 1;
        foreach (MapPickBanChoice pick in _choices.Where(c => c.Action == MapPickBanAction.Pick))
        {
            string random = pick.Random ? " at random" : "";
            sb.Append($"  {index++}. {pick.Map.DisplayName} (picked by {Handle(pick.CaptainAccountId)}{random})\n");
        }
        foreach (MapOption map in _remaining)
        {
            sb.Append($"  {index++}. {map.DisplayName} (final map)\n");
        }
        return sb.ToString().TrimEnd();
    }

    public string AbortText()
    {
        return $"The map pick/ban of {_handles[0]} and {_handles[1]} was aborted";
    }

    public string TurnText()
    {
        long captain = CurrentCaptain!.Value;
        return $"It is {Handle(captain)}'s turn to {Verb(CurrentAction!.Value).ToLowerInvariant()} a map";
    }

    public string ResultLog()
    {
        return string.Join(", ", Result().Select(m => m.DisplayName));
    }

    // Steps alternate between the captains, A first
    private static List<Step> BuildSteps(int pickCount) => pickCount switch
    {
        1 => [Ban(0), Ban(1), Ban(0), Ban(1), Ban(0), Ban(1)],
        3 => [Ban(0), Ban(1), Pick(0), Pick(1), Ban(0), Ban(1)],
        5 => [Ban(0), Ban(1), Pick(0), Pick(1), Pick(0), Pick(1)],
        _ => throw new ArgumentOutOfRangeException(nameof(pickCount))
    };

    private static Step Ban(int captainIndex) => new(captainIndex, MapPickBanAction.Ban);
    private static Step Pick(int captainIndex) => new(captainIndex, MapPickBanAction.Pick);

    private static string Verb(MapPickBanAction action) => action == MapPickBanAction.Ban ? "Ban" : "Pick";
    private static string Past(MapPickBanAction action) => action == MapPickBanAction.Ban ? "banned" : "picked";

    // In whole minutes if it is, otherwise in seconds, rounded up
    private static string Describe(TimeSpan time)
    {
        int seconds = Math.Max(1, (int)Math.Ceiling(time.TotalSeconds));
        if (seconds % 60 == 0)
        {
            int minutes = seconds / 60;
            return minutes == 1 ? "1 minute" : $"{minutes} minutes";
        }
        return seconds == 1 ? "1 second" : $"{seconds} seconds";
    }
}
