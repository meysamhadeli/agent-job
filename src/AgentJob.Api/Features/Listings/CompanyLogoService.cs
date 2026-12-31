using System.Text;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Crawler;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Dtos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentJob.Api.Features.Listings;

/// <summary>
/// Keeps the company picture on every job card. Board previews rarely include the logo, so the
/// service:
/// 1. shares a logo already stored for a company with every listing of that company (all boards),
/// 2. reads the public LinkedIn company page once per company that has a LinkedIn link,
/// 3. reads the company's own website icon for employers whose board record carries no picture
///    (Indeed and Glassdoor leave <c>company_logo</c> empty for many small employers),
/// 4. lets the scan read LinkedIn job pages for what is still missing (see ScanService).
/// Learned logos are cached in the database by normalized company name so they survive across
/// scans and do not need another request.
/// </summary>
public sealed class CompanyLogoService(
    IDbContextFactory<AgentJobDb> dbFactory,
    LinkedInJobPageClient pages,
    TimeProvider time,
    ILogger<CompanyLogoService> logger,
    IOptions<CrawlerOptions>? options = null,
    CompanyWebsiteLogoClient? websites = null)
{
    private const string WebsiteLogoSource = "website";

    private static readonly string[] LegalSuffixes =
    [
        "gmbh", "mbh", "ag", "se", "kg", "kgaa", "ug", "ohg", "gbr", "co", "ltd", "limited",
        "llc", "inc", "corp", "corporation", "group", "gruppe", "holding", "international",
        "deutschland", "germany", "und", "and", "the", "&",
    ];

    /// <summary>How long a company with no findable logo is not asked about again.</summary>
    private static readonly TimeSpan EmptyCheckAge = TimeSpan.FromDays(14);

    /// <summary>
    /// Normalizes a company name so the same employer matches across boards and wordings:
    /// lower case, punctuation as spaces, legal forms and trailing group words removed.
    /// "Atlas Copco Group" and "Atlas Copco" share one key.
    /// </summary>
    public static string CompanyKey(string? company)
    {
        if (string.IsNullOrWhiteSpace(company)) return "";
        var text = company.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
            builder.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
        var words = builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 1 && LegalSuffixes.Contains(words[^1], StringComparer.Ordinal))
            words.RemoveAt(words.Count - 1);
        // Strip a leading "the" so "The Company" matches "Company".
        if (words.Count > 1 && words[0] == "the") words.RemoveAt(0);
        var key = string.Join(' ', words);
        // One-letter keys would match unrelated companies; fall back to the raw text then.
        return key.Length >= 2 ? key : text.Trim();
    }

    /// <summary>
    /// Copies logos that are already known (from another listing of the same company or from
    /// the logo cache) onto the listings that are missing one. No network access.
    /// </summary>
    public async Task<int> ApplyKnownLogosAsync(
        AgentJobDb db,
        IReadOnlyList<Listing> listings,
        CancellationToken cancellationToken = default)
    {
        var known = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var listing in listings)
        {
            if (string.IsNullOrWhiteSpace(listing.CompanyLogo)) continue;
            var key = CompanyKey(listing.Company);
            if (key.Length > 0) known.TryAdd(key, listing.CompanyLogo);
        }
        var cached = await db.CompanyLogos.AsNoTracking()
            .Where(row => row.LogoUrl != "")
            .ToListAsync(cancellationToken);
        foreach (var row in cached) known.TryAdd(row.Key, row.LogoUrl);

        var updated = 0;
        foreach (var listing in listings)
        {
            if (!string.IsNullOrWhiteSpace(listing.CompanyLogo)) continue;
            var key = CompanyKey(listing.Company);
            if (key.Length == 0) continue;
            if (!known.TryGetValue(key, out var logo)) continue;
            listing.CompanyLogo = logo;
            updated++;
        }
        return updated;
    }

    /// <summary>
    /// Remembers a logo for a company so every listing of that company gets it (including other
    /// boards) and later scans do not have to look it up again.
    /// </summary>
    public async Task RememberAsync(
        AgentJobDb db,
        string? company,
        string logoUrl,
        string source,
        IReadOnlyList<Listing>? listings = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(logoUrl)) return;
        var key = CompanyKey(company);
        if (key.Length == 0) return;
        // A row added earlier in the same change set is not in the database yet, so it is looked
        // up in the tracker first: adding it again would fail with a duplicate key.
        var row = db.CompanyLogos.Local.FirstOrDefault(item => item.Key == key);
        row ??= await db.CompanyLogos.FirstOrDefaultAsync(item => item.Key == key, cancellationToken);
        if (row is null)
        {
            row = new CompanyLogo { Key = key, Company = company ?? "" };
            db.CompanyLogos.Add(row);
        }
        row.LogoUrl = logoUrl;
        row.Source = source;
        row.CheckedAt = time.GetUtcNow();
        if (listings is null) return;
        foreach (var listing in listings)
        {
            if (CompanyKey(listing.Company) != key) continue;
            if (!string.IsNullOrWhiteSpace(listing.CompanyLogo)) continue;
            listing.CompanyLogo = logoUrl;
        }
    }

    /// <summary>
    /// Reads public LinkedIn company pages for the companies that still have no logo, spaced
    /// out and limited by requests and time, and fills the logo in on all listings of the
    /// company. Returns the number of listings updated.
    /// </summary>
    public async Task<int> FetchMissingLogosAsync(
        AgentJobDb db,
        IReadOnlyList<Listing> listings,
        List<ScanIssue>? issues = null,
        Func<string, Task>? reportStage = null,
        CancellationToken cancellationToken = default,
        bool thorough = false,
        LookupBudget? companyBudget = null,
        LookupBudget? websiteBudget = null)
    {
        var applied = await ApplyKnownLogosAsync(db, listings, cancellationToken);
        var now = time.GetUtcNow();
        var cache = await db.CompanyLogos.ToDictionaryAsync(row => row.Key, StringComparer.Ordinal, cancellationToken);
        // Rows added but not saved yet live only in the tracker; adding them again would fail.
        foreach (var tracked in db.CompanyLogos.Local) cache[tracked.Key] = tracked;

        // One LinkedIn company URL per company still missing a logo.
        var pending = new Dictionary<string, (string Company, string Url, List<Listing> Listings)>(StringComparer.Ordinal);
        foreach (var listing in listings)
        {
            if (!string.IsNullOrWhiteSpace(listing.CompanyLogo)) continue;
            var key = CompanyKey(listing.Company);
            if (key.Length == 0) continue;
            if (cache.TryGetValue(key, out var row))
            {
                if (row.LogoUrl.Length > 0)
                {
                    listing.CompanyLogo = row.LogoUrl;
                    applied++;
                    continue;
                }
                if (now - row.CheckedAt < EmptyCheckAge) continue;
            }
            if (!pending.TryGetValue(key, out var entry))
                entry = (listing.Company ?? "", "", []);
            entry.Listings.Add(listing);
            if (entry.Url.Length == 0 && !string.IsNullOrWhiteSpace(listing.CompanyUrl) &&
                LinkedInJobPageClient.CompanySlug(listing.CompanyUrl) is not null)
                entry.Url = listing.CompanyUrl;
            pending[key] = entry;
        }
        // Only companies whose LinkedIn page is known can be looked up here.
        var targets = pending.Where(pair => pair.Value.Url.Length > 0)
            .OrderBy(pair => pair.Value.Listings.Count)
            .ToList();
        if (targets.Count == 0)
        {
            // No LinkedIn company pages to read; still look for pictures on company websites.
            applied += await FetchWebsiteLogosAsync(db, listings, cache, now, issues, reportStage, cancellationToken, thorough, websiteBudget);
            return applied;
        }
        // LinkedIn company pages come first; when a company still has no logo, its own website
        // or application page is read in the fallback step below.

        var delay = TimeSpan.FromMilliseconds(Math.Max(0, options?.Value.LinkedInPageDelayMilliseconds ?? 0));
        var retryDelay = TimeSpan.FromSeconds(Math.Max(0, options?.Value.RateLimitRetryDelaySeconds ?? 0));
        var maxRetries = Math.Max(0, options?.Value.RateLimitRetryCount ?? 0);
        var companyPages = companyBudget ?? new LookupBudget(
            Math.Max(0, options?.Value.LinkedInLogoRequestsPerRun ?? 60),
            TimeSpan.FromSeconds(Math.Max(0, options?.Value.LinkedInLogoBudgetSeconds ?? 60)),
            time);
        var started = time.GetUtcNow();
        var lastCall = DateTimeOffset.MinValue;
        var requests = 0;
        var done = 0;
        foreach (var (key, entry) in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (companyPages.OutOfTime)
            {
                if (!companyPages.Reported)
                {
                    companyPages.Reported = true;
                    issues?.Add(new ScanIssue("info", "linkedin", null,
                        $"Stopped looking up company logos after {companyPages.Window.TotalSeconds:0} s; the rest is filled in on the next scan."));
                }
                break;
            }
            if (companyPages.Used >= companyPages.Limit) break;
            if (reportStage is not null)
                await reportStage($"Looking up company logos ({++done} of {targets.Count})");
            LinkedInPageResult result = new(LinkedInPageStatus.Failed, null);
            var attempts = 0;
            for (var attempt = 0; attempt <= maxRetries; attempt++)
            {
                if (!companyPages.TryUse()) break;
                if (lastCall != DateTimeOffset.MinValue)
                {
                    var wait = delay - (time.GetUtcNow() - lastCall);
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, cancellationToken);
                }
                lastCall = time.GetUtcNow();
                requests++;
                attempts++;
                result = await pages.FetchCompanyAsync(entry.Url, cancellationToken);
                if (result.Status != LinkedInPageStatus.RateLimited) break;
                if (attempt >= maxRetries) break;
                if (retryDelay > TimeSpan.Zero)
                    await Task.Delay(TimeSpan.FromTicks(retryDelay.Ticks * (attempt + 1)), cancellationToken);
            }
            if (attempts == 0)
            {
                if (companyPages.OutOfTime && !companyPages.Reported)
                {
                    companyPages.Reported = true;
                    issues?.Add(new ScanIssue("info", "linkedin", null,
                        $"Stopped looking up company logos after {companyPages.Window.TotalSeconds:0} s; the rest is filled in on the next scan."));
                }
                break;
            }
            if (result.Status == LinkedInPageStatus.Ok &&
                CompanyWebsiteLogoClient.DomainFrom(result.Data?.CompanyWebsite) is { Length: > 0 } website)
            {
                // The company page also names the employer website; keep it on the listings so
                // the logo fallback and the apply link lookup do not read it again.
                var site = "https://" + website + "/";
                foreach (var listing in entry.Listings) listing.CompanyUrlDirect ??= site;
            }
            if (result.Status == LinkedInPageStatus.Ok && result.Data?.CompanyLogo is { Length: > 0 } logo)
            {
                var row = cache.TryGetValue(key, out var existing) ? existing : null;
                if (row is null)
                {
                    row = new CompanyLogo { Key = key, Company = entry.Company };
                    db.CompanyLogos.Add(row);
                    cache[key] = row;
                }
                row.LogoUrl = logo;
                row.Source = "linkedin-company";
                row.CheckedAt = time.GetUtcNow();
                foreach (var listing in entry.Listings)
                {
                    if (!string.IsNullOrWhiteSpace(listing.CompanyLogo)) continue;
                    listing.CompanyLogo = logo;
                    applied++;
                }
            }
            else if (result.Status == LinkedInPageStatus.Ok || result.Status == LinkedInPageStatus.NotFound)
            {
                // The company page exists (or does not) without a usable logo: remember that so
                // the next scan does not ask again right away.
                var row = cache.TryGetValue(key, out var existing) ? existing : null;
                if (row is null)
                {
                    row = new CompanyLogo { Key = key, Company = entry.Company };
                    db.CompanyLogos.Add(row);
                    cache[key] = row;
                }
                if (row.LogoUrl.Length == 0)
                {
                    row.Source = "linkedin-company";
                    row.CheckedAt = time.GetUtcNow();
                }
            }
            else if (result.Status == LinkedInPageStatus.RateLimited)
            {
                logger.LogWarning("LinkedIn company page {Url} was rate limited ({Error}) after {Requests} request(s); stopping logo lookups",
                    entry.Url, result.Error, requests);
                issues?.Add(new ScanIssue("error", "linkedin", null,
                    $"LinkedIn answered HTTP 429 (rate limited) on company pages ({result.Error}); remaining logos are filled in on the next scan."));
                break;
            }
        }
        applied += await FetchWebsiteLogosAsync(db, listings, cache, now, issues, reportStage, cancellationToken, thorough, websiteBudget);
        logger.LogInformation(
            "Company logo lookup read {Requests} page(s), applied {Applied} logo(s) in {Elapsed:0.#} s",
            requests, applied, (time.GetUtcNow() - started).TotalSeconds);
        return applied;
    }

    /// <summary>
    /// Reads the company's own website icon for the employers whose board record came without a
    /// picture. The site icon is the same square mark the job boards show, so the card gets a real
    /// company logo instead of the monogram tile. Requests and time are capped like the LinkedIn
    /// lookups so a scan stays quick, and a company that had no icon is not asked again for two
    /// weeks.
    /// </summary>
    private async Task<int> FetchWebsiteLogosAsync(
        AgentJobDb db,
        IReadOnlyList<Listing> listings,
        Dictionary<string, CompanyLogo> cache,
        DateTimeOffset now,
        List<ScanIssue>? issues,
        Func<string, Task>? reportStage,
        CancellationToken cancellationToken,
        bool thorough = false,
        LookupBudget? websiteBudget = null)
    {
        if (websites is null) return 0;
        var pending = new Dictionary<string, (string Company, string Site, string ApplyUrl, List<Listing> Listings)>(StringComparer.Ordinal);
        foreach (var listing in listings)
        {
            if (!string.IsNullOrWhiteSpace(listing.CompanyLogo)) continue;
            var key = CompanyKey(listing.Company);
            if (key.Length == 0) continue;
            // A manual refresh ignores the two-week memory so a stale empty result is looked at
            // again (the logo rules improve over time).
            if (!thorough && cache.TryGetValue(key, out var row) && row.LogoUrl.Length == 0 &&
                row.Source == WebsiteLogoSource && now - row.CheckedAt < EmptyCheckAge) continue;
            // Every listing of the company gets the picture; one of them only has to point at the
            // employer's own website or at the application page on its ATS portal.
            var site = CompanyWebsiteLogoClient.CompanySiteFor(listing);
            var applyUrl = CompanyWebsiteLogoClient.ApplyPageFor(listing);
            if (!pending.TryGetValue(key, out var entry)) entry = (listing.Company ?? "", "", "", []);
            if (entry.Site.Length == 0 && site is not null) entry.Site = site;
            if (entry.ApplyUrl.Length == 0 && applyUrl is not null) entry.ApplyUrl = applyUrl;
            entry.Listings.Add(listing);
            pending[key] = entry;
        }
        var targets = pending.Where(pair => pair.Value.Site.Length > 0 || pair.Value.ApplyUrl.Length > 0)
            .OrderBy(pair => pair.Value.Listings.Count)
            .ToList();
        if (targets.Count == 0) return 0;

        // A manual refresh may look further than a scan: five times the requests and time.
        var scale = thorough ? 5 : 1;
        var websitePages = websiteBudget ?? new LookupBudget(
            Math.Max(0, options?.Value.WebsiteLogoRequestsPerRun ?? 80) * scale,
            TimeSpan.FromSeconds(Math.Max(0, options?.Value.WebsiteLogoBudgetSeconds ?? 45) * scale),
            time);
        var started = time.GetUtcNow();
        var requests = 0;
        var updated = 0;
        var done = 0;
        foreach (var (key, entry) in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (websitePages.OutOfTime)
            {
                if (!websitePages.Reported)
                {
                    websitePages.Reported = true;
                    issues?.Add(new ScanIssue("info", null, null,
                        $"Stopped looking up company pictures after {websitePages.Window.TotalSeconds:0} s; the rest is filled in on the next scan."));
                }
                break;
            }
            if (!websitePages.TryUse()) break;
            if (reportStage is not null)
                await reportStage($"Looking up company pictures ({++done} of {targets.Count})");
            requests++;
            string? logo = null;
            var site = entry.Site;
            try
            {
                // The employer's own website carries the cleanest picture; the application page
                // on an ATS portal is the fallback when the board recorded no company website.
                // Only a real company site may fall back to the favicon services: a portal host
                // would otherwise put the ATS logo on the job card.
                if (site.Length > 0) logo = await websites.FindAsync(site, cancellationToken);
                if (logo is null && entry.ApplyUrl.Length > 0)
                {
                    var info = await websites.ReadApplyPageAsync(entry.ApplyUrl, cancellationToken);
                    logo = info?.Logo;
                    if (logo is null && CompanyWebsiteLogoClient.DomainFrom(info?.CompanyWebsite) is { } host)
                    {
                        // The posting names the employer website in its structured data: read the
                        // site icon there instead of giving up on the picture.
                        site = host;
                        logo = await websites.FindAsync(host, cancellationToken);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                logger.LogDebug("Company picture lookup for {Company} failed: {Error}", entry.Company, error.Message);
            }
            var row = cache.TryGetValue(key, out var existing) ? existing : null;
            if (row is null)
            {
                row = new CompanyLogo { Key = key, Company = entry.Company };
                db.CompanyLogos.Add(row);
                cache[key] = row;
            }
            row.Source = WebsiteLogoSource;
            row.CheckedAt = time.GetUtcNow();
            if (logo is null) continue;
            row.LogoUrl = logo;
            foreach (var listing in entry.Listings)
            {
                if (!string.IsNullOrWhiteSpace(listing.CompanyLogo)) continue;
                listing.CompanyLogo = logo;
                updated++;
            }
            logger.LogInformation("Company picture for {Company} read from {Source}",
                entry.Company, site.Length > 0 ? site : entry.ApplyUrl);
        }
        if (updated > 0)
            logger.LogInformation("Company website lookup applied {Applied} logo(s) from {Requests} website(s)", updated, requests);
        return updated;
    }

    /// <summary>
    /// Runs the logo steps for one workspace outside a scan (manual refresh). Returns how many
    /// listings got a logo.
    /// </summary>
    public async Task<int> RefreshWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var listings = await db.Listings.Where(l => l.WorkspaceId == workspaceId).ToListAsync(cancellationToken);
        var before = listings.Count(l => !string.IsNullOrWhiteSpace(l.CompanyLogo));
        var issues = new List<ScanIssue>();
        await FetchMissingLogosAsync(db, listings, issues, null, cancellationToken, thorough: true);
        await db.SaveChangesAsync(cancellationToken);
        return listings.Count(l => !string.IsNullOrWhiteSpace(l.CompanyLogo)) - before;
    }
}
