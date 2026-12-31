using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentJob.Api.Features.Crawler;

/// <summary>
/// Keeps the configured proxy list usable. A proxy list goes stale quickly and the LinkedIn
/// scraper drops the whole batch when one request lands on a dead address, so the
/// configured list is checked before the first batch of a scan and the dead entries are left out.
/// </summary>
public sealed class ProxyPool(
    ILogger<ProxyPool>? logger = null,
    Func<string, CancellationToken, Task<bool>>? probe = null,
    TimeProvider? clock = null,
    IOptions<CrawlerOptions>? options = null)
{
    /// <summary>
    /// A cheap LinkedIn page behind the same HTTPS tunnel the board search uses. The guest search
    /// endpoint is deliberately avoided: a bare probe would spend one of the ~3 reads an exit
    /// address is allowed before it answers 429, and it can get the address flagged with LinkedIn's
    /// bot-check cookie (HTTP 999) right before the scan asks it for jobs.
    /// </summary>
    public const string ProbeUrl = "https://www.linkedin.com/robots.txt";

    /// <summary>How long one health check is reused before the proxies are asked again.</summary>
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);

    /// <summary>How many addresses are checked at the same time.</summary>
    private const int ProbeConcurrency = 24;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Func<string, CancellationToken, Task<bool>> _probe =
        probe ?? ((p, ct) => ProbeAsync(p, ct, options?.Value.UserAgent));
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _dead = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<string> _healthy = [];
    private string _checkedKey = "";
    private DateTimeOffset _checkedAt = DateTimeOffset.MinValue;

    /// <summary>What is left of the configured list after the health check.</summary>
    public IReadOnlyList<string> Healthy
    {
        get { lock (_gate) return _healthy; }
    }

    /// <summary>
    /// The usable proxies of the configured list. The check runs once per
    /// <see cref="CacheLifetime"/> for a list, so every batch of a scan leaves through the same
    /// working addresses instead of re-testing the list on each call. <paramref name="force"/>
    /// asks the whole list again, which is what a batch that died mid-way does.
    /// </summary>
    public async Task<IReadOnlyList<string>> EnsureHealthyAsync(
        IReadOnlyList<string> configured,
        CancellationToken cancellationToken = default,
        bool force = false)
    {
        if (configured.Count == 0)
        {
            lock (_gate)
            {
                _healthy = [];
                _checkedKey = "";
            }
            return [];
        }
        var key = string.Join('\u001e', configured);
        lock (_gate)
        {
            if (!force && _checkedKey == key && _clock.GetUtcNow() - _checkedAt < CacheLifetime) return _healthy;
        }
        var alive = new bool[configured.Count];
        using var slots = new SemaphoreSlim(ProbeConcurrency);
        var checks = configured.Select(async (proxy, index) =>
        {
            await slots.WaitAsync(cancellationToken);
            try
            {
                alive[index] = await _probe(proxy, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // A proxy that cannot even be probed is as dead as one that answers 500.
                alive[index] = false;
            }
            finally
            {
                slots.Release();
            }
        });
        await Task.WhenAll(checks);
        var now = _clock.GetUtcNow();
        var healthy = new List<string>();
        lock (_gate)
        {
            for (var index = 0; index < configured.Count; index++)
            {
                if (!alive[index]) continue;
                var proxy = configured[index];
                // An address that failed a batch a moment ago stays out until the dead window
                // passes, so one re-check does not send the next page into it again.
                if (_dead.TryGetValue(proxy, out var deadAt) && now - deadAt < CacheLifetime) continue;
                _dead.Remove(proxy);
                healthy.Add(proxy);
            }
            _healthy = healthy;
            _checkedKey = key;
            _checkedAt = now;
        }
        if (healthy.Count < configured.Count)
            logger?.LogWarning(
                "Proxy check: {Healthy} of {Configured} proxy addresses answered; the rest were skipped",
                healthy.Count,
                configured.Count);
        return healthy;
    }

    /// <summary>Drops an address a search call failed on, so the next batch leaves through the rest.</summary>
    public void MarkDead(string proxy)
    {
        lock (_gate)
        {
            _dead[proxy] = _clock.GetUtcNow();
            _healthy = _healthy
                .Where(entry => !string.Equals(entry, proxy, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
    }

    /// <summary>
    /// The proxy a failure message names, if any. A dead proxy shows up as a connection error that
    /// carries the proxy host, which is what this looks for.
    /// </summary>
    public static string? Culprit(string? message, IReadOnlyList<string> candidates)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        foreach (var proxy in candidates)
        {
            var host = HostOf(proxy);
            // Only a host that looks like an address is matched: a short name such as "a" would
            // hit any message that happens to carry that letter.
            if (host.Length < 5 || !host.Contains('.', StringComparison.Ordinal)) continue;
            if (message.Contains(host, StringComparison.OrdinalIgnoreCase)) return proxy;
        }
        return null;
    }

    private static string HostOf(string proxy) => CrawlerProxy.HostOf(proxy);

    /// <summary>Asks LinkedIn through one proxy: the same kind of request a search batch sends.</summary>
    private static async Task<bool> ProbeAsync(string proxy, CancellationToken cancellationToken, string? userAgent = null)
    {
        try
        {
            using var handler = new SocketsHttpHandler
            {
                Proxy = CrawlerProxy.For(proxy),
                UseProxy = true,
                ConnectTimeout = TimeSpan.FromSeconds(4),
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(7) };
            // The browser fingerprint of a board request: a bare client agent is what the bot
            // wall answers, and that answer flags the whole exit address for a while.
            var agent = userAgent;
            if (!string.IsNullOrWhiteSpace(agent))
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", agent);
            client.DefaultRequestHeaders.TryAddWithoutValidation(
                "Accept",
                "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
            using var response = await client.GetAsync(ProbeUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            // Any answer proves the proxy reaches the internet. A 429/403 is the board's rate limit
            // or bot wall, not a dead proxy: dropping the address for that would leave a scan without
            // the very exit that works. Only a proxy that needs credentials is useless here.
            return response.StatusCode != HttpStatusCode.ProxyAuthenticationRequired;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
