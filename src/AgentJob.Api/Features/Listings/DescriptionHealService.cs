using System.Collections.Concurrent;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Common;
using Microsoft.EntityFrameworkCore;

namespace AgentJob.Api.Features.Listings;

/// <summary>
/// Replaces run-on board descriptions with the structured posting text of the application page.
/// Some board records glue the whole posting into one line for Indeed and
/// Glassdoor records, so the reader cannot show headings or bullets; the ATS page behind the
/// listing still carries the posting as HTML (schema.org JobPosting), which the reader renders
/// the same clean way LinkedIn postings are rendered.
/// </summary>
public sealed class DescriptionHealService(
    IDbContextFactory<AgentJobDb> dbFactory,
    JobPostingPageClient pages,
    TimeProvider time,
    ILogger<DescriptionHealService> logger)
{
    /// <summary>How long a page that had no readable posting is not asked about again.</summary>
    private static readonly TimeSpan MissAge = TimeSpan.FromHours(12);

    private readonly ConcurrentDictionary<string, DateTimeOffset> misses = new(StringComparer.Ordinal);

    /// <summary>True when the description has no paragraph, heading or list structure to show.</summary>
    public static bool IsFlat(string? text) =>
        !string.IsNullOrWhiteSpace(text) && !text.Contains('\n') && !text.Contains('•') && !text.Contains("##");

    /// <summary>
    /// The page that carries the posting as HTML: the employer's or ATS URL, never the board
    /// page itself (Indeed and LinkedIn build their pages from script data, not from HTML).
    /// </summary>
    public static string? PostingPageUrl(Listing listing) => CompanyWebsiteLogoClient.ApplyPageFor(listing);

    /// <summary>
    /// Reads the structured posting text for one listing.
    /// </summary>
    public async Task<string?> ReadAsync(Listing listing, CancellationToken cancellationToken = default)
    {
        var url = PostingPageUrl(listing);
        if (url is null) return null;
        var text = await pages.ReadDescriptionAsync(url, cancellationToken);
        if (text is null) misses[url] = time.GetUtcNow();
        return text;
    }

    /// <summary>
    /// Heals every flat description of the listings, reading each posting page once and sharing
    /// the result between listings that point at the same page. Returns the number of listings
    /// whose description was replaced.
    /// </summary>
    public async Task<int> HealListingsAsync(
        IReadOnlyList<Listing> listings,
        int maxPages = 200,
        TimeSpan? budget = null,
        bool thorough = false,
        CancellationToken cancellationToken = default,
        LookupBudget? pagesBudget = null)
    {
        var targets = listings
            .Where(listing => IsFlat(listing.Description) && listing.Description.Length >= 200)
            .Select(listing => (Listing: listing, Url: PostingPageUrl(listing)))
            .Where(item => item.Url is not null)
            .OrderByDescending(item => item.Listing.Score)
            .ThenByDescending(item => item.Listing.PostedDate)
            .ToList();
        if (targets.Count == 0) return 0;
        if (pagesBudget is not null && (pagesBudget.Limit == 0 || pagesBudget.Exhausted)) return 0;

        var started = time.GetUtcNow();
        var now = started;
        var urls = targets
            .Select(item => item.Url!)
            .Where(url => thorough ||
                !misses.TryGetValue(url, out var missed) || now - missed >= MissAge)
            .Distinct(StringComparer.Ordinal)
            .Take(Math.Max(1, pagesBudget is null ? maxPages : pagesBudget.Limit))
            .ToList();
        if (urls.Count == 0) return 0;

        var results = new ConcurrentDictionary<string, string?>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(
            urls,
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = cancellationToken },
            async (url, token) =>
            {
                if (pagesBudget is not null)
                {
                    if (!pagesBudget.TryUse()) return;
                }
                else if (budget is { } limit && time.GetUtcNow() - started >= limit) return;
                var text = await pages.ReadDescriptionAsync(url, token);
                if (text is null)
                {
                    misses[url] = time.GetUtcNow();
                    return;
                }
                results[url] = text;
            });

        var updated = 0;
        foreach (var (listing, url) in targets)
        {
            if (url is null || !results.TryGetValue(url, out var text) || text is null) continue;
            if (text.Length < listing.Description.Length * 0.6) continue;
            listing.Description = text;
            updated++;
        }
        if (updated > 0)
            logger.LogInformation(
                "Posting pages gave {Updated} listing(s) a structured description ({Pages} page(s) read)",
                updated, results.Count);
        return updated;
    }

    /// <summary>
    /// Heals the flat descriptions of one workspace. Runs without a scan, used by the settings
    /// action that repairs an existing feed.
    /// </summary>
    public async Task<int> HealWorkspaceAsync(
        Guid workspaceId,
        int maxPages = 200,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var listings = await db.Listings
            .Where(listing => listing.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);
        var updated = await HealListingsAsync(listings, maxPages, cancellationToken: cancellationToken);
        if (updated == 0) return 0;
        await db.SaveChangesAsync(cancellationToken);
        return updated;
    }
}
