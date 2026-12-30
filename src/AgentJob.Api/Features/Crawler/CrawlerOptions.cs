namespace AgentJob.Api.Features.Crawler;

public sealed class CrawlerOptions
{
    public const string SectionName = "Crawler";

    /// <summary>How many job cards a board search page hands out at most.</summary>
    public const int MaxPageSize = 25;

    /// <summary>Smallest batch the settings dialog accepts: one seeMoreJobPostings page.</summary>
    public const int MinBatchSize = 10;

    /// <summary>Largest per-board batch one search call asks for.</summary>
    public const int MaxResultsPerRequest = 1000;

    /// <summary>How many listings one detail read may ask for.</summary>
    public const int MaxDetailBatchSize = 5;

    /// <summary>Jobs one LinkedIn board call asks for when nothing else is configured.</summary>
    public const int DefaultBatchSize = 50;

    /// <summary>Largest number of batches one board may fetch for a term at the same time.</summary>
    public const int MaxBatchParallelism = 10;

    /// <summary>Batches one board fetches for a term at the same time when nothing else is configured.</summary>
    public const int DefaultBatchParallelism = 4;

    /// <summary>
    /// Proxy URLs from the general settings' Proxy tab (<c>SettingsService</c> fills them through
    /// <see cref="CrawlerSettingsStore.ApplyProxies"/>). Each search call leaves through the next
    /// address, which lifts LinkedIn's per-IP cap. The list is health-checked before the first batch
    /// of a scan and dead addresses are skipped; empty means a direct connection.
    /// </summary>
    public List<string> Proxies { get; set; } = [];

    /// <summary>
    /// User agent sent to the boards. A current desktop Chrome string is sent because the default
    /// scraper user agent is outdated and boards block it as a bot.
    /// </summary>
    public string UserAgent { get; set; } =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    /// <summary>
    /// Jobs one LinkedIn board call asks for. Each batch is saved to the desk as soon as it comes
    /// back, so the feed fills while the scan runs instead of waiting for the whole term (the scan
    /// keeps paging a term up to its Results per term target), and a 429 only cuts off the tail of
    /// one batch. 50 jobs is about 5 page reads (~1 minute) at the LinkedIn guest pace.
    /// </summary>
    public int LinkedInResultsPerRequest { get; set; } = 50;

    /// <summary>
    /// How many batches of one term a board fetches at the same time. A term up to Results per term
    /// is split into batches, and waiting for each batch in turn makes a 1000-result term 100 board
    /// calls one after another; run side by side they share the wait. Indeed has no rate limit, so
    /// its batches always run in parallel. LinkedIn and XING answer HTTP 429 per IP address, so their
    /// batches only run side by side when proxies are configured (never more batches at once than
    /// proxy addresses) — without proxies those boards stay sequential.
    /// </summary>
    public int BatchParallelism { get; set; } = DefaultBatchParallelism;

    /// <summary>
    /// Minimum milliseconds between two LinkedIn guest search pages (10 jobs each). The endpoint
    /// is rate limited per IP: measured, about eight page reads pass in a burst, the next answers
    /// HTTP 429 and that clears within 8-16 s. 7 s (plus a random share on top) keeps a batch
    /// moving at ~70 jobs a minute with only occasional throttled pages (each retried after a
    /// short pause) instead of long stalls.
    /// </summary>
    public int LinkedInSearchPageDelayMilliseconds { get; set; } = 7000;

    /// <summary>
    /// Minimum milliseconds between LinkedIn job page reads (logos and descriptions). The page reads
    /// keep a slow pace instead of one request a second, which is what the board blocks as a bot.
    /// </summary>
    public int LinkedInPageDelayMilliseconds { get; set; } = 3000;

    /// <summary>
    /// Seconds one batch may spend reading LinkedIn job pages. The public guest posting fragment
    /// answers in about a second and reads are spaced by <see cref="LinkedInPageDelayMilliseconds"/>,
    /// so 360 s covers the 50 page reads of a LinkedIn batch at the loose end of the paced gap.
    /// What a batch does not reach is read with the next batch. 0 disables the limit.
    /// </summary>
    public int LinkedInPageBudgetSeconds { get; set; } = 360;

    /// <summary>How many LinkedIn company pages one scan may read to find missing company logos.</summary>
    public int LinkedInLogoRequestsPerRun { get; set; } = 60;

    /// <summary>Seconds one scan may spend on LinkedIn company logo lookups. 0 disables the limit.</summary>
    public int LinkedInLogoBudgetSeconds { get; set; } = 45;

    /// <summary>How many company websites one scan may read to find logos the boards did not provide.</summary>
    public int WebsiteLogoRequestsPerRun { get; set; } = 80;

    /// <summary>Seconds one scan may spend on company website logo lookups. 0 disables the limit.</summary>
    public int WebsiteLogoBudgetSeconds { get; set; } = 45;

    /// <summary>
    /// How many application pages one scan may read to replace run-on board descriptions with
    /// the posting's own structured text.
    /// </summary>
    public int DescriptionPageRequestsPerRun { get; set; } = 120;

    /// <summary>Seconds one scan may spend reading application pages for descriptions. 0 disables the limit.</summary>
    public int DescriptionPageBudgetSeconds { get; set; } = 45;

    /// <summary>
    /// How many pages one scan may read to find the employer's own posting page for a listing
    /// that only carries a board link (company site, careers page and posting page).
    /// </summary>
    public int ApplyPageRequestsPerRun { get; set; } = 1500;

    /// <summary>
    /// Seconds one scan may spend finding employer posting pages. 0 disables the limit. The
    /// allowance is shared by every batch step of the run, so it has to outlast the listing page
    /// reads the search does first.
    /// </summary>
    public int ApplyPageBudgetSeconds { get; set; } = 3600;

    /// <summary>
    /// Minutes to skip a board after a rate limit (HTTP 429 or blocked) survives the retries.
    /// LinkedIn's 429 clears within about a minute, so a shorter cooldown lets the next scan try again.
    /// </summary>
    public int RateLimitCooldownMinutes { get; set; } = 3;

    /// <summary>How many times a board that reported HTTP 429 is retried after a pause before it is skipped.</summary>
    public int RateLimitRetryCount { get; set; } = 2;

    /// <summary>
    /// Seconds to pause before the first retry after a rate limit; the pause grows by this much on
    /// each retry, so the default waits 30 s and then 60 s before the board is given up.
    /// </summary>
    public int RateLimitRetryDelaySeconds { get; set; } = 30;

    /// <summary>
    /// Minutes the searching phase may run before the scan scores what it found and stops paging.
    /// A large scan (several terms, thousands of postings) needs the longer budget.
    /// 0 disables the budget.
    /// </summary>
    public int SearchBudgetMinutes { get; set; } = 90;

    /// <summary>
    /// Stretches a minimum gap by a random share of itself. A fixed cadence looks like a bot to the
    /// boards (a real visitor never reads a page every exact second), so every call waits a little
    /// longer than the board's limit requires. The value never drops below the configured minimum.
    /// </summary>
    public static int Paced(int minimumMilliseconds)
    {
        if (minimumMilliseconds <= 0) return 0;
        var spread = Math.Max(1, minimumMilliseconds * 35 / 100);
        return minimumMilliseconds + Random.Shared.Next(0, spread);
    }
}
