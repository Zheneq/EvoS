namespace Tests.Lib;

/// <summary>
/// The one source of account ids for tests that share the process-wide account store or the global managers.
/// Ids come from a counter, so no two tests get the same one, and each is ten digits long, so one id is never part
/// of another in a log line (<see cref="LogCapture.ErrorsAbout"/> matches by substring).
/// Tests that build their own registries may keep small fixed ids (1, 2, 1001, ...); the counter stays far above
/// them. It starts above <see cref="int.MaxValue"/>, so code that narrows an account id to <c>int</c> shows up.
/// </summary>
public static class TestIds
{
    private static long _last = 3_000_000_000;

    public static long Next() => Interlocked.Increment(ref _last);

    /// <summary>Consecutive ids, in increasing order, for a test that needs several related accounts.</summary>
    public static long[] Next(int count)
    {
        long last = Interlocked.Add(ref _last, count);
        long first = last - count + 1;
        return Enumerable.Range(0, count).Select(i => first + i).ToArray();
    }
}
