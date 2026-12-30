using System.Security.Cryptography;
using System.Text;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Workspaces;
using AgentJob.Api.Features.Scans;
using AgentJob.Api.Features.Scoring;
using AgentJob.Api.Features.Crawler;
using Microsoft.EntityFrameworkCore;

namespace AgentJob.Api.Features.Listings;

public static class ListingMapping
{
    public static string ExternalId(CrawlerJob job, string source)
    {
        if (!string.IsNullOrWhiteSpace(job.Id)) return Trim(job.Id, 200);
        if (!string.IsNullOrWhiteSpace(job.JobUrl)) return Trim($"{source}:{job.JobUrl.Trim()}", 400);
        var basis = $"{job.Title}|{job.Company}|{job.Location}|{job.DatePostedText}";
        return $"{source}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(basis)))[..16]}";
    }

    public static string Key(string source, string externalId) => source.ToLowerInvariant() + "|" + externalId;

    /// <summary>
    /// Role identity used to collapse the same job posted in several cities or on several boards:
    /// normalized title plus normalized company. Returns an empty string when either part is missing.
    /// </summary>
    public static string RoleKey(Listing listing) => RoleKey(listing.Title, listing.Company);

    public static string RoleKey(string? title, string? company)
    {
        var normalizedTitle = NormalizeRoleText(title);
        var normalizedCompany = NormalizeRoleText(company);
        if (normalizedTitle.Length == 0 || normalizedCompany.Length == 0) return "";
        return normalizedTitle + "|" + normalizedCompany;
    }

    /// <summary>
    /// Word-order-insensitive form of <see cref="RoleKey"/>: "SPS Softwareentwickler" and
    /// "Softwareentwickler SPS (Reflow)" describe the same role.
    /// </summary>
    public static string SortedRoleKey(Listing listing)
    {
        var title = SortedWords(listing.Title);
        var company = SortedWords(listing.Company);
        if (title.Length == 0 || company.Length == 0) return "";
        return title + "|" + company;
    }

    private static string SortedWords(string? value)
    {
        var text = NormalizeRoleText(value);
        if (text.Length == 0) return "";
        var tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Array.Sort(tokens, StringComparer.Ordinal);
        return string.Join(' ', tokens);
    }

    private static string NormalizeRoleText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = value.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var builder = new StringBuilder(text.Length);
        var depth = 0;
        foreach (var ch in text)
        {
            if (ch is '(' or '[' or '{')
            {
                depth++;
                continue;
            }
            if (ch is ')' or ']' or '}')
            {
                if (depth > 0) depth--;
                continue;
            }
            if (depth > 0) continue;
            builder.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
        }
        var tokens = builder.ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(token => !IsGenderMarker(token))
            .ToList();
        return string.Join(' ', tokens);
    }

    private static int StatusRank(string status) => status switch
    {
        "interview" => 5,
        "applied" => 4,
        "shortlisted" => 3,
        "new" => 2,
        "rejected" => 1,
        "dismissed" => 0,
        _ => 2,
    };

    /// <summary>
    /// Keeps one listing per role in the workspace. Two listings are the same role when they share
    /// the normalized title and company (e.g. the same job posted in several cities or boards), or
    /// when the company posted the same text under a slightly reworded title (near-identical
    /// description plus similar title, e.g. "Senior Full-Stack" / "Senior Backend" developer).
    /// The highest score wins, except that a listing the user already moved forward
    /// (shortlisted/applied/interview) is kept over an untouched one. Stars, notes, cover letter and
    /// AI evaluation from the removed copies are merged into the keeper, and application attempts,
    /// batches, questions and contacts that pointed at a removed copy are moved to the keeper so
    /// history is kept.
    /// </summary>
    public static async Task<List<Listing>> DeduplicateAsync(
        AgentJobDb db,
        Guid workspaceId,
        CancellationToken cancellationToken = default)
    {
        var listings = await db.Listings.Where(l => l.WorkspaceId == workspaceId).ToListAsync(cancellationToken);
        var removed = new List<Listing>();
        var candidates = listings
            .Select(listing => new DedupeCandidate(listing, SortedRoleKey(listing), NormalizeRoleText(listing.Company), TitleTokens(listing.Title), DescriptionTokens(listing.Description)))
            .Where(item => item.CompanyKey.Length > 0)
            .ToList();
        foreach (var company in candidates.GroupBy(item => item.CompanyKey, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ordered = company
                .OrderByDescending(item => StatusRank(item.Listing.Status))
                .ThenByDescending(item => item.Listing.Score)
                .ThenByDescending(item => item.Listing.PostedDate)
                .ThenByDescending(item => item.Listing.LastSeenAt)
                .ToList();
            var keepers = new List<DedupeCandidate>();
            foreach (var candidate in ordered)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var match = keepers.FirstOrDefault(keeper => SameRole(keeper, candidate));
                if (match is null)
                {
                    keepers.Add(candidate);
                    continue;
                }
                var keeper = match.Listing;
                var duplicate = candidate.Listing;
                keeper.Starred |= duplicate.Starred;
                if (string.IsNullOrWhiteSpace(keeper.Notes)) keeper.Notes = duplicate.Notes;
                if (string.IsNullOrWhiteSpace(keeper.CoverLetter))
                {
                    keeper.CoverLetter = duplicate.CoverLetter;
                    keeper.CoverLetterUpdatedAt ??= duplicate.CoverLetterUpdatedAt;
                }
                if (string.IsNullOrWhiteSpace(keeper.AiEvaluationJson) || keeper.AiEvaluationJson == "{}")
                    keeper.AiEvaluationJson = duplicate.AiEvaluationJson;
                keeper.AiEvaluatedAt ??= duplicate.AiEvaluatedAt;
                CarryOverDetails(keeper, duplicate);
                await RepointAsync(db, duplicate.Id, keeper.Id, cancellationToken);
                db.Listings.Remove(duplicate);
                removed.Add(duplicate);
            }
        }
        return removed;
    }

    /// <summary>
    /// Fills in the company picture and posting text the keeper is missing from the copy that is
    /// removed. A copy that was read in full (logo, description, salary, direct URL) must not
    /// leave the keeper with less than it had.
    /// </summary>
    private static void CarryOverDetails(Listing keeper, Listing duplicate)
    {
        if (string.IsNullOrWhiteSpace(keeper.CompanyLogo)) keeper.CompanyLogo = duplicate.CompanyLogo;
        if (string.IsNullOrWhiteSpace(keeper.Description)) keeper.Description = duplicate.Description;
        if (string.IsNullOrWhiteSpace(keeper.CompanyUrl)) keeper.CompanyUrl = duplicate.CompanyUrl;
        if (string.IsNullOrWhiteSpace(keeper.CompanyUrlDirect)) keeper.CompanyUrlDirect = duplicate.CompanyUrlDirect;
        if (string.IsNullOrWhiteSpace(keeper.CompanyIndustry)) keeper.CompanyIndustry = duplicate.CompanyIndustry;
        if (string.IsNullOrWhiteSpace(keeper.CompanyAddresses)) keeper.CompanyAddresses = duplicate.CompanyAddresses;
        if (string.IsNullOrWhiteSpace(keeper.CompanyNumEmployees)) keeper.CompanyNumEmployees = duplicate.CompanyNumEmployees;
        if (string.IsNullOrWhiteSpace(keeper.CompanyRevenue)) keeper.CompanyRevenue = duplicate.CompanyRevenue;
        if (string.IsNullOrWhiteSpace(keeper.CompanyDescription)) keeper.CompanyDescription = duplicate.CompanyDescription;
        if (keeper.CompanyRating is null) keeper.CompanyRating = duplicate.CompanyRating;
        if (keeper.CompanyReviewsCount is null) keeper.CompanyReviewsCount = duplicate.CompanyReviewsCount;
        if (string.IsNullOrWhiteSpace(keeper.JobLevel)) keeper.JobLevel = duplicate.JobLevel;
        if (string.IsNullOrWhiteSpace(keeper.JobType)) keeper.JobType = duplicate.JobType;
        if (string.IsNullOrWhiteSpace(keeper.JobFunction)) keeper.JobFunction = duplicate.JobFunction;
        if (string.IsNullOrWhiteSpace(keeper.ExperienceRange)) keeper.ExperienceRange = duplicate.ExperienceRange;
        if (string.IsNullOrWhiteSpace(keeper.ListingType)) keeper.ListingType = duplicate.ListingType;
        if (string.IsNullOrWhiteSpace(keeper.PostedText)) keeper.PostedText = duplicate.PostedText;
        if (string.IsNullOrWhiteSpace(keeper.ApplicantsText)) keeper.ApplicantsText = duplicate.ApplicantsText;
        if (keeper.ApplicantsCount is null) keeper.ApplicantsCount = duplicate.ApplicantsCount;
        if (keeper.VacancyCount is null) keeper.VacancyCount = duplicate.VacancyCount;
        if (keeper.EasyApply is null) keeper.EasyApply = duplicate.EasyApply;
        if (string.IsNullOrWhiteSpace(keeper.WorkFromHomeType)) keeper.WorkFromHomeType = duplicate.WorkFromHomeType;
        if (string.IsNullOrWhiteSpace(keeper.DirectUrl)) keeper.DirectUrl = duplicate.DirectUrl;
        if (string.IsNullOrWhiteSpace(keeper.Location)) keeper.Location = duplicate.Location;
        if (string.IsNullOrWhiteSpace(keeper.Emails)) keeper.Emails = duplicate.Emails;
        if (string.IsNullOrWhiteSpace(keeper.Skills)) keeper.Skills = duplicate.Skills;
        if (keeper.PostedDate is null) keeper.PostedDate = duplicate.PostedDate;
        if (keeper.SalaryMin is null) keeper.SalaryMin = duplicate.SalaryMin;
        if (keeper.SalaryMax is null) keeper.SalaryMax = duplicate.SalaryMax;
        if (string.IsNullOrWhiteSpace(keeper.SalaryCurrency)) keeper.SalaryCurrency = duplicate.SalaryCurrency;
        if (string.IsNullOrWhiteSpace(keeper.SalaryInterval)) keeper.SalaryInterval = duplicate.SalaryInterval;
        if (string.IsNullOrWhiteSpace(keeper.SalarySource)) keeper.SalarySource = duplicate.SalarySource;
        if ((string.IsNullOrWhiteSpace(keeper.RawJson) || keeper.RawJson == "{}") && !string.IsNullOrWhiteSpace(duplicate.RawJson))
            keeper.RawJson = duplicate.RawJson;
    }

    private sealed record DedupeCandidate(
        Listing Listing,
        string RoleKey,
        string CompanyKey,
        IReadOnlySet<string> TitleTokens,
        IReadOnlySet<string> DescriptionTokens);

    private static bool SameRole(DedupeCandidate keeper, DedupeCandidate candidate)
    {
        // Same company and the same normalized title: the same job, whatever the city or board.
        if (keeper.RoleKey.Length > 0 && string.Equals(keeper.RoleKey, candidate.RoleKey, StringComparison.Ordinal)) return true;
        // Same company, near-identical posting text and a similar title: one job with two wordings.
        const int MinDescriptionTokens = 40;
        if (keeper.DescriptionTokens.Count < MinDescriptionTokens || candidate.DescriptionTokens.Count < MinDescriptionTokens) return false;
        if (Jaccard(keeper.DescriptionTokens, candidate.DescriptionTokens) < 0.85) return false;
        return Jaccard(keeper.TitleTokens, candidate.TitleTokens) >= 0.5;
    }

    private static double Jaccard(IReadOnlySet<string> left, IReadOnlySet<string> right)
    {
        if (left.Count == 0 || right.Count == 0) return 0;
        var smaller = left.Count <= right.Count ? left : right;
        var larger = ReferenceEquals(smaller, left) ? right : left;
        var common = 0;
        foreach (var token in smaller)
            if (larger.Contains(token)) common++;
        return (double)common / (left.Count + right.Count - common);
    }

    private static IReadOnlySet<string> TitleTokens(string? title) =>
        Tokens(NormalizeRoleText(title));

    private static IReadOnlySet<string> DescriptionTokens(string? description)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(description)) return tokens;
        var text = description.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
            builder.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
        foreach (var token in builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length < 3 || IsGenderMarker(token)) continue;
            tokens.Add(token);
        }
        return tokens;
    }

    private static IReadOnlySet<string> Tokens(string normalizedText)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in normalizedText.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length < 2) continue;
            tokens.Add(token);
        }
        return tokens;
    }

    private static bool IsGenderMarker(string token) =>
        token is "mwd" or "mfd" or "wmd" or "fmd" or "mw" or "wm" or "mf" or "fm" or "m" or "w" or "d" or "f" or "x"
            or "all" or "genders" or "gender" or "diverse" or "divers";

    private static async Task RepointAsync(AgentJobDb db, Guid duplicateId, Guid keeperId, CancellationToken cancellationToken)
    {
        await db.ApplicationAttempts.Where(a => a.ListingId == duplicateId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(a => a.ListingId, keeperId), cancellationToken);
        await db.ApplicationQuestions.Where(q => q.ListingId == duplicateId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(q => q.ListingId, keeperId), cancellationToken);
        await db.ApplicationBatchItems.Where(i => i.ListingId == duplicateId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(i => i.ListingId, keeperId), cancellationToken);
        await db.ApplicationBatches.Where(b => b.CurrentListingId == duplicateId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(b => b.CurrentListingId, keeperId), cancellationToken);
        await db.Contacts.Where(c => c.ListingId == duplicateId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(c => c.ListingId, keeperId), cancellationToken);
    }

    /// <summary>Copies the fields of a job preview or detail record onto a listing.</summary>
    public static void Apply(Listing listing, CrawlerJob job)
    {
        if (!string.IsNullOrWhiteSpace(job.Title)) listing.Title = job.Title.Trim();
        if (!string.IsNullOrWhiteSpace(job.Company)) listing.Company = job.Company.Trim();
        if (!string.IsNullOrWhiteSpace(job.Location)) listing.Location = job.Location.Trim();
        if (!string.IsNullOrWhiteSpace(job.JobUrl)) listing.JobUrl = job.JobUrl.Trim();
        if (!string.IsNullOrWhiteSpace(job.JobUrlDirect)) listing.DirectUrl = job.JobUrlDirect.Trim();
        if (job.DatePosted is not null) listing.PostedDate = job.DatePosted;
        if (job.JobType is not null) listing.JobType = job.JobType;
        if (job.JobLevel is not null) listing.JobLevel = job.JobLevel;
        if (job.JobFunction is not null) listing.JobFunction = job.JobFunction;
        if (job.ExperienceRange is not null) listing.ExperienceRange = job.ExperienceRange;
        if (job.ListingType is not null) listing.ListingType = job.ListingType.Trim().ToLowerInvariant();
        if (job.VacancyCount is not null) listing.VacancyCount = job.VacancyCount;
        if (job.EasyApply is not null) listing.EasyApply = job.EasyApply;
        if (job.WorkFromHomeType is not null) listing.WorkFromHomeType = job.WorkFromHomeType;
        if (job.IsRemote) listing.IsRemote = true;
        if (job.SalaryMin is not null) listing.SalaryMin = job.SalaryMin;
        if (job.SalaryMax is not null) listing.SalaryMax = job.SalaryMax;
        if (job.SalaryCurrency is not null) listing.SalaryCurrency = job.SalaryCurrency;
        if (job.SalaryInterval is not null) listing.SalaryInterval = job.SalaryInterval;
        if (job.SalarySource is not null) listing.SalarySource = job.SalarySource;
        if (job.Description is not null) listing.Description = job.Description;
        if (job.Emails is not null) listing.Emails = job.Emails;
        if (job.Skills is not null) listing.Skills = job.Skills;
        if (job.CompanyUrl is not null) listing.CompanyUrl = job.CompanyUrl;
        if (job.CompanyUrlDirect is not null) listing.CompanyUrlDirect = job.CompanyUrlDirect;
        if (job.CompanyIndustry is not null) listing.CompanyIndustry = job.CompanyIndustry;
        if (job.CompanyLogo is not null) listing.CompanyLogo = job.CompanyLogo;
        if (job.CompanyAddresses is not null) listing.CompanyAddresses = job.CompanyAddresses;
        if (job.CompanyNumEmployees is not null) listing.CompanyNumEmployees = job.CompanyNumEmployees;
        if (job.CompanyRevenue is not null) listing.CompanyRevenue = job.CompanyRevenue;
        if (job.CompanyDescription is not null) listing.CompanyDescription = job.CompanyDescription;
        if (job.CompanyRating is not null) listing.CompanyRating = job.CompanyRating;
        if (job.CompanyReviewsCount is not null) listing.CompanyReviewsCount = job.CompanyReviewsCount;
        if (!string.IsNullOrWhiteSpace(job.RawJson) && job.RawJson != "{}")
            listing.RawJson = MergeRawJson(listing.RawJson, job.RawJson);
    }

    /// <summary>
    /// Merges an incoming board record into the stored raw JSON instead of replacing it. A
    /// search preview carries only a handful of fields; replacing with it would erase the
    /// description, company rating, logo or industry learned earlier from the full record.
    /// </summary>
    public static string MergeRawJson(string? existingJson, string incomingJson)
    {
        if (string.IsNullOrWhiteSpace(existingJson) || existingJson == "{}") return incomingJson;
        try
        {
            var existing = global::System.Text.Json.Nodes.JsonNode.Parse(existingJson) as global::System.Text.Json.Nodes.JsonObject;
            var incoming = global::System.Text.Json.Nodes.JsonNode.Parse(incomingJson) as global::System.Text.Json.Nodes.JsonObject;
            if (existing is null) return incomingJson;
            if (incoming is null) return existingJson;
            foreach (var property in incoming.ToList())
            {
                var value = property.Value;
                if (value is null)
                {
                    if (!existing.ContainsKey(property.Key)) existing[property.Key] = null;
                    continue;
                }
                var text = value.ToString();
                if (string.IsNullOrWhiteSpace(text) || text == "[]" || text == "{}" || text == "null")
                {
                    if (!existing.ContainsKey(property.Key)) existing[property.Key] = value.DeepClone();
                    continue;
                }
                existing[property.Key] = value.DeepClone();
            }
            return existing.ToJsonString();
        }
        catch (global::System.Text.Json.JsonException)
        {
            return incomingJson;
        }
    }

    public static ListingText ToText(Listing listing) => new(
        listing.Title,
        listing.Company,
        listing.Location,
        listing.Description,
        listing.IsRemote || string.Equals(listing.WorkFromHomeType, "remote", StringComparison.OrdinalIgnoreCase),
        listing.JobType,
        listing.JobLevel,
        listing.PostedDate,
        listing.SalaryMin,
        listing.SalaryMax,
        listing.SalaryCurrency,
        listing.Skills);

    public static void StoreScore(Listing listing, ScoreResult result)
    {
        listing.Score = result.Total;
        listing.Excluded = result.Excluded;
        listing.ExcludedBy = result.ExcludedBy;
        listing.ScoreJson = WorkspaceJson.Write(result.Lines);
        listing.Eligibility = result.Eligibility;
        listing.EligibilityReason = result.EligibilityReason;
        listing.RuleResultsJson = WorkspaceJson.Write(result.RuleResults ?? []);
    }

    public static async Task<(int Total, int StrongMatches)> RescoreAsync(
        AgentJobDb db,
        Workspace workspace,
        ScoreEngine engine,
        DateOnly today,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var profile = WorkspaceJson.ReadProfile(workspace.ProfileJson);
        var options = WorkspaceJson.ReadSourceOptions(workspace.SourceOptionsJson);
        // Same intent the scan searches: the typed keywords plus the ones in the description.
        var keywords = SearchQueryPlanner.IntentKeywords(workspace.Goal, options.Terms, profile.Roles, options.Description);
        var context = new ScoreContext(ResumeText: WorkspaceResume.ForAi(workspace), Keywords: keywords);
        var listings = await db.Listings.Where(l => l.WorkspaceId == workspace.Id).ToListAsync(cancellationToken);
        foreach (var listing in listings)
        {
            var result = engine.Score(ToText(listing), profile, today, context);
            StoreScore(listing, result);
        }
        await db.SaveChangesAsync(cancellationToken);
        var removed = await DeduplicateAsync(db, workspace.Id, cancellationToken);
        if (removed.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            var removedIds = removed.Select(listing => listing.Id).ToHashSet();
            listings = listings.Where(listing => !removedIds.Contains(listing.Id)).ToList();
        }
        var tracked = listings.Where(listing => ListingScope.IsTracked(listing.Source, listing.PostedDate, options, now)).ToList();
        var strong = tracked.Count(listing =>
            !listing.Excluded && listing.Eligibility != "mismatch" && listing.Score >= profile.MinScore &&
            ListingStatuses.IsActive(listing.Status));
        return (tracked.Count, strong);
    }

    private static string Trim(string value, int max) =>
        value.Length <= max ? value : value[..max];
}
