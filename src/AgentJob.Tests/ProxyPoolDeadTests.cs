using AgentJob.Api.Features.Crawler;

namespace AgentJob.Tests;

public class ProxyPoolDeadTests
{
    [Fact]
    public async Task EnsureHealthyAsync_does_not_readd_an_address_marked_dead_by_a_forced_check()
    {
        var pool = new ProxyPool(probe: (_, _) => Task.FromResult(true));
        await pool.EnsureHealthyAsync(["http://a.proxy:1", "http://b.proxy:2"]);
        pool.MarkDead("http://a.proxy:1");

        var healthy = await pool.EnsureHealthyAsync(["http://a.proxy:1", "http://b.proxy:2"], force: true);

        Assert.Equal(["http://b.proxy:2"], healthy);
    }

    [Fact]
    public async Task EnsureHealthyAsync_forces_a_new_check()
    {
        var probes = 0;
        var pool = new ProxyPool(probe: (_, _) =>
        {
            Interlocked.Increment(ref probes);
            return Task.FromResult(true);
        });

        await pool.EnsureHealthyAsync(["http://a.proxy:1"]);
        await pool.EnsureHealthyAsync(["http://a.proxy:1"], force: true);

        Assert.Equal(2, probes);
    }
}
