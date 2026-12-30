using System.Globalization;
using System.Text;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.CoverLetters;
using AgentJob.Api.Features.Workspaces;
using AgentJob.Api.Features.Dtos;
using Microsoft.EntityFrameworkCore;

namespace AgentJob.Api.Features.Listings;

public sealed record ListingQuery
{
    public string Status { get; init; } = "active";
    public string ApplicationState { get; init; } = "all";
    public int? MinScore { get; init; }
    public string? Q { get; init; }
    public string Sort { get; init; } = "score";
    public int Take { get; init; } = 200;
    public int Skip { get; init; }
    public bool? Starred { get; init; }
}

public sealed record ExportFile(string FileName, string ContentType, string Content);

public sealed class ListingService(
    IDbContextFactory<AgentJobDb> dbFactory,
    TimeProvider time,
    LinkedInJobPageClient? linkedInPages = null,
    DescriptionHealService? descriptions = null,
    ApplyUrlResolver? applyUrls = null)
{
    private const int MaxCoverLetterLength = 20000;

    public async Task<ListingPageDto> ListAsync(Guid workspaceId, ListingQuery query, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workspaceId, cancellationToken)
            ?? throw new NotFoundException("Workspace not found.");
        var profile = WorkspaceJson.ReadProfile(workspace.ProfileJson);
        var options = WorkspaceJson.ReadSourceOptions(workspace.SourceOptionsJson);
        var tracked = db.Listings.AsNoTracking()
            .Where(l => l.WorkspaceId == workspaceId)
            .ForWorkspace(options, time.GetUtcNow());

        var rows = await tracked
            .Select(l => new ListingStatRow(l.Id, l.Status, l.Score, l.Excluded, l.Eligibility))
            .ToListAsync(cancellationToken);
        var counts = new ListingCountsDto(
            rows.Count,
            rows.Count(row => row.Status == ListingStatuses.New),
            rows.Count(row => row.Status == ListingStatuses.Shortlisted),
            rows.Count(row => row.Status == ListingStatuses.Applied),
            rows.Count(row => row.Status == ListingStatuses.Interview),
            rows.Count(row => row.Status == ListingStatuses.Rejected),
            rows.Count(row => row.Status == ListingStatuses.Dismissed),
            rows.Count(row => !row.Excluded && row.Eligibility != "mismatch" && row.Score >= profile.MinScore &&
                ListingStatuses.IsActive(row.Status)));

        var attempts = await db.ApplicationAttempts.AsNoTracking()
            .Where(a => a.WorkspaceId == workspaceId)
            .OrderByDescending(a => a.CreatedAt)
            .Select(a => new { a.ListingId, a.Status })
            .ToListAsync(cancellationToken);
        var latestAttempt = new Dictionary<Guid, string>();
        foreach (var attempt in attempts) latestAttempt.TryAdd(attempt.ListingId, attempt.Status);

        var states = rows.ToDictionary(row => row.Id, row => ApplicationStateOf(row.Id, row.Status, latestAttempt));
        var activeRows = rows.Where(row => row.Status != ListingStatuses.Dismissed && row.Status != ListingStatuses.Rejected).ToList();
        var applicationCounts = new ApplicationStateCountsDto(
            activeRows.Count(row => states[row.Id] == "none"),
            activeRows.Count(row => states[row.Id] == "none"),
            activeRows.Count(row => states[row.Id] == "running"),
            activeRows.Count(row => states[row.Id] == "needs_you"),
            activeRows.Count(row => states[row.Id] == "applied"),
            activeRows.Count(row => states[row.Id] == "failed"),
            // Cancelled attempts are reported inside the single "Failed" section.
            0);

        // Applications are submitted manually with the autofill extension, so the feed filters
        // by the candidate's own stage on the listing (new -> shortlisted -> applied -> interview -> closed).
        var requestedState = (query.ApplicationState ?? "all").Trim().ToLowerInvariant();
        if (requestedState is "open" or "none") requestedState = "all";
        if (requestedState == "cancelled") requestedState = "failed";
        if (requestedState is not ("all" or "new" or "shortlisted" or "applied" or "interview" or "rejected" or "dismissed" or "running" or "needs_you" or "failed"))
            throw new ValidationProblemException("Application stage filter must be all or one of new, shortlisted, applied, interview, rejected, dismissed.");

        // Rejected and dismissed are closed stages, so they must not be pre-hidden by the default active filter.
        var filterQuery = requestedState is "rejected" or "dismissed" ? query with { Status = "all" } : query;
        var filtered = ApplyFilter(tracked, filterQuery);
        switch (requestedState)
        {
            case "all":
                // Default action list: jobs still open to apply to.
                filtered = filtered.Where(l => l.Status == ListingStatuses.New || l.Status == ListingStatuses.Shortlisted);
                break;
            case "new":
            case "shortlisted":
            case "applied":
            case "interview":
            case "rejected":
            case "dismissed":
                filtered = filtered.Where(l => l.Status == requestedState);
                break;
            default:
                // Legacy automated-application states stay queryable for old links.
                var matchingIds = rows.Where(row => states[row.Id] == requestedState).Select(row => row.Id).ToList();
                filtered = filtered.Where(l => matchingIds.Contains(l.Id));
                break;
        }
        var total = await filtered.CountAsync(cancellationToken);
        var ordered = Order(filtered, query.Sort);
        var take = Math.Clamp(query.Take <= 0 ? 200 : query.Take, 1, 500);
        var skip = Math.Max(0, query.Skip);
        var items = await ordered.Skip(skip).Take(take).ToListAsync(cancellationToken);
        return new ListingPageDto(items.Select(DtoMapper.MapSummary).ToList(), total, counts, applicationCounts);
    }

    private static string ApplicationStateOf(Guid listingId, string listingStatus, IReadOnlyDictionary<Guid, string> latestAttempt)
    {
        if (latestAttempt.TryGetValue(listingId, out var attemptStatus)) return NormalizeAttemptState(attemptStatus);
        return string.Equals(listingStatus, ListingStatuses.Applied, StringComparison.OrdinalIgnoreCase) ? "applied" : "none";
    }

    private static string NormalizeAttemptState(string? attemptStatus) => (attemptStatus ?? "").Trim().ToLowerInvariant() switch
    {
        "queued" or "opening" or "submit_requested" or "submitting" => "running",
        "needs_user" or "needs_input" or "ready" => "needs_you",
        "submitted" => "applied",
        // Cancelled attempts share the single Failed section.
        "failed" or "cancelled" => "failed",
        _ => "none",
    };

    /// <summary>
    /// Marks the tracked listing that matches the page the browser extension is on as applied or
    /// rejected. The user submits the form manually; this only records the stage by URL so the
    /// feed reflects it.
    /// </summary>
    public async Task<AutofillMarkAppliedResultDto> MarkAppliedByUrlAsync(
        string? url,
        string? status = null,
        CancellationToken cancellationToken = default)
    {
        var targetStatus = string.Equals(status, ListingStatuses.Rejected, StringComparison.OrdinalIgnoreCase)
            ? ListingStatuses.Rejected
            : ListingStatuses.Applied;
        var doneLabel = targetStatus == ListingStatuses.Rejected ? "rejected" : "applied";
        var raw = (url ?? "").Trim();
        if (raw.Length == 0 || !Uri.TryCreate(raw, UriKind.Absolute, out var target) ||
            (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps))
            return new AutofillMarkAppliedResultDto(false, null, null, null, null, null, "Open a job posting page first.");
        var host = target.Host.ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];
        var targetFull = NormalizeUrlForMatch(raw);
        var targetBase = BaseUrlForMatch(targetFull);
        if (targetFull is null) return new AutofillMarkAppliedResultDto(false, null, null, null, null, null, "This page has no usable URL.");

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var candidates = await db.Listings
            .Where(l => l.JobUrl.Contains(host) || (l.DirectUrl != null && l.DirectUrl.Contains(host)))
            .Join(db.Workspaces, l => l.WorkspaceId, w => w.Id, (l, w) => new
            {
                l.Id,
                l.WorkspaceId,
                l.Title,
                l.Company,
                l.JobUrl,
                l.DirectUrl,
                l.Status,
                WorkspaceUpdated = w.UpdatedAt,
            })
            .ToListAsync(cancellationToken);
        var ordered = candidates.OrderByDescending(c => c.WorkspaceUpdated).ToList();
        var match =
            ordered.FirstOrDefault(c => NormalizeUrlForMatch(c.JobUrl) == targetFull || NormalizeUrlForMatch(c.DirectUrl) == targetFull)
            ?? ordered.FirstOrDefault(c => BaseUrlForMatch(NormalizeUrlForMatch(c.JobUrl)) == targetBase || BaseUrlForMatch(NormalizeUrlForMatch(c.DirectUrl)) == targetBase);
        if (match is null)
            return new AutofillMarkAppliedResultDto(false, null, null, null, null, null, "No tracked listing matches this page.");

        var listing = await db.Listings.FirstOrDefaultAsync(l => l.Id == match.Id, cancellationToken);
        if (listing is null)
            return new AutofillMarkAppliedResultDto(false, null, null, null, null, null, "No tracked listing matches this page.");
        if (listing.Status == targetStatus)
            return new AutofillMarkAppliedResultDto(true, listing.Id, listing.WorkspaceId, listing.Title, listing.Company, listing.Status, $"Already marked {doneLabel}.");
        if (targetStatus == ListingStatuses.Applied && listing.Status is ListingStatuses.Applied or ListingStatuses.Interview)
            return new AutofillMarkAppliedResultDto(true, listing.Id, listing.WorkspaceId, listing.Title, listing.Company, listing.Status, "Already marked applied.");

        listing.Status = targetStatus;
        if (targetStatus == ListingStatuses.Applied && string.IsNullOrWhiteSpace(listing.CoverLetter))
            await FillCoverLetterAsync(db, listing, overwrite: false, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return new AutofillMarkAppliedResultDto(true, listing.Id, listing.WorkspaceId, listing.Title, listing.Company, listing.Status, $"Marked {doneLabel}.");
    }

    /// <summary>Scheme-less, lower-cased host + path + query used to compare posting URLs.</summary>
    private static string? NormalizeUrlForMatch(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];
        var path = uri.AbsolutePath.TrimEnd('/');
        var query = uri.Query;
        if (query == "?") query = "";
        return $"{host}{path}{query}".ToLowerInvariant();
    }

    private static string? BaseUrlForMatch(string? normalized)
    {
        if (normalized is null) return null;
        var queryIndex = normalized.IndexOf('?');
        return queryIndex >= 0 ? normalized[..queryIndex] : normalized;
    }

    public async Task<ListingDetailDto> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var listing = await db.Listings.AsNoTracking().FirstOrDefaultAsync(l => l.Id == id, cancellationToken)
            ?? throw new NotFoundException("Listing not found.");
        return DtoMapper.MapDetail(listing);
    }

    /// <summary>
    /// Reads the public LinkedIn job page again and applies what it shows: structured description,
    /// applicant count, posting age, criteria and logo. Used by the reader's refresh button for
    /// listings whose description arrived flattened from the board record. Listings from
    /// other boards take the structured posting text from their application page instead.
    /// </summary>
    public async Task<ListingDetailDto> RefreshDetailsAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var listing = await db.Listings.FirstOrDefaultAsync(l => l.Id == id, cancellationToken)
            ?? throw new NotFoundException("Listing not found.");
        var jobId = LinkedInJobPageClient.JobIdFrom(listing);
        if (jobId is null || linkedInPages is null)
        {
            var text = descriptions is null ? null : await descriptions.ReadAsync(listing, cancellationToken);
            if (text is null)
                throw new ValidationProblemException("This listing has no readable posting page.");
            listing.Description = text;
            await db.SaveChangesAsync(cancellationToken);
            return DtoMapper.MapDetail(listing);
        }
        var result = await linkedInPages.FetchAsync(jobId, cancellationToken);
        if (result.Status != LinkedInPageStatus.Ok || result.Data is null)
        {
            var reason = result.Status switch
            {
                LinkedInPageStatus.RateLimited => "LinkedIn is rate limiting page reads right now. Try again in a few minutes.",
                LinkedInPageStatus.NotFound => "LinkedIn did not return a readable page for this listing.",
                _ => "The LinkedIn page could not be read: " + (result.Error ?? "unknown error"),
            };
            throw new ValidationProblemException(reason);
        }
        LinkedInPageMapping.Apply(listing, result.Data, includeDescription: true);
        await db.SaveChangesAsync(cancellationToken);
        return DtoMapper.MapDetail(listing);
    }

    /// <summary>
    /// The page the Apply button opens for a listing: the employer's own posting when it is known,
    /// otherwise it is looked up once on the employer website and stored. Falls back to the board
    /// link when no employer page can be found.
    /// </summary>
    public async Task<string> ResolveApplyUrlAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var listing = await db.Listings.FirstOrDefaultAsync(l => l.Id == id, cancellationToken)
            ?? throw new NotFoundException("Listing not found.");
        if (!string.IsNullOrWhiteSpace(listing.DirectUrl)) return listing.DirectUrl;
        if (applyUrls is not null && CompanyWebsiteLogoClient.ApplyPageFor(listing) is null)
        {
            // The user is asking for this posting right now, so an earlier pass that found
            // nothing does not count as final.
            listing.ApplyUrlCheckedAt = null;
            // A lookup for an apply click has to answer quickly, so it gets a small budget; the
            // search step needs a browser page load, so the window holds a few seconds more.
            var budget = new LookupBudget(20, TimeSpan.FromSeconds(25), time);
            await applyUrls.FillAsync([listing], budget, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        return string.IsNullOrWhiteSpace(listing.DirectUrl) ? listing.JobUrl : listing.DirectUrl;
    }

    public async Task<ListingDetailDto> UpdateAsync(Guid id, UpdateListingRequest request, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var listing = await db.Listings.FirstOrDefaultAsync(l => l.Id == id, cancellationToken)
            ?? throw new NotFoundException("Listing not found.");
        if (request.Status is not null)
        {
            var status = request.Status.Trim().ToLowerInvariant();
            if (!ListingStatuses.IsValid(status))
                throw new ValidationProblemException($"Status must be one of {string.Join(", ", ListingStatuses.All)}.");
            listing.Status = status;
            if (status == ListingStatuses.Applied && string.IsNullOrWhiteSpace(listing.CoverLetter))
                await FillCoverLetterAsync(db, listing, overwrite: false, cancellationToken);
        }
        if (request.Starred is not null) listing.Starred = request.Starred.Value;
        if (request.Notes is not null)
        {
            var notes = request.Notes.Trim();
            if (notes.Length > 4000) throw new ValidationProblemException("Notes can be at most 4000 characters.");
            listing.Notes = notes;
        }
        if (request.CoverLetter is not null)
        {
            var coverLetter = request.CoverLetter.Trim();
            if (coverLetter.Length > MaxCoverLetterLength)
                throw new ValidationProblemException($"A cover letter can be at most {MaxCoverLetterLength} characters.");
            listing.CoverLetter = coverLetter;
            listing.CoverLetterUpdatedAt = time.GetUtcNow();
        }
        await db.SaveChangesAsync(cancellationToken);
        return DtoMapper.MapDetail(listing);
    }

    public async Task<ListingDetailDto> GenerateCoverLetterAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var listing = await db.Listings.FirstOrDefaultAsync(l => l.Id == id, cancellationToken)
            ?? throw new NotFoundException("Listing not found.");
        await FillCoverLetterAsync(db, listing, overwrite: true, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return DtoMapper.MapDetail(listing);
    }

    public async Task<CoverLetterFileDto> CoverLetterPdfAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var listing = await db.Listings.FirstOrDefaultAsync(l => l.Id == id, cancellationToken)
            ?? throw new NotFoundException("Listing not found.");
        if (string.IsNullOrWhiteSpace(listing.CoverLetter))
        {
            await FillCoverLetterAsync(db, listing, overwrite: false, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        var bytes = SimplePdfWriter.Render(listing.CoverLetter);
        var slug = new string(listing.Company.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');
        if (slug.Length == 0) slug = "company";
        if (slug.Length > 40) slug = slug[..40];
        return new CoverLetterFileDto($"cover-letter-{slug}.pdf", bytes);
    }

    private async Task FillCoverLetterAsync(
        AgentJobDb db,
        Listing listing,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        if (!overwrite && !string.IsNullOrWhiteSpace(listing.CoverLetter)) return;
        var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == listing.WorkspaceId, cancellationToken);
        if (workspace is null) return;
        var profile = WorkspaceJson.ReadProfile(workspace.ProfileJson);
        var today = DateOnly.FromDateTime(time.GetLocalNow().Date);
        listing.CoverLetter = CoverLetterGenerator.Generate(listing, workspace, profile, WorkspaceResume.ForAi(workspace), today);
        listing.CoverLetterUpdatedAt = time.GetUtcNow();
    }

    public async Task<ExportFile> ExportAsync(Guid workspaceId, string format, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workspaceId, cancellationToken)
            ?? throw new NotFoundException("Workspace not found.");
        var options = WorkspaceJson.ReadSourceOptions(workspace.SourceOptionsJson);
        var listings = await Order(
                db.Listings.AsNoTracking()
                    .Where(l => l.WorkspaceId == workspaceId)
                    .ForWorkspace(options, time.GetUtcNow()),
                "score")
            .ToListAsync(cancellationToken);
        var stamp = time.GetUtcNow().ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
        var slug = new string(workspace.Title.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');
        if (slug.Length == 0) slug = "workspace";
        if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
        {
            var payload = listings.Select(DtoMapper.MapDetail).ToList();
            return new ExportFile($"autojob-{slug}-{stamp}.json", "application/json", WorkspaceJson.Write(payload));
        }
        if (!format.Equals("csv", StringComparison.OrdinalIgnoreCase))
            throw new ValidationProblemException("Format must be csv or json.");
        var csv = new StringBuilder();
        csv.AppendLine("score,status,title,company,location,posted_date,is_remote,job_type,salary_min,salary_max,salary_currency,source,url,direct_url,first_seen");
        foreach (var listing in listings)
        {
            csv.Append(Csv(listing.Score.ToString(CultureInfo.InvariantCulture))).Append(',');
            csv.Append(Csv(listing.Status)).Append(',');
            csv.Append(Csv(listing.Title)).Append(',');
            csv.Append(Csv(listing.Company)).Append(',');
            csv.Append(Csv(listing.Location)).Append(',');
            csv.Append(Csv(listing.PostedDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "")).Append(',');
            csv.Append(Csv(listing.IsRemote ? "yes" : "no")).Append(',');
            csv.Append(Csv(listing.JobType ?? "")).Append(',');
            csv.Append(Csv(listing.SalaryMin?.ToString("0.##", CultureInfo.InvariantCulture) ?? "")).Append(',');
            csv.Append(Csv(listing.SalaryMax?.ToString("0.##", CultureInfo.InvariantCulture) ?? "")).Append(',');
            csv.Append(Csv(listing.SalaryCurrency ?? "")).Append(',');
            csv.Append(Csv(listing.Source)).Append(',');
            csv.Append(Csv(listing.JobUrl)).Append(',');
            csv.Append(Csv(listing.DirectUrl ?? "")).Append(',');
            csv.Append(Csv(listing.FirstSeenAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)));
            csv.AppendLine();
        }
        return new ExportFile($"autojob-{slug}-{stamp}.csv", "text/csv", csv.ToString());
    }

    private static IQueryable<Listing> ApplyFilter(IQueryable<Listing> source, ListingQuery query)
    {
        var status = (query.Status ?? "active").Trim().ToLowerInvariant();
        source = status switch
        {
            "active" => source.Where(l => l.Status != ListingStatuses.Dismissed && l.Status != ListingStatuses.Rejected),
            "all" => source,
            _ when ListingStatuses.IsValid(status) => source.Where(l => l.Status == status),
            _ => throw new ValidationProblemException($"Status filter must be active, all or one of {string.Join(", ", ListingStatuses.All)}."),
        };
        if (query.MinScore is not null) source = source.Where(l => l.Score >= query.MinScore.Value);
        if (query.Starred is not null) source = source.Where(l => l.Starred == query.Starred.Value);
        if (!string.IsNullOrWhiteSpace(query.Q))
        {
            var pattern = "%" + EscapeLike(query.Q.Trim().ToLowerInvariant()) + "%";
            source = source.Where(l =>
                EF.Functions.Like(l.Title.ToLower(), pattern) ||
                EF.Functions.Like(l.Company.ToLower(), pattern) ||
                EF.Functions.Like(l.Location.ToLower(), pattern));
        }
        return source;
    }

    private static IQueryable<Listing> Order(IQueryable<Listing> source, string sort) => sort?.Trim().ToLowerInvariant() switch
    {
        "date" => source.OrderByDescending(l => l.PostedDate).ThenByDescending(l => l.Score),
        "company" => source.OrderBy(l => l.Company).ThenByDescending(l => l.Score),
        "newest" => source.OrderByDescending(l => l.FirstSeenAt),
        _ => source.OrderByDescending(l => l.Score).ThenByDescending(l => l.PostedDate).ThenByDescending(l => l.FirstSeenAt),
    };

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static string Csv(string value)
    {
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }

    private sealed record ListingStatRow(Guid Id, string Status, int Score, bool Excluded, string Eligibility);
}
