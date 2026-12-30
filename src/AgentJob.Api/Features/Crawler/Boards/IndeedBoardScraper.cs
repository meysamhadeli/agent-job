using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AgentJob.Api.Features.Crawler;

/// <summary>
/// Direct Indeed scraper: the GraphQL
/// endpoint with the mobile app headers, Indeed's filter objects and cursor paging. Indeed
/// supplies the full record (description, employer details, logo, rating) with the search.
/// </summary>
public sealed class IndeedBoardScraper(ICrawlerHttp http, ILogger logger) : IBoardScraper
{
    public string Site => "indeed";

    public const int JobsPerPage = 100;
    private const int DefaultDistance = 50;
    private const string ApiUrl = "https://apis.indeed.com/graphql";

    private static readonly JsonSerializerOptions QueryJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly Dictionary<string, string> PayIntervals = new(StringComparer.Ordinal)
    {
        ["HOUR"] = "hourly",
        ["DAY"] = "daily",
        ["WEEK"] = "weekly",
        ["MONTH"] = "monthly",
        ["YEAR"] = "yearly",
    };

    private const string JobSearchQuery = """
        query GetJobData {
            jobSearch(
                {what}
                {location}
                limit: {limit}
                {cursor}
                sort: RELEVANCE
                {filters}
            ) {
                pageInfo {
                    nextCursor
                }
                results {
                    job {
                        key
                        title
                        sourceEmployerName
                        dateOnIndeed
                        description {
                            html
                        }
                        location {
                            countryCode
                            admin1Code
                            city
                        }
                        compensation {
                            baseSalary {
                                unitOfWork
                                range {
                                    ... on Range { min max }
                                    ... on AtLeast { min }
                                    ... on AtMost { max }
                                    ... on Exactly { value }
                                }
                            }
                            currencyCode
                        }
                        attributes {
                            key
                        }
                        employer {
                            relativeCompanyPageUrl
                            name
                            ugcStats {
                                ratings {
                                    overallRating {
                                        value
                                        count
                                    }
                                }
                            }
                            dossier {
                                employerDetails {
                                    addresses
                                    industry
                                    employeesLocalizedLabel
                                    revenueLocalizedLabel
                                    briefDescription
                                }
                                images {
                                    squareLogoUrl
                                }
                                links {
                                    corporateWebsite
                                }
                            }
                        }
                        recruit {
                            viewJobUrl
                        }
                    }
                }
            }
        }
        """;

    public async Task<BoardScrapeResult> ScrapeAsync(CrawlerSearchRequest request, CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        string? error = null;
        var countryValue = JobBoardCountries.Normalize(request.IndeedCountry)
            ?? (string.IsNullOrWhiteSpace(request.IndeedCountry)
                ? "usa"
                : throw new BoardRequestException($"Invalid country '{request.IndeedCountry}' for Indeed"));
        var countryCode = JobBoardCountries.IndeedCode(countryValue) ?? "US";
        var domain = JobBoardCountries.IndeedSubdomain(countryValue, countryCode);
        var baseUrl = $"https://{domain}.indeed.com";
        var language = JobBoardCountries.IndeedLanguage(countryCode);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["indeed-api-key"] = "161092c2017b5bbab13edb12461a62d5a833871e7cad6d9d475304573de67ac8",
            ["accept-language"] = "en-US,en;q=0.9",
            ["user-agent"] = "Mozilla/5.0 (iPhone; CPU iPhone OS 16_6_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Mobile/15E148 Indeed App 193.1",
            ["indeed-app-info"] = "appv=193.1; appid=com.indeed.jobsearch; osv=16.6.1; os=ios; dtype=phone",
            ["indeed-co"] = countryCode,
            ["indeed-locale"] = $"{language}-{countryCode}",
        };

        var filters = BuildFilters(request, countryValue, warnings);
        var jobs = new List<CrawlerJob>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var skip = request.Offset;
        string? cursor = null;
        var page = 1;

        while (jobs.Count < request.ResultsWanted)
        {
            var query = BuildQuery(request, filters, cursor);
            var body = JsonSerializer.Serialize(new Dictionary<string, object?> { ["query"] = query }, QueryJson);
            var response = await http.SendAsync(
                new CrawlerHttpRequest(
                    HttpMethod.Post,
                    ApiUrl,
                    headers,
                    body,
                    "application/json",
                    ClearCookies: false,
                    AllowAutoRedirect: true),
                cancellationToken);
            if (response.Error is not null)
            {
                error = response.Error;
                break;
            }
            if (response.StatusCode != 200)
            {
                error = JobBoardErrors.StatusError(response.StatusCode, response.Body);
                break;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(response.Body);
            }
            catch (JsonException exception)
            {
                error = $"API error: {exception.Message}";
                break;
            }
            using (document)
            {
                var root = document.RootElement;
                var data = JobBoardJson.Child(root, "data");
                var jobSearch = JobBoardJson.Child(data, "jobSearch");
                if (jobSearch is null)
                {
                    var errors = JobBoardJson.Child(root, "errors");
                    error = $"API error: {(errors is null ? "null" : errors.Value.GetRawText())}";
                    break;
                }

                var nextCursor = JobBoardJson.String(JobBoardJson.Child(jobSearch, "pageInfo"), "nextCursor");
                var ordered = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                var order = new List<string>();
                foreach (var result in JobBoardJson.Array(jobSearch, "results"))
                {
                    var job = JobBoardJson.Child(result, "job");
                    if (job is null) continue;
                    var key = JobBoardJson.String(job, "key");
                    if (string.IsNullOrEmpty(key)) continue;
                    if (!ordered.ContainsKey(key)) order.Add(key);
                    ordered[key] = job.Value.Clone();
                }

                var newKeys = order.Where(key => !seen.Contains(key)).ToList();
                foreach (var key in order) seen.Add(key);
                cursor = nextCursor;

                var startIndex = Math.Min(skip, newKeys.Count);
                for (var index = startIndex; index < newKeys.Count; index++)
                {
                    try
                    {
                        var job = ProcessJob(ordered[newKeys[index]], request, countryValue, baseUrl);
                        if (job is null) continue;
                        // Indeed's indeedApplyScope filter also lets employer-site postings through, so
                        // the batch is cut down to the postings that really apply on Indeed itself.
                        if (request.EasyApplyOnly && job.EasyApply != true) continue;
                        jobs.Add(job);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        logger.LogDebug(exception, "Indeed job {Key} skipped", newKeys[index]);
                        warnings.Add($"skipping job: {exception.Message}");
                        continue;
                    }
                    if (jobs.Count >= request.ResultsWanted) break;
                }
                skip = Math.Max(skip - newKeys.Count, 0);
                if (newKeys.Count == 0 || string.IsNullOrEmpty(cursor)) break;
                page++;
            }
        }

        logger.LogDebug("Indeed direct scrape collected {Count} job(s) in {Pages} page(s)", jobs.Count, page);
        return new BoardScrapeResult(jobs, warnings, error);
    }

    /// <summary>Builds the Indeed GraphQL query for one search page.</summary>
    public static string BuildQuery(CrawlerSearchRequest request, string filters, string? cursor)
    {
        var what = string.IsNullOrEmpty(request.SearchTerm)
            ? ""
            : $"what: {JsonSerializer.Serialize(request.SearchTerm, QueryJson)}";
        var location = string.IsNullOrWhiteSpace(request.Location)
            ? ""
            : $"location: {{where: {JsonSerializer.Serialize(request.Location, QueryJson)}, radius: {DefaultDistance}, radiusUnit: MILES}}";
        return JobSearchQuery
            .Replace("{what}", what, StringComparison.Ordinal)
            .Replace("{location}", location, StringComparison.Ordinal)
            .Replace("{limit}", JobsPerPage.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{cursor}", string.IsNullOrEmpty(cursor) ? "" : $"cursor: \"{cursor}\"", StringComparison.Ordinal)
            .Replace("{filters}", filters, StringComparison.Ordinal);
    }

    /// <summary>Builds the Indeed filter string for a search.</summary>
    public static string BuildFilters(CrawlerSearchRequest request, string countryValue, List<string> warnings)
    {
        var filters = new List<string>();

        static string Attribute(string key, string match = "") =>
            $"{{ keyword: {{ field: \"attributes\", keys: [\"{key}\"]{match} }} }}";

        if (request.HoursOld is > 0)
            filters.Add($"{{ date: {{ field: \"dateOnIndeed\", start: \"{request.HoursOld.Value}h\" }} }}");

        var jobType = string.IsNullOrWhiteSpace(request.JobType) ? null : request.JobType.Trim().ToLowerInvariant();
        var keys = JobBoardJobTypes.IndeedKeysFor(jobType).ToList();
        if (jobType is not null && keys.Count == 0)
            warnings.Add($"job_type {jobType} isn't supported, ignoring it");
        if (jobType == "fulltime" && JobBoardCountries.IsJapan(countryValue))
            keys.Add(JobBoardJobTypes.PermanentKey);
        if (keys.Count > 1)
        {
            var anyKey = string.Join(", ", keys.Select(key => Attribute(key)));
            filters.Add($"{{ composite: {{ filters: [{anyKey}], operation: OR }} }}");
        }
        else if (keys.Count == 1)
        {
            filters.Add(Attribute(keys[0]));
        }

        if (request.RemoteOnly)
        {
            filters.Add(Attribute(JobBoardJobTypes.RemoteKey));
            filters.Add(Attribute(JobBoardJobTypes.HybridKey, ", match: MUST_NOT"));
        }
        if (request.EasyApplyOnly)
            filters.Add("{ keyword: { field: \"indeedApplyScope\", keys: [\"DESKTOP\"] } }");

        return filters.Count == 0 ? "" : $"filters: [{string.Join(", ", filters)}]";
    }

    /// <summary>Maps an Indeed job result to a CrawlerJob.</summary>
    public static CrawlerJob? ProcessJob(JsonElement raw, CrawlerSearchRequest request, string countryValue, string baseUrl)
    {
        var title = JobBoardJson.String(raw, "title");
        if (string.IsNullOrWhiteSpace(title)) throw new InvalidOperationException("no title");
        var key = JobBoardJson.String(raw, "key") ?? "";

        var descriptionElement = JobBoardJson.Child(raw, "description");
        var html = JobBoardJson.String(descriptionElement, "html");
        var (description, emails) = JobBoardText.DescriptionFields(html);

        var employer = JobBoardJson.Child(raw, "employer");
        var dossier = JobBoardJson.Child(employer, "dossier");
        var details = JobBoardJson.Child(dossier, "employerDetails");
        var companyPage = JobBoardJson.String(employer, "relativeCompanyPageUrl");
        var employerName = JobBoardJson.String(employer, "name");
        var sourceEmployerName = JobBoardJson.String(raw, "sourceEmployerName");
        var company = !string.IsNullOrWhiteSpace(employerName) ? employerName! : sourceEmployerName ?? "";

        var location = JobBoardJson.Child(raw, "location");
        var locationText = JobBoardText.IndeedLocation(
            JobBoardJson.String(location, "city"),
            JobBoardJson.String(location, "admin1Code"),
            JobBoardJson.String(location, "countryCode"));

        var recruit = JobBoardJson.Child(raw, "recruit");
        var applyUrl = JobBoardJson.String(recruit, "viewJobUrl");
        if (!string.IsNullOrWhiteSpace(applyUrl))
        {
            if (!Uri.TryCreate(applyUrl, UriKind.Absolute, out var applyUri)) applyUrl = null;
            else if (("." + applyUri.Host).EndsWith(".indeed.com", StringComparison.OrdinalIgnoreCase)) applyUrl = null;
        }
        // A posting with no employer apply link of its own is applied to on Indeed (Indeed Apply).
        var easyApply = string.IsNullOrWhiteSpace(applyUrl);

        var attributeKeys = new List<string>();
        foreach (var attribute in JobBoardJson.Array(raw, "attributes"))
        {
            var attributeKey = JobBoardJson.String(attribute, "key");
            if (!string.IsNullOrWhiteSpace(attributeKey)) attributeKeys.Add(attributeKey!);
        }
        var jobTypes = new List<string>();
        foreach (var attributeKey in attributeKeys)
        {
            var type = JobBoardJobTypes.IndeedTypeFromKey(attributeKey);
            if (attributeKey == JobBoardJobTypes.PermanentKey && JobBoardCountries.IsJapan(countryValue))
                type = "fulltime";
            if (type is not null && !jobTypes.Contains(type)) jobTypes.Add(type);
        }

        var compensation = JobBoardJson.Child(raw, "compensation");
        var baseSalary = JobBoardJson.Child(compensation, "baseSalary");
        var unitOfWork = JobBoardJson.String(baseSalary, "unitOfWork");
        string? interval = null;
        decimal? minAmount = null;
        decimal? maxAmount = null;
        string? currency = null;
        if (baseSalary is not null && unitOfWork is not null && PayIntervals.TryGetValue(unitOfWork, out var mappedInterval))
        {
            var range = JobBoardJson.Child(baseSalary, "range");
            var rangeMin = JobBoardJson.Number(range, "min");
            var rangeMax = JobBoardJson.Number(range, "max");
            var rangeValue = JobBoardJson.Number(range, "value");
            var low = rangeMin ?? rangeValue;
            var high = rangeMax ?? rangeValue;
            interval = mappedInterval;
            minAmount = low is null ? null : Math.Round(low.Value, 2);
            maxAmount = high is null ? null : Math.Round(high.Value, 2);
            currency = JobBoardJson.String(compensation, "currencyCode");
        }

        var dateOnIndeed = JobBoardJson.Long(raw, "dateOnIndeed");
        DateOnly? datePosted = null;
        if (dateOnIndeed is > 0)
        {
            try
            {
                datePosted = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(dateOnIndeed.Value / 1000).UtcDateTime);
            }
            catch (ArgumentOutOfRangeException)
            {
                datePosted = null;
            }
        }

        var isRemote = attributeKeys.Contains(JobBoardJobTypes.RemoteKey, StringComparer.Ordinal) &&
                       !attributeKeys.Contains(JobBoardJobTypes.HybridKey, StringComparer.Ordinal);

        var addresses = JobBoardJson.Array(details, "addresses").ToList();
        string? companyAddresses = null;
        if (addresses.Count > 0) companyAddresses = JobBoardJson.RawText(addresses[0]);

        var industry = JobBoardJson.String(details, "industry");
        if (!string.IsNullOrWhiteSpace(industry))
        {
            industry = JobBoardText.TitleCase(industry.Replace("Iv1", "", StringComparison.Ordinal).Replace("_", " ", StringComparison.Ordinal));
            if (industry.Length == 0) industry = null;
        }

        var rating = JobBoardJson.Child(employer, "ugcStats");
        var ratings = JobBoardJson.Child(rating, "ratings");
        var overall = JobBoardJson.Child(ratings, "overallRating");
        var ratingCount = JobBoardJson.Number(overall, "count");
        var ratingValue = JobBoardJson.Number(overall, "value");
        decimal? companyRating = ratingCount is > 0 ? ratingValue : null;
        int? reviewsCount = ratingCount is > 0 ? (int)Math.Round(ratingCount.Value) : null;

        var images = JobBoardJson.Child(dossier, "images");
        var links = JobBoardJson.Child(dossier, "links");

        return new CrawlerJob
        {
            Id = $"in-{key}",
            Site = "indeed",
            JobUrl = $"{baseUrl}/viewjob?jk={key}",
            JobUrlDirect = applyUrl,
            Title = title,
            Company = company,
            CompanyUrl = companyPage is null ? null : $"{baseUrl}{companyPage}",
            CompanyUrlDirect = JobBoardJson.String(links, "corporateWebsite"),
            Location = locationText,
            DatePosted = datePosted,
            JobType = jobTypes.Count == 0 ? null : string.Join(", ", jobTypes),
            IsRemote = isRemote,
            JobLevel = null,
            JobFunction = null,
            Description = description,
            Emails = emails,
            Skills = null,
            CompanyIndustry = industry,
            CompanyLogo = JobBoardJson.String(images, "squareLogoUrl"),
            SalarySource = null,
            SalaryInterval = interval,
            SalaryMin = minAmount,
            SalaryMax = maxAmount,
            SalaryCurrency = currency,
            WorkFromHomeType = null,
            ExperienceRange = null,
            ListingType = null,
            CompanyAddresses = companyAddresses,
            CompanyNumEmployees = JobBoardJson.String(details, "employeesLocalizedLabel"),
            CompanyRevenue = JobBoardJson.String(details, "revenueLocalizedLabel"),
            CompanyDescription = JobBoardJson.String(details, "briefDescription"),
            CompanyRating = companyRating,
            CompanyReviewsCount = reviewsCount,
            VacancyCount = null,
            EasyApply = easyApply,
        };
    }
}
