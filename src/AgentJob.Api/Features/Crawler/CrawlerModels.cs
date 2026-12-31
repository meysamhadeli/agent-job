namespace AgentJob.Api.Features.Crawler;

/// <summary>What a crawler reports about itself on the health check.</summary>
public sealed record CrawlerInfo(string Name, string Version);

/// <summary>A crawler call failed before a board could answer.</summary>
public class CrawlerException(string message) : Exception(message);

public interface ICrawlerSearchProvider
{
    Task<CrawlerInfo> PingAsync(CancellationToken cancellationToken = default);
    Task<CrawlerSearchResponse> SearchAsync(CrawlerSearchRequest request, CancellationToken cancellationToken = default);
    Task<CrawlerDetailsResponse> GetDetailsAsync(
        string searchId,
        IReadOnlyList<string> jobIds,
        CancellationToken cancellationToken = default);
}

public sealed record CrawlerSearchRequest
{
    public string SearchTerm { get; init; } = "";
    public string? Location { get; init; }
    public List<string> Sites { get; init; } = ["linkedin"];
    public int ResultsWanted { get; init; } = 25;
    public int Offset { get; init; }
    /// <summary>
    /// How many results the whole term still wants, so a board whose one request delivers more
    /// than one batch (LinkedIn's public search page answers 60 cards) can hand them all over.
    /// 0 means only <see cref="ResultsWanted"/>.
    /// </summary>
    public int MaxResults { get; init; }
    public int? HoursOld { get; init; }
    public bool RemoteOnly { get; init; }
    public bool EasyApplyOnly { get; init; }
    public string? JobType { get; init; }
    public string IndeedCountry { get; init; } = "usa";
    public bool FetchDescriptions { get; init; }
}

public sealed record CrawlerSearchResponse(
    string SearchId,
    Dictionary<string, int> Counts,
    List<CrawlerJob> Jobs,
    Dictionary<string, string> Errors,
    Dictionary<string, List<string>> Warnings)
{
    /// <summary>
    /// True when <see cref="Jobs"/> holds every record the search collected, so no detail read
    /// is needed for the batch.
    /// </summary>
    public bool Complete { get; init; }
}

public sealed record CrawlerDetailsResponse(List<CrawlerJob> Jobs, List<string> NotFound);

public sealed record CrawlerJob
{
    public string Id { get; init; } = "";
    public string Site { get; init; } = "";
    public string JobUrl { get; init; } = "";
    public string? JobUrlDirect { get; init; }
    public string Title { get; init; } = "";
    public string Company { get; init; } = "";
    public string? Location { get; init; }
    public DateOnly? DatePosted { get; init; }
    public string? DatePostedText { get; init; }
    public string? JobType { get; init; }
    public bool IsRemote { get; init; }
    public string? JobLevel { get; init; }
    public string? JobFunction { get; init; }
    public string? Description { get; init; }
    public string? Emails { get; init; }
    public string? Skills { get; init; }
    public string? CompanyUrl { get; init; }
    public string? CompanyIndustry { get; init; }
    public string? CompanyLogo { get; init; }
    public string? SalarySource { get; init; }
    public string? SalaryInterval { get; init; }
    public decimal? SalaryMin { get; init; }
    public decimal? SalaryMax { get; init; }
    public string? SalaryCurrency { get; init; }
    public string? WorkFromHomeType { get; init; }
    public string? ExperienceRange { get; init; }
    public string? ListingType { get; init; }
    public string? CompanyUrlDirect { get; init; }
    public string? CompanyAddresses { get; init; }
    public string? CompanyNumEmployees { get; init; }
    public string? CompanyRevenue { get; init; }
    public string? CompanyDescription { get; init; }
    public decimal? CompanyRating { get; init; }
    public int? CompanyReviewsCount { get; init; }
    public int? VacancyCount { get; init; }
    /// <summary>True when the posting applies on the board itself, false when it links to the employer.</summary>
    public bool? EasyApply { get; init; }
    public string RawJson { get; init; } = "{}";
}
