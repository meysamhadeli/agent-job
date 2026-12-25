using System.Text;
using AgentJob.Api.Data;
using AgentJob.Api.JobSpy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentJob.Api.Features.Listings;

/// <summary>
/// Keeps the company picture on every job card. Board previews rarely include the logo, so the
/// service:
/// 1. shares a logo already stored for a company with every listing of that company (all boards),
/// 2. reads the public LinkedIn company page once per company that has a LinkedIn link,
/// 3. lets the scan read LinkedIn job pages for what is still missing (see ScanService).
/// Learned logos are cached in the database by normalized company name so they survive across
/// scans and do not need another request.
/// </summary>
public sealed class CompanyLogoService(
    IDbContextFactory<AgentJobDb> dbFactory,
    LinkedInJobPageClient pages,
    TimeProvider time,
    ILogger<CompanyLogoService> logger,
    IOptions<JobSpyOptions>? options = null)
{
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
        var row = await db.CompanyLogos.FirstOrDefaultAsync(item => item.Key == key, cancellationToken);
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
        CancellationToken cancellationToken = default)
    {
        var applied = await ApplyKnownLogosAsync(db, listings, cancellationToken);
        var now = time.GetUtcNow();
        var cache = await db.CompanyLogos.ToDictionaryAsync(row => row.Key, StringComparer.Ordinal, cancellationToken);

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
        if (targets.Count == 0) return applied;

        var delay = TimeSpan.FromMilliseconds(Math.Max(0, options?.Value.LinkedInPageDelayMilliseconds ?? 0));
        var retryDelay = TimeSpan.FromSeconds(Math.Max(0, options?.Value.RateLimitRetryDelaySeconds ?? 0));
        var maxRetries = Math.Max(0, options?.Value.RateLimitRetryCount ?? 0);
        var maxRequests = Math.Max(0, options?.Value.LinkedInLogoRequestsPerRun ?? 60);
        var budget = TimeSpan.FromSeconds(Math.Max(0, options?.Value.LinkedInLogoBudgetSeconds ?? 60));
        var started = time.GetUtcNow();
        var lastCall = DateTimeOffset.MinValue;
        var requests = 0;
        var done = 0;
        foreach (var (key, entry) in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (requests >= maxRequests) break;
            if (budget > TimeSpan.Zero && time.GetUtcNow() - started >= budget)
            {
                issues?.Add(new ScanIssue("info", "linkedin", null,
                    $"Stopped looking up company logos after {budget.TotalSeconds:0} s; the rest is filled in on the next scan."));
                break;
            }
            if (reportStage is not null)
                await reportStage($"Looking up company logos ({++done} of {targets.Count})");
            LinkedInPageResult result = new(LinkedInPageStatus.Failed, null);
            for (var attempt = 0; attempt <= maxRetries; attempt++)
            {
                if (lastCall != DateTimeOffset.MinValue)
                {
                    var wait = delay - (time.GetUtcNow() - lastCall);
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, cancellationToken);
                }
                lastCall = time.GetUtcNow();
                requests++;
                result = await pages.FetchCompanyAsync(entry.Url, cancellationToken);
                if (result.Status != LinkedInPageStatus.RateLimited) break;
                if (attempt >= maxRetries) break;
                if (retryDelay > TimeSpan.Zero)
                    await Task.Delay(TimeSpan.FromTicks(retryDelay.Ticks * (attempt + 1)), cancellationToken);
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
                issues?.Add(new ScanIssue("info", "linkedin", null,
                    $"LinkedIn stopped answering company pages ({result.Error}); remaining logos are filled in on the next scan."));
                break;
            }
        }
        logger.LogInformation(
            "Company logo lookup read {Requests} page(s), applied {Applied} logo(s) in {Elapsed:0.#} s",
            requests, applied, (time.GetUtcNow() - started).TotalSeconds);
        return applied;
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
        await FetchMissingLogosAsync(db, listings, issues, null, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return listings.Count(l => !string.IsNullOrWhiteSpace(l.CompanyLogo)) - before;
    }
}
