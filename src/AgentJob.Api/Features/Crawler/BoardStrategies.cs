namespace AgentJob.Api.Features.Crawler;

/// <summary>One board's search scraper: every board speaks its own API and maps its own record.</summary>
public interface IBoardScraper
{
    string Site { get; }

    Task<BoardScrapeResult> ScrapeAsync(CrawlerSearchRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// What the scan has to know about a board before asking it. The rules differ per board and live
/// here instead of in the scan loop:
/// <list type="bullet">
/// <item>Every board is crawled in the same small batches (the batch size setting), so a 40-job
/// term arrives as two batches, each saved to the feed as soon as it comes back, and a board
/// failure only cuts off the tail of one batch.</item>
/// <item>LinkedIn and Xing answer HTTP 429 for a burst: the pause (30 s, then 60 s) is waited
/// out and the same batch asked again.</item>
/// <item>Indeed has no rate limit: its failures are reported right away instead of sleeping on a
/// countdown that cannot fix the reason (region block, dead proxy).</item>
/// <item>Xing paces its search pages and job pages at 500 ms.</item>
/// </list>
/// </summary>
public sealed record BoardStrategy(string Site, bool SmallBatches, bool WaitsOutRateLimits, int PageDelayMilliseconds = 0)
{
    /// <summary>Xing gets a short gap between page reads; its pages are plain HTML.</summary>
    public const int XingPageDelayMilliseconds = 500;

    public static readonly BoardStrategy LinkedIn = new("linkedin", SmallBatches: true, WaitsOutRateLimits: true);
    public static readonly BoardStrategy Indeed = new("indeed", SmallBatches: true, WaitsOutRateLimits: false);
    public static readonly BoardStrategy Xing = new("xing", SmallBatches: true, WaitsOutRateLimits: true, PageDelayMilliseconds: XingPageDelayMilliseconds);

    /// <summary>Unknown boards keep the cautious LinkedIn rules: small batches, waits out a 429.</summary>
    public static BoardStrategy For(string? site)
    {
        var key = (site ?? "").Trim().ToLowerInvariant();
        return key switch
        {
            "linkedin" => LinkedIn,
            "indeed" => Indeed,
            "xing" => Xing,
            _ => new BoardStrategy(key, SmallBatches: true, WaitsOutRateLimits: true),
        };
    }

    /// <summary>Builds this board's scraper, or null when the board isn't supported.</summary>
    public IBoardScraper? CreateScraper(ICrawlerHttp http, ILogger log, TimeProvider time, CrawlerOptions options,
        Features.Listings.LinkedInPagePacer? linkedInPacer = null, LinkedInSearchPageCache? linkedInSearchPages = null,
        XingSearchCache? xingSearches = null)
    {
        return Site switch
        {
            "linkedin" => new LinkedInBoardScraper(
                http,
                log,
                pageDelayMilliseconds: options.LinkedInSearchPageDelayMilliseconds,
                pacer: linkedInPacer,
                searchPageCache: linkedInSearchPages),
            "indeed" => new IndeedBoardScraper(http, log),
            // Xing cards carry only a teaser; the description and details come from the job
            // page's JSON-LD record, read with the strategy's page gap.
            "xing" => new XingBoardScraper(http, log, time, PageDelayMilliseconds, xingSearches),
            _ => null,
        };
    }
}
