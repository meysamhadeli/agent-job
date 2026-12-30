namespace AgentJob.Api.Features.Common;

/// <summary>
/// Request and time allowance of one kind of lookup. A scan enriches every batch it found, so a
/// limit has to hold across all batch steps of one scan instead of starting over for each of them.
/// </summary>
public sealed class LookupBudget(int limit, TimeSpan window, TimeProvider time)
{
    private readonly DateTimeOffset started = time.GetUtcNow();
    private int used;

    /// <summary>How many requests the allowance takes. 0 allows none.</summary>
    public int Limit { get; } = Math.Max(0, limit);

    /// <summary>How long the allowance lasts. <see cref="TimeSpan.Zero"/> disables the time limit.</summary>
    public TimeSpan Window { get; } = window > TimeSpan.Zero ? window : TimeSpan.Zero;

    /// <summary>True once the scan report already carries the "stopped" note for this allowance.</summary>
    public bool Reported { get; set; }

    public int Used => Volatile.Read(ref used);

    public bool OutOfTime => Window > TimeSpan.Zero && time.GetUtcNow() - started >= Window;

    /// <summary>
    /// How long the allowance still runs, so a step can stop the work it already started when the
    /// window closes instead of waiting for the slowest read to finish on its own.
    /// </summary>
    public TimeSpan Remaining
    {
        get
        {
            if (Window <= TimeSpan.Zero) return Timeout.InfiniteTimeSpan;
            var left = Window - (time.GetUtcNow() - started);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    public bool Exhausted => Used >= Limit || OutOfTime;

    /// <summary>
    /// Takes one request from the allowance. Parallel lookups share one budget, so the count is
    /// claimed with a compare-and-exchange instead of a plain increment.
    /// </summary>
    public bool TryUse()
    {
        while (true)
        {
            var current = Volatile.Read(ref used);
            if (current >= Limit || OutOfTime) return false;
            if (Interlocked.CompareExchange(ref used, current + 1, current) == current) return true;
        }
    }
}
