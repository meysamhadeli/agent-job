using System.Collections.Concurrent;
using AgentJob.Api.Features.Crawler;
using Microsoft.Extensions.Options;

namespace AgentJob.Api.Features.Listings;

/// <summary>
/// Keeps the LinkedIn guest requests at the pace one exit address accepts instead of poking the
/// board into HTTP 429. The guest search and the guest posting fragment share one quota per
/// address: measured, about three reads in a row pass, the fourth is refused, a refused read
/// stays refused for roughly 30 s (about a minute after a heavier burst), and the 429 carries no
/// Retry-After and no usable body (a Cloudflare challenge page), so the wait can only be learned.
///
/// The pacer learns it like a congestion window: every few reads that pass make the gap a little
/// shorter, every refusal doubles it and pauses the reads for the new gap. One learner is kept
/// per exit address (the direct connection or one proxy), because each address has its own
/// quota. Reads are handed out one at a time per address, so the pace decides how fast the pages
/// come back instead of how many requests happen to run side by side — parallel readers measured
/// far more 429s and a much longer block than a sequential paced read.
/// </summary>
public sealed class LinkedInPagePacer(TimeProvider time, IOptions<CrawlerOptions>? options = null)
{
    /// <summary>Fastest gap the pacer shrinks to: a shorter one is refused at once.</summary>
    public static readonly TimeSpan MinGap = TimeSpan.FromSeconds(2);

    /// <summary>Slowest gap the pacer grows to: past this the address is blocked beyond a normal window.</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(60);

    /// <summary>Gap the pacer starts from when nothing else is configured.</summary>
    public static readonly TimeSpan DefaultGap = TimeSpan.FromSeconds(6);

    /// <summary>
    /// Shortest pause after a refusal: measured, a refused read stays refused for about 30 s, so a
    /// shorter pause only walks into the same block again and doubles the gap for nothing.
    /// </summary>
    private static readonly TimeSpan MinBlockPause = TimeSpan.FromSeconds(30);

    /// <summary>Reads that pass before the gap is shortened by one step.</summary>
    private const int SuccessesPerStep = 3;

    /// <summary>How much of the gap survives one step down (the slow probe toward the board's limit).</summary>
    private const double StepFactor = 0.85;

    /// <summary>
    /// Step down per passing read while the gap is wider than the configured one: a gap that a
    /// refusal doubled is not a limit the board taught us, it is the tail of a block, and holding
    /// it would keep every read back for minutes.
    /// </summary>
    private const double FastStepFactor = 0.7;

    /// <summary>The learner of one exit address: its own gate, its own slot and its own gap.</summary>
    private sealed class Address
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly Lock State = new();
        public TimeSpan? Learned;
        public DateTimeOffset NextSlot = DateTimeOffset.MinValue;
        public int Successes;
        public int Blocks;
    }

    private readonly ConcurrentDictionary<string, Address> addresses = new(StringComparer.OrdinalIgnoreCase);

    private Address For(string? address) => addresses.GetOrAdd(address ?? "", _ => new Address());

    /// <summary>The gap the direct connection's learner currently uses (see <see cref="GapFor"/>).</summary>
    public TimeSpan Gap => GapFor(null);

    /// <summary>The gap one exit address currently uses between two LinkedIn reads.</summary>
    public TimeSpan GapFor(string? address)
    {
        var slot = For(address);
        lock (slot.State) return slot.Learned ?? ConfiguredGap();
    }

    /// <summary>Refusals in a row on the direct connection without a page that passed.</summary>
    public int ConsecutiveBlocks => BlocksFor(null);

    /// <summary>Refusals in a row on one exit address without a page that passed.</summary>
    public int BlocksFor(string? address)
    {
        var slot = For(address);
        lock (slot.State) return slot.Blocks;
    }

    /// <summary>When the next read on the direct connection may start.</summary>
    public DateTimeOffset NextSlot => NextSlotFor(null);

    /// <summary>When the next read on one exit address may start.</summary>
    public DateTimeOffset NextSlotFor(string? address)
    {
        var slot = For(address);
        lock (slot.State) return slot.NextSlot;
    }

    private TimeSpan ConfiguredGap()
    {
        var configured = options?.Value.LinkedInPageDelayMilliseconds ?? (int)DefaultGap.TotalMilliseconds;
        var gap = TimeSpan.FromMilliseconds(Math.Max(0, configured));
        return gap > MaxGap ? MaxGap : gap;
    }

    /// <summary>The gap the configuration names (the pace the board takes when it is not blocking).</summary>
    public TimeSpan Configured => ConfiguredGap();

    /// <summary>
    /// True when a refusal is still in force on the address: the gap was doubled past the
    /// configured one and no page has come back since. A live batch then leaves its listing pages
    /// to the background polish instead of holding the search up for the pacer's pause.
    /// </summary>
    public bool IsBlocked(string? address = null)
    {
        var slot = For(address);
        lock (slot.State)
        {
            if (slot.Blocks > 0) return true;
            var gap = slot.Learned ?? ConfiguredGap();
            return ConfiguredGap() > TimeSpan.Zero && gap > ConfiguredGap();
        }
    }

    /// <summary>
    /// Starts one address from a gap an earlier run learned instead of the configured one, so a
    /// scan started right after a block does not walk into the same wall again. The restored gap
    /// is capped at twice the configured one: a block lifts after about a minute, so a slow gap
    /// learned during a long penalty must not hold the next run back for its whole length.
    /// </summary>
    public void Restore(TimeSpan gap) => Restore(null, gap);

    /// <summary>Starts one exit address from the gap an earlier run learned for it.</summary>
    public void Restore(string? address, TimeSpan gap)
    {
        var configured = ConfiguredGap();
        // Pacing off stays off, whatever an earlier run wrote down.
        if (gap <= TimeSpan.Zero || configured <= TimeSpan.Zero) return;
        var ceiling = TimeSpan.FromTicks(configured.Ticks * 2);
        if (ceiling > MaxGap) ceiling = MaxGap;
        if (gap < configured) gap = configured;
        if (gap > ceiling) gap = ceiling;
        var slot = For(address);
        lock (slot.State) slot.Learned = gap < MinGap ? MinGap : gap;
    }

    /// <summary>
    /// Waits for this read's turn and returns the lease that must be disposed after the request.
    /// Leases are handed out one at a time per address: while one read is in flight the next one
    /// waits for it, so two reads never reach the board from the same address at the same moment.
    /// </summary>
    public async Task<Lease> AcquireAsync(CancellationToken cancellationToken, string? address = null)
    {
        var slot = For(address);
        await slot.Gate.WaitAsync(cancellationToken);
        try
        {
            DateTimeOffset next;
            lock (slot.State) next = slot.NextSlot;
            var wait = next - time.GetUtcNow();
            if (wait > TimeSpan.Zero) await Task.Delay(wait, cancellationToken);
            return new Lease(this, address ?? "", holdsGate: true);
        }
        catch
        {
            slot.Gate.Release();
            throw;
        }
    }

    /// <summary>A read that came back: after a few of them the gap gets a little shorter.</summary>
    private void RecordSuccess(string address)
    {
        var slot = For(address);
        lock (slot.State)
        {
            slot.Blocks = 0;
            var current = slot.Learned ?? ConfiguredGap();
            // A zero gap means pacing is switched off (tests, or an explicit 0 delay).
            if (current <= TimeSpan.Zero) return;
            var configured = ConfiguredGap();
            var recovering = configured > TimeSpan.Zero && current > configured;
            if (!recovering && ++slot.Successes < SuccessesPerStep) return;
            slot.Successes = 0;
            var next = TimeSpan.FromTicks((long)(current.Ticks * (recovering ? FastStepFactor : StepFactor)));
            slot.Learned = next < MinGap ? MinGap : next;
        }
    }

    /// <summary>
    /// A read the board refused: the gap doubles and the next read waits out the refusal window,
    /// or the Retry-After the board named when it named a longer one.
    /// </summary>
    private void RecordRateLimited(string address, TimeSpan? retryAfter)
    {
        var slot = For(address);
        lock (slot.State)
        {
            slot.Successes = 0;
            slot.Blocks++;
            var current = slot.Learned ?? ConfiguredGap();
            // Pacing off: the refusal is counted but nothing is waited for.
            if (current <= TimeSpan.Zero) return;
            var doubled = TimeSpan.FromTicks(current.Ticks * 2);
            var next = doubled > MaxGap ? MaxGap : doubled;
            slot.Learned = next;
            // The gap only doubles, but the wait honours the refusal window the board measured
            // (~30 s): a shorter pause retries into the same block and doubles the gap again.
            var pause = next < MinBlockPause ? MinBlockPause : next;
            if (retryAfter is { } named && named > pause) pause = named;
            if (pause > MaxGap) pause = MaxGap;
            var until = time.GetUtcNow() + pause;
            if (until > slot.NextSlot) slot.NextSlot = until;
        }
    }

    private void Release(string address, bool holdsGate)
    {
        var slot = For(address);
        try
        {
            var gap = GapFor(address);
            lock (slot.State)
            {
                var jittered = CrawlerOptions.Paced((int)gap.TotalMilliseconds);
                var next = time.GetUtcNow() + TimeSpan.FromMilliseconds(jittered);
                if (next > slot.NextSlot) slot.NextSlot = next;
            }
        }
        finally
        {
            if (holdsGate) slot.Gate.Release();
        }
    }

    /// <summary>One read's turn: report what the board answered before disposing it.</summary>
    public sealed class Lease(LinkedInPagePacer pacer, string address = "", bool holdsGate = false) : IAsyncDisposable
    {
        private bool done;

        /// <summary>The page came back: the pacer may shorten its gap.</summary>
        public void Succeeded()
        {
            done = true;
            pacer.RecordSuccess(address);
        }

        /// <summary>The board refused the read: the pacer doubles the gap and pauses.</summary>
        public void RateLimited(TimeSpan? retryAfter = null)
        {
            done = true;
            pacer.RecordRateLimited(address, retryAfter);
        }

        /// <summary>A failed or unreadable page says nothing about the limit, so it does not move it.</summary>
        public void Failed() => done = true;

        public ValueTask DisposeAsync()
        {
            // A lease nobody reported on is treated as a read the board did not answer.
            if (!done) pacer.RecordRateLimited(address, null);
            pacer.Release(address, holdsGate);
            return ValueTask.CompletedTask;
        }
    }
}
