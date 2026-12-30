using AgentJob.Api.Features.Crawler;

namespace AgentJob.Tests;

public class ProxyPoolTests
{
    [Fact]
    public async Task EnsureHealthyAsync_keeps_only_the_proxies_that_answer()
    {
        var pool = new ProxyPool(probe: (proxy, _) => Task.FromResult(proxy.Contains("good")));
        var healthy = await pool.EnsureHealthyAsync(
            ["http://good-1:8080", "http://dead-1:8080", "http://good-2:8080"]);

        Assert.Equal(["http://good-1:8080", "http://good-2:8080"], healthy);
        Assert.Equal(["http://good-1:8080", "http://good-2:8080"], pool.Healthy);
    }

    [Fact]
    public async Task EnsureHealthyAsync_skips_the_check_while_the_cache_is_fresh()
    {
        var probes = 0;
        var pool = new ProxyPool(probe: (_, _) =>
        {
            Interlocked.Increment(ref probes);
            return Task.FromResult(true);
        });

        await pool.EnsureHealthyAsync(["http://a:1", "http://b:2"]);
        await pool.EnsureHealthyAsync(["http://a:1", "http://b:2"]);

        Assert.Equal(2, probes);
    }

    [Fact]
    public async Task EnsureHealthyAsync_checks_again_when_the_list_changes()
    {
        var probes = 0;
        var pool = new ProxyPool(probe: (_, _) =>
        {
            Interlocked.Increment(ref probes);
            return Task.FromResult(true);
        });

        await pool.EnsureHealthyAsync(["http://a:1"]);
        await pool.EnsureHealthyAsync(["http://a:1", "http://b:2"]);

        Assert.Equal(3, probes);
    }

    [Fact]
    public async Task EnsureHealthyAsync_clears_the_pool_when_no_proxy_is_configured()
    {
        var pool = new ProxyPool(probe: (_, _) => Task.FromResult(true));
        await pool.EnsureHealthyAsync(["http://a:1"]);

        var healthy = await pool.EnsureHealthyAsync([]);

        Assert.Empty(healthy);
        Assert.Empty(pool.Healthy);
    }

    [Fact]
    public void Culprit_finds_the_proxy_a_connection_error_names()
    {
        var message = "Error executing tool search_jobs: linkedin: HTTPSConnectionPool(host='www.linkedin.com', port=443): " +
                      "Max retries exceeded (Caused by ProxyError('Unable to connect to proxy', " +
                      "ConnectTimeoutError(<HTTPSConnection(host='20.98.234.24', port=8080) at 0x1>, 'Connection timed out'))))";

        var culprit = ProxyPool.Culprit(message, ["http://185.191.239.248:3128", "http://20.98.234.24:8080"]);

        Assert.Equal("http://20.98.234.24:8080", culprit);
        Assert.Null(ProxyPool.Culprit("linkedin: response status code 429 (blocked: use a proxy)", ["http://a:1"]));
    }

    [Fact]
    public async Task MarkDead_drops_one_address_from_the_healthy_list()
    {
        var pool = new ProxyPool(probe: (_, _) => Task.FromResult(true));
        await pool.EnsureHealthyAsync(["http://a:1", "http://b:2"]);

        pool.MarkDead("http://a:1");

        Assert.Equal(["http://b:2"], pool.Healthy);
    }
}
