using AgentJob.Api.Features.Crawler;
using AgentJob.Api.Features.Listings;
using Microsoft.Extensions.Options;

namespace AgentJob.Tests;

public class LinkedInPagePacerTests
{
    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static LinkedInPagePacer Pacer(int delayMilliseconds) =>
        new(new FixedTimeProvider(DateTimeOffset.UtcNow),
            Options.Create(new CrawlerOptions { LinkedInPageDelayMilliseconds = delayMilliseconds }));

    [Fact]
    public void Gap_starts_from_the_configured_delay()
    {
        Assert.Equal(TimeSpan.FromSeconds(7), Pacer(7000).Gap);
    }

    [Fact]
    public void Gap_is_capped_at_the_slowest_pace()
    {
        Assert.Equal(LinkedInPagePacer.MaxGap, Pacer(600_000).Gap);
    }

    [Fact]
    public async Task Gap_shrinks_after_a_few_pages_that_passed()
    {
        var pacer = Pacer(10_000);

        for (var read = 0; read < 2; read++) await ReadAsync(pacer, LinkedInPageStatus.Ok);
        Assert.Equal(TimeSpan.FromSeconds(10), pacer.Gap);

        await ReadAsync(pacer, LinkedInPageStatus.Ok);
        Assert.Equal(TimeSpan.FromSeconds(8.5), pacer.Gap);
    }

    [Fact]
    public async Task Gap_never_shrinks_below_the_fastest_pace()
    {
        var pacer = Pacer(2_200);

        for (var read = 0; read < 30; read++) await ReadAsync(pacer, LinkedInPageStatus.Ok);

        Assert.Equal(LinkedInPagePacer.MinGap, pacer.Gap);
    }

    [Fact]
    public async Task A_refusal_doubles_the_gap_and_counts_as_a_block()
    {
        var pacer = Pacer(4000);

        await ReadAsync(pacer, LinkedInPageStatus.RateLimited);

        Assert.Equal(TimeSpan.FromSeconds(8), pacer.Gap);
        Assert.Equal(1, pacer.ConsecutiveBlocks);
    }

    [Fact]
    public async Task A_refusal_pauses_for_the_refusal_window_without_inflating_the_gap()
    {
        var now = DateTimeOffset.UtcNow;
        var pacer = new LinkedInPagePacer(
            new FixedTimeProvider(now),
            Options.Create(new CrawlerOptions { LinkedInPageDelayMilliseconds = 1000 }));

        await ReadAsync(pacer, LinkedInPageStatus.RateLimited);

        // Measured: a refused read stays refused for about 30 s. The wait honours that window,
        // while the gap itself only doubles, so the pace is not thrown away for one refusal.
        Assert.Equal(TimeSpan.FromSeconds(2), pacer.Gap);
        Assert.Equal(now + TimeSpan.FromSeconds(30), pacer.NextSlot);
    }

    [Fact]
    public async Task A_gap_a_refusal_doubled_comes_down_on_every_passing_read()
    {
        var pacer = Pacer(8000);

        await ReadAsync(pacer, LinkedInPageStatus.RateLimited);
        Assert.Equal(TimeSpan.FromSeconds(16), pacer.Gap);

        // Above the configured gap the learner recovers on each read instead of waiting three.
        await ReadAsync(pacer, LinkedInPageStatus.Ok);
        Assert.Equal(11.2, pacer.Gap.TotalSeconds, 1);
        await ReadAsync(pacer, LinkedInPageStatus.Ok);
        Assert.Equal(7.84, pacer.Gap.TotalSeconds, 2);
    }

    [Fact]
    public async Task A_refusal_never_grows_the_gap_past_the_cap()
    {
        var pacer = Pacer(20_000);

        for (var read = 0; read < 5; read++) await ReadAsync(pacer, LinkedInPageStatus.RateLimited);

        Assert.Equal(LinkedInPagePacer.MaxGap, pacer.Gap);
    }

    [Fact]
    public async Task One_page_that_passes_clears_the_block_count()
    {
        var pacer = Pacer(4000);
        await ReadAsync(pacer, LinkedInPageStatus.RateLimited);
        await ReadAsync(pacer, LinkedInPageStatus.RateLimited);
        Assert.Equal(2, pacer.ConsecutiveBlocks);

        await ReadAsync(pacer, LinkedInPageStatus.Ok);

        Assert.Equal(0, pacer.ConsecutiveBlocks);
    }

    [Fact]
    public async Task A_failed_read_does_not_move_the_gap()
    {
        var pacer = Pacer(4000);

        await ReadAsync(pacer, LinkedInPageStatus.NotFound);

        Assert.Equal(TimeSpan.FromSeconds(4), pacer.Gap);
        Assert.Equal(0, pacer.ConsecutiveBlocks);
    }

    [Fact]
    public async Task Each_exit_address_learns_its_own_gap()
    {
        var pacer = Pacer(6000);
        var lease = new LinkedInPagePacer.Lease(pacer, "proxy-a");

        lease.RateLimited();
        await lease.DisposeAsync();

        // One proxy being refused says nothing about the direct connection or another proxy.
        Assert.Equal(TimeSpan.FromSeconds(12), pacer.GapFor("proxy-a"));
        Assert.Equal(TimeSpan.FromSeconds(6), pacer.Gap);
        Assert.Equal(TimeSpan.FromSeconds(6), pacer.GapFor("proxy-b"));
        Assert.Equal(1, pacer.BlocksFor("proxy-a"));
        Assert.Equal(0, pacer.ConsecutiveBlocks);
    }

    [Fact]
    public void A_learned_gap_from_an_earlier_run_is_restored_within_the_bounds()
    {
        var pacer = Pacer(3000);

        pacer.Restore(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(5), pacer.Gap);

        // A gap learned during a long penalty must not hold the next run back: it is restored at
        // most at twice the configured gap and widens again if the board still refuses.
        pacer.Restore(TimeSpan.FromSeconds(600));
        Assert.Equal(TimeSpan.FromSeconds(6), pacer.Gap);

        // A slower configured gap wins over a faster one an earlier run wrote down.
        pacer.Restore(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromSeconds(3), pacer.Gap);
    }

    [Fact]
    public async Task Reads_are_handed_out_one_at_a_time()
    {
        var pacer = Pacer(0);
        var active = 0;
        var maxActive = 0;

        async Task ReadAsync()
        {
            await using var lease = await pacer.AcquireAsync(CancellationToken.None);
            var now = Interlocked.Increment(ref active);
            if (now > maxActive) maxActive = now;
            await Task.Delay(20);
            lease.Succeeded();
            Interlocked.Decrement(ref active);
        }

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(ReadAsync)));

        Assert.Equal(1, maxActive);
    }

    [Fact]
    public async Task A_zero_delay_paces_nothing()
    {
        var pacer = Pacer(0);

        await ReadAsync(pacer, LinkedInPageStatus.RateLimited);

        // Pacing off means off: the refusal is counted but the gap stays at zero instead of
        // jumping to the shortest pause.
        Assert.Equal(TimeSpan.Zero, pacer.Gap);
        Assert.Equal(1, pacer.ConsecutiveBlocks);
    }

    /// <summary>
    /// Reports one read's outcome without waiting for a turn, so the learned gap can be checked
    /// against a fixed clock instead of real seconds.
    /// </summary>
    private static async Task ReadAsync(LinkedInPagePacer pacer, LinkedInPageStatus status)
    {
        await using var lease = new LinkedInPagePacer.Lease(pacer);
        if (status == LinkedInPageStatus.Ok) lease.Succeeded();
        else if (status == LinkedInPageStatus.RateLimited) lease.RateLimited();
        else lease.Failed();
    }
}
