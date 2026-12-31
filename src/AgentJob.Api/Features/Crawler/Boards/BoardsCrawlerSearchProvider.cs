using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using AgentJob.Api.Features.Listings;

namespace AgentJob.Api.Features.Crawler;

/// <summary>
/// Searches boards with the in-process direct scrapers (LinkedIn, Indeed and Xing). Every
/// record is already complete (<see cref="CrawlerSearchResponse.Complete"/>), so no detail read
/// round trip is needed, while the scan keeps its pacing, retry and cooldown logic.
/// </summary>
public sealed class BoardsCrawlerSearchProvider(
    IOptions<CrawlerOptions>? options = null,
    ProxyPool? proxyPool = null,
    ILogger<BoardsCrawlerSearchProvider>? logger = null,
    TimeProvider? timeProvider = null,
    Func<CrawlerOptions, IReadOnlyList<string>, ICrawlerHttp>? httpFactory = null,
    LinkedInPagePacer? linkedInPacer = null) : ICrawlerSearchProvider
{
    private const int MaxProxyRetries = 3;
    private const int RecentSearchLimit = 20;

    private readonly object _cacheGate = new();
    private readonly Dictionary<string, Dictionary<string, CrawlerJob>> _recent = new(StringComparer.Ordinal);
    private readonly Queue<string> _recentOrder = new();
    private readonly object _httpGate = new();
    private readonly Dictionary<string, ICrawlerHttp> _sessions = new(StringComparer.Ordinal);
    // The cards one LinkedIn search page returned, shared by the batches of a term: the batches
    // are small so the desk fills as the scan runs, while the page is still read only once.
    private readonly LinkedInSearchPageCache _searchPageCache = new(timeProvider);
    // The postings one XING search resolved so far, shared by the batches of a term so each batch
    // continues exactly where the previous one stopped instead of reading the same cards again.
    private readonly XingSearchCache _xingSearches = new(timeProvider);

    public Task<CrawlerInfo> PingAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new CrawlerInfo("direct", "1.0.0"));

    public async Task<CrawlerSearchResponse> SearchAsync(
        CrawlerSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        var settings = options?.Value ?? new CrawlerOptions();
        var configured = settings.Proxies ?? [];
        // The proxy list is checked before the first batch: a dead address fails a batch, so only
        // addresses that answer the LinkedIn guest search are used.
        var proxies = proxyPool is null ? configured : await proxyPool.EnsureHealthyAsync(configured, cancellationToken);
        var proxyRetries = 0;
        while (true)
        {
            // A configured list with nothing healthy left is not a reason to fall back to the
            // direct connection: that is the address the board just throttled. The check is asked
            // again after a short pause, since a local proxy (a VPN client's port) drops a probe
            // now and then, and only then does the batch end with the proxy error.
            if (configured.Count > 0 && proxies.Count == 0 && proxyPool is not null)
            {
                if (proxyRetries < MaxProxyRetries)
                {
                    proxyRetries++;
                    await Task.Delay(TimeSpan.FromSeconds(2 * proxyRetries), cancellationToken);
                    proxies = await proxyPool.EnsureHealthyAsync(configured, cancellationToken, force: true);
                    if (proxies.Count > 0) continue;
                }
                var sites = request.Sites?.Where(site => !string.IsNullOrWhiteSpace(site)).ToList() ?? [];
                var blocked = sites.ToDictionary(
                    site => site,
                    _ => $"ProxyError: none of the {configured.Count} configured proxies answered, so the board was not asked directly",
                    StringComparer.OrdinalIgnoreCase);
                return new CrawlerSearchResponse(
                    Guid.NewGuid().ToString("N"),
                    blocked.Keys.ToDictionary(site => site, _ => 0),
                    [],
                    blocked,
                    []) { Complete = true };
            }
            var response = await SearchOnceAsync(request, settings, proxies, cancellationToken);
            if (response.Errors.Count > 0 && proxyPool is not null && proxies.Count > 0 &&
                proxyRetries < MaxProxyRetries && !response.Errors.Values.Any(IsRateLimit))
            {
                proxyRetries++;
                foreach (var message in response.Errors.Values)
                    if (ProxyPool.Culprit(message, proxies) is { } dead) proxyPool.MarkDead(dead);
                proxies = await proxyPool.EnsureHealthyAsync(configured, cancellationToken, force: true);
                if (proxies.Count > 0) continue;
            }
            return response;
        }
    }

    public Task<CrawlerDetailsResponse> GetDetailsAsync(
        string searchId,
        IReadOnlyList<string> jobIds,
        CancellationToken cancellationToken = default)
    {
        var found = new List<CrawlerJob>();
        var notFound = new List<string>();
        Dictionary<string, CrawlerJob>? cached;
        lock (_cacheGate)
        {
            _recent.TryGetValue(searchId, out cached);
        }
        foreach (var id in jobIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (cached is not null && cached.TryGetValue(id, out var job)) found.Add(job);
            else notFound.Add(id);
        }
        return Task.FromResult(new CrawlerDetailsResponse(found, notFound));
    }

    private async Task<CrawlerSearchResponse> SearchOnceAsync(
        CrawlerSearchRequest request,
        CrawlerOptions settings,
        IReadOnlyList<string> proxies,
        CancellationToken cancellationToken)
    {
        var sites = request.Sites?.Where(site => !string.IsNullOrWhiteSpace(site)).Select(site => site.Trim()).ToList() ?? [];
        var searchId = Guid.NewGuid().ToString("N");
        var errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var warnings = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var jobsBySite = new Dictionary<string, List<CrawlerJob>>(StringComparer.OrdinalIgnoreCase);
        var results = await Task.WhenAll(sites.Select(site =>
            ScrapeSiteAsync(site, request, settings, proxies, cancellationToken)));

        foreach (var (site, result) in results)
        {
            var jobs = result.Jobs
                .Select(job => CrawlerJobMapper.WithRawJson(CrawlerJobMapper.Annualise(job)))
                .ToList();
            jobsBySite[site] = jobs;
            counts[site] = jobs.Count;
            if (!string.IsNullOrWhiteSpace(result.Error)) errors[site] = result.Error!;
            if (result.Warnings.Count > 0) warnings[site] = result.Warnings;
        }

        var allJobs = sites.Where(jobsBySite.ContainsKey).SelectMany(site => jobsBySite[site]).ToList();
        Remember(searchId, allJobs);
        return new CrawlerSearchResponse(searchId, counts, allJobs, errors, warnings) { Complete = true };
    }

    private async Task<(string Site, BoardScrapeResult Result)> ScrapeSiteAsync(
        string site,
        CrawlerSearchRequest request,
        CrawlerOptions settings,
        IReadOnlyList<string> proxies,
        CancellationToken cancellationToken)
    {
        var strategy = BoardStrategy.For(site);
        var http = HttpFor(settings, proxies, strategy.Site);
        var log = (ILogger?)logger ?? NullLogger.Instance;
        try
        {
            var scraper = strategy.CreateScraper(http, log, timeProvider ?? TimeProvider.System, settings, linkedInPacer, _searchPageCache, _xingSearches);
            if (scraper is null)
                return (site, new BoardScrapeResult([], [], $"Site '{site}' isn't supported by the direct scraper"));
            return (site, await scraper.ScrapeAsync(request, cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (BoardRequestException exception)
        {
            return (site, new BoardScrapeResult([], [], exception.Message));
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "Direct {Site} scrape failed", site);
            return (site, new BoardScrapeResult([], [], exception.Message));
        }
    }

    /// <summary>
    /// One HTTP session per board, proxy set and user agent. Each board keeps its own cookie jar
    /// and connection pool: LinkedIn's guest search hands out session cookies that keep a batch
    /// running longer, and cookies must never leak into another board's requests. The session
    /// stays alive across the batches of a scan.
    /// </summary>
    private ICrawlerHttp HttpFor(CrawlerOptions settings, IReadOnlyList<string> proxies, string site)
    {
        if (httpFactory is not null) return httpFactory(settings, proxies);
        var key = $"{site}|{string.Join('|', proxies)}|{settings.UserAgent}";
        lock (_httpGate)
        {
            if (_sessions.TryGetValue(key, out var existing)) return existing;
            var session = new CrawlerHttpSession(settings, proxies, logger);
            _sessions[key] = session;
            return session;
        }
    }

    private void Remember(string searchId, List<CrawlerJob> jobs)
    {
        lock (_cacheGate)
        {
            _recent[searchId] = jobs
                .Where(job => !string.IsNullOrWhiteSpace(job.Id))
                .GroupBy(job => job.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
            _recentOrder.Enqueue(searchId);
            while (_recentOrder.Count > RecentSearchLimit)
            {
                var old = _recentOrder.Dequeue();
                _recent.Remove(old);
            }
        }
    }

    private static bool IsRateLimit(string? message) =>
        !string.IsNullOrWhiteSpace(message) &&
        (message.Contains("429", StringComparison.Ordinal) || message.Contains("rate limit", StringComparison.OrdinalIgnoreCase));
}
