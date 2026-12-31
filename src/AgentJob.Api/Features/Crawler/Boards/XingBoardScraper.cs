using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentJob.Api.Features.Listings;

namespace AgentJob.Api.Features.Crawler;

/// <summary>
/// Direct Xing scraper: the public job search page (20 cards per page, <c>page=N</c> paging) and
/// one job page per posting for its schema.org JobPosting JSON-LD (full description, employment
/// type, locations, employer logo). Xing is mainly the German-speaking market and serves plain
/// HTML to a desktop browser agent, so no browser automation is needed.
/// </summary>
public sealed partial class XingBoardScraper(
    ICrawlerHttp http,
    ILogger logger,
    TimeProvider? timeProvider = null,
    int pageDelayMilliseconds = 0,
    XingSearchCache? searchCache = null) : IBoardScraper
{
    public string Site => "xing";

    /// <summary>Search results in one Xing search page (measured).</summary>
    public const int JobsPerPage = 20;

    public const string BaseUrl = "https://www.xing.com";

    private const int MaxPages = 50;
    private const int DefaultDistance = 50;
    private const string Currency = "EUR";

    private static readonly Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["accept"] = "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8",
        ["accept-language"] = "de-DE,de;q=0.9,en;q=0.8",
    };

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public async Task<BoardScrapeResult> ScrapeAsync(CrawlerSearchRequest request, CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        string? error = null;
        if (request.RemoteOnly) warnings.Add("is_remote isn't supported, ignoring it");
        if (!string.IsNullOrWhiteSpace(request.JobType)) warnings.Add("job_type isn't supported, ignoring it");

        var offset = Math.Max(0, request.Offset);
        var wanted = request.ResultsWanted;
        if (wanted <= 0) return new BoardScrapeResult([], warnings, error);

        // The state the following batches of the term continue from: the postings resolved so far
        // and the position the next read starts at. Slicing it by posting index is what keeps the
        // batches disjoint — an offset counted in postings cannot land back on cards the previous
        // batch skipped or already read.
        var state = searchCache is null ? new XingSearchState() : searchCache.Get(CacheKey(request));
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            var firstRequest = true;
            while (state.Jobs.Count < offset + wanted && !state.Exhausted && state.Page <= MaxPages)
            {
                if (state.Cards is null)
                {
                    if (!firstRequest && !http.Rotates && pageDelayMilliseconds > 0)
                        await Task.Delay(CrawlerOptions.Paced(pageDelayMilliseconds), cancellationToken);
                    firstRequest = false;

                    var url = BuildSearchUrl(request, state.Page);
                    var response = await http.SendAsync(
                        new CrawlerHttpRequest(HttpMethod.Get, url, Headers, ClearCookies: false),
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

                    var pageCards = ParseCards(response.Body);
                    if (pageCards.Count == 0)
                    {
                        // Xing serves a page without job cards when it throttles or walls the request;
                        // reporting it as an error stops the scan from silently calling it an empty result.
                        if (state.Page == 1 && state.Jobs.Count == 0) error = "unexpected page with no jobs (blocked?)";
                        state.Exhausted = true;
                        break;
                    }
                    state.Cards = pageCards;
                    state.CardIndex = 0;
                    state.PageFresh = 0;
                }

                var cards = state.Cards;
                while (state.CardIndex < cards.Count && state.Jobs.Count < offset + wanted)
                {
                    var card = cards[state.CardIndex++];
                    if (card.Id.Length == 0 || !state.Seen.Add(card.Id)) continue;
                    state.PageFresh++;
                    var job = await ResolveAsync(card, request, warnings, cancellationToken);
                    if (job is not null) state.Jobs.Add(job);
                }

                if (state.CardIndex >= cards.Count)
                {
                    // A page that only repeated known cards means paging has stopped moving.
                    if (state.PageFresh == 0) state.Exhausted = true;
                    state.Cards = null;
                    state.CardIndex = 0;
                    state.PageFresh = 0;
                    state.Page++;
                }
            }
        }
        finally
        {
            state.Gate.Release();
        }

        var jobs = state.Jobs.Skip(offset).Take(wanted).ToList();
        logger.LogDebug("Xing direct scrape collected {Count} job(s) at offset {Offset} (page {Page})", jobs.Count, offset, state.Page);
        return new BoardScrapeResult(jobs, warnings, error);
    }

    /// <summary>
    /// Completes one card: the job page is read for its JSON-LD record, and the easy-apply filter
    /// runs on what that page says. Returns null when the posting does not qualify.
    /// </summary>
    private async Task<CrawlerJob?> ResolveAsync(
        XingCard card,
        CrawlerSearchRequest request,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        CrawlerJob? job;
        try
        {
            job = MapCard(card);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            warnings.Add($"skipping job: {exception.Message}");
            return null;
        }
        if (job is null) return null;

        // Xing applies some postings itself ("Einfach bewerben") and sends the others to the
        // employer's website. A card that only links to the employer can never be an easy
        // apply posting, so it is skipped before its page is read.
        if (request.EasyApplyOnly && card.ExternalApply && !card.EasyApply) return null;

        // A search card carries only a teaser, so the job page is always read to complete
        // the record (description, posting date, employment type, employer logo).
        if (!http.Rotates && pageDelayMilliseconds > 0)
            await Task.Delay(CrawlerOptions.Paced(pageDelayMilliseconds), cancellationToken);
        var (detail, detailError) = await FetchDetailAsync(card.Path, cancellationToken);
        if (detailError is not null) warnings.Add($"job {card.Id}: {detailError}");
        else if (detail is null) warnings.Add($"job {card.Id}: no job record on the page");
        if (detail is not null) job = ApplyDetail(job, detail);

        // The job page's own data decides: schema.org directApply and the application entry
        // of the page state. The card only knows when it carries an apply button.
        var easyApply = detail?.DirectApply ?? (card.EasyApply ? true : card.ExternalApply ? false : null);
        if (request.EasyApplyOnly && easyApply != true) return null;

        if (request.HoursOld is > 0 && job.DatePosted is { } posted)
        {
            var cutoff = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime - TimeSpan.FromHours(request.HoursOld.Value));
            if (posted < cutoff) return null;
        }

        return job with { EasyApply = easyApply };
    }

    /// <summary>The search a state belongs to: the query plus the filters applied while reading it.</summary>
    private static string CacheKey(CrawlerSearchRequest request) =>
        $"{BuildSearchUrl(request, 1)}|al={(request.EasyApplyOnly ? 1 : 0)}|hrs={request.HoursOld ?? 0}";

    /// <summary>Builds the Xing job search URL for one results page.</summary>
    public static string BuildSearchUrl(CrawlerSearchRequest request, int page)
    {
        var builder = new StringBuilder();
        void Add(string key, string value)
        {
            if (builder.Length > 0) builder.Append('&');
            builder.Append(key).Append('=').Append(Uri.EscapeDataString(value));
        }

        Add("keywords", request.SearchTerm ?? "");
        if (!string.IsNullOrWhiteSpace(request.Location)) Add("location", request.Location!.Trim());
        Add("radius", DefaultDistance.ToString(CultureInfo.InvariantCulture));
        Add("page", page.ToString(CultureInfo.InvariantCulture));
        return $"{BaseUrl}/jobs/search?{builder}";
    }

    /// <summary>Every job card on one Xing search page.</summary>
    public static List<XingCard> ParseCards(string? html)
    {
        var cards = new List<XingCard>();
        if (string.IsNullOrWhiteSpace(html)) return cards;
        foreach (Match match in CardTag().Matches(html))
        {
            var chunk = match.Groups[1].Value;
            var link = JobLink().Match(chunk);
            if (!link.Success) continue;
            var path = WebUtility.HtmlDecode(link.Groups[1].Value).Trim();
            var cut = path.IndexOfAny(['?', '#']);
            if (cut >= 0) path = path[..cut];
            var idMatch = JobIdFromPath().Match(path);
            if (!idMatch.Success) continue;

            var titleMatch = TitleTag().Match(chunk);
            var title = titleMatch.Success ? JobBoardText.StripTags(titleMatch.Groups[1].Value) : null;
            var paragraphs = BodyCopyParagraph().Matches(chunk);
            var company = paragraphs.Count > 0 ? JobBoardText.StripTags(paragraphs[0].Groups[1].Value) : null;
            var location = paragraphs.Count > 1 ? CleanLocation(JobBoardText.StripTags(paragraphs[1].Groups[1].Value)) : null;
            var timeMatch = TimeTag().Match(chunk);
            var logo = ParseCardLogo(chunk);
            var markers = MarkerSpan().Matches(chunk)
                .Select(item => JobBoardText.StripTags(item.Groups[1].Value))
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!)
                .ToList();
            var bullets = BulletTag().Matches(chunk)
                .Select(item => JobBoardText.StripTags(item.Groups[1].Value))
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!)
                .ToList();

            cards.Add(new XingCard(
                idMatch.Groups[1].Value,
                path,
                string.IsNullOrWhiteSpace(title) ? null : title,
                string.IsNullOrWhiteSpace(company) ? null : company,
                string.IsNullOrWhiteSpace(location) ? null : location,
                timeMatch.Success ? timeMatch.Groups[1].Value.Trim() : null,
                logo,
                markers,
                bullets,
                chunk.Contains("Einfach bewerben", StringComparison.OrdinalIgnoreCase),
                chunk.Contains("Zur Arbeitgeber-Website", StringComparison.OrdinalIgnoreCase)));
        }
        return cards;
    }

    public sealed record XingCard(
        string Id,
        string Path,
        string? Title,
        string? Company,
        string? Location,
        string? DatePostedRaw,
        string? Logo,
        IReadOnlyList<string> Markers,
        IReadOnlyList<string> Bullets,
        bool EasyApply = false,
        bool ExternalApply = false);

    private CrawlerJob? MapCard(XingCard card)
    {
        if (string.IsNullOrWhiteSpace(card.Title)) throw new InvalidOperationException("no title");
        var datePosted = ParseDate(card.DatePostedRaw);
        var salary = card.Markers
            .Select(ParseSalary)
            .FirstOrDefault(item => item is not null);
        var jobType = card.Markers
            .Select(XingTypeFromLabel)
            .FirstOrDefault(value => value is not null);
        return new CrawlerJob
        {
            Id = $"xing-{card.Id}",
            Site = "xing",
            Title = card.Title,
            Company = card.Company ?? "",
            CompanyLogo = card.Logo,
            Location = card.Location,
            JobUrl = BaseUrl + card.Path,
            DatePosted = datePosted,
            IsRemote = IsRemoteJob(card.Title, card.Location, null),
            JobType = jobType,
            SalaryInterval = salary?.Interval,
            SalaryMin = salary?.MinAmount,
            SalaryMax = salary?.MaxAmount,
            SalaryCurrency = salary?.Currency,
            SalarySource = salary is null ? null : "estimated",
            Description = card.Bullets.Count == 0
                ? null
                : string.Join("\n", card.Bullets.Select(bullet => "• " + bullet)),
        };
    }

    private static CrawlerJob ApplyDetail(CrawlerJob job, XingDetail detail) => job with
    {
        Title = detail.Title ?? job.Title,
        Company = detail.Company ?? job.Company,
        CompanyUrl = detail.CompanyUrl ?? job.CompanyUrl,
        CompanyLogo = detail.CompanyLogo ?? job.CompanyLogo,
        Location = detail.Location ?? job.Location,
        DatePosted = detail.DatePosted ?? job.DatePosted,
        JobType = detail.JobType ?? job.JobType,
        IsRemote = detail.IsRemote || job.IsRemote,
        Description = detail.Description ?? job.Description,
        Emails = detail.Emails ?? job.Emails,
        CompanyIndustry = detail.Industry ?? job.CompanyIndustry,
        // The application page the posting names when it is not applied on Xing itself: the
        // employer's own form or applicant portal, which is what Apply opens.
        JobUrlDirect = detail.ApplyUrl ?? job.JobUrlDirect,
    };

    public sealed record XingDetail(
        string? Title,
        string? Company,
        string? CompanyUrl,
        string? CompanyLogo,
        string? Location,
        DateOnly? DatePosted,
        string? JobType,
        bool IsRemote,
        string? Description,
        string? Emails,
        string? Industry,
        bool? DirectApply = null,
        string? ApplyUrl = null);

    private async Task<(XingDetail? Detail, string? Error)> FetchDetailAsync(string path, CancellationToken cancellationToken)
    {
        var url = path.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? path : BaseUrl + path;
        try
        {
            var response = await http.SendAsync(
                new CrawlerHttpRequest(HttpMethod.Get, url, Headers, ClearCookies: false),
                cancellationToken);
            if (response.Error is not null) return (null, response.Error);
            if (response.StatusCode != 200) return (null, JobBoardErrors.StatusError(response.StatusCode, response.Body));
            var idMatch = JobIdFromPath().Match(url);
            return (ParseJobPosting(response.Body, idMatch.Success ? idMatch.Groups[1].Value : null), null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (null, exception.Message);
        }
    }

    /// <summary>Reads the appointment's JobPosting record from the page's JSON-LD block.</summary>
    public static XingDetail? ParseJobPosting(string? html, string? jobId = null)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        foreach (Match match in JsonLdTag().Matches(html))
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(match.Groups[1].Value.Trim());
            }
            catch (JsonException)
            {
                continue;
            }
            using (document)
            {
                var posting = FindJobPosting(document.RootElement);
                if (posting is not null) return MapPosting(posting.Value, html, jobId);
            }
        }
        return null;
    }

    private static JsonElement? FindJobPosting(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var found = FindJobPosting(item);
                if (found is not null) return found;
            }
            return null;
        }
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (element.TryGetProperty("@type", out var type) && IsJobPosting(type)) return element;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) continue;
            var found = FindJobPosting(property.Value);
            if (found is not null) return found;
        }
        return null;
    }

    private static bool IsJobPosting(JsonElement type)
    {
        if (type.ValueKind == JsonValueKind.String)
            return (type.GetString() ?? "").Contains("JobPosting", StringComparison.OrdinalIgnoreCase);
        if (type.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in type.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String &&
                (item.GetString() ?? "").Contains("JobPosting", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static XingDetail MapPosting(JsonElement posting, string? html, string? knownJobId)
    {
        var title = JobBoardJson.String(posting, "title");
        var rawDescription = JobBoardJson.String(posting, "description");
        string? description = null;
        string? emails = null;
        if (!string.IsNullOrWhiteSpace(rawDescription))
        {
            // Xing wraps the HTML in whitespace and a literal "null" placeholder line.
            var cleaned = NullLine().Replace(rawDescription, "");
            (description, emails) = JobBoardText.DescriptionFields(cleaned);
        }

        var datePosted = ParseDate(JobBoardJson.String(posting, "datePosted"));
        var employmentType = ReadEmploymentType(posting);

        var organization = ChildOrFirst(JobBoardJson.Child(posting, "hiringOrganization"));
        var company = organization is null ? null : JobBoardJson.String(organization, "name");
        var companyUrl = organization is null ? null : JobBoardJson.String(organization, "url");
        // Xing fills the organization URL with its own company profile page: a board page is not
        // the employer's website, so it is not stored as one.
        if (!string.IsNullOrWhiteSpace(companyUrl) && CompanyWebsiteLogoClient.IsJobBoardHost(companyUrl)) companyUrl = null;
        var companyLogo = organization is null ? null : JobBoardJson.String(organization, "logo");

        var location = ReadLocation(posting);
        var locationType = JobBoardJson.String(posting, "jobLocationType");
        var isRemote = string.Equals(locationType, "TELECOMMUTE", StringComparison.OrdinalIgnoreCase) ||
                       IsRemoteJob(title, location, null);

        var jobId = knownJobId;
        if (string.IsNullOrWhiteSpace(jobId))
        {
            var idMatch = JobIdFromPath().Match(JobBoardJson.String(posting, "url") ?? "");
            jobId = idMatch.Success ? idMatch.Groups[1].Value : null;
        }
        var directApply = ReadDirectApply(posting);
        var (stateDirect, applyUrl) = ReadApplication(html, jobId);

        return new XingDetail(
            title,
            company,
            companyUrl,
            companyLogo,
            location,
            datePosted,
            JobBoardJobTypes.XingTypeFromEmploymentType(employmentType),
            isRemote,
            description,
            emails,
            JobBoardJson.String(posting, "industry"),
            directApply ?? stateDirect,
            applyUrl);
    }

    private static bool? ReadDirectApply(JsonElement posting)
    {
        if (!posting.TryGetProperty("directApply", out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    /// <summary>
    /// The posting's application data from the page state. Xing applies some postings itself
    /// (<c>JobXingApplication</c> / <c>JobXingCustomApplication</c>) and sends the others to the
    /// employer (<c>UrlApplication</c> with the apply link). The same state lists related
    /// postings, so the entry is looked up by this page's job id.
    /// </summary>
    private static (bool? DirectApply, string? ApplyUrl) ReadApplication(string? html, string? jobId)
    {
        if (string.IsNullOrWhiteSpace(html) || string.IsNullOrWhiteSpace(jobId)) return (null, null);
        var key = $"\"VisibleJob:{jobId}.";
        var index = html.IndexOf(key, StringComparison.Ordinal);
        while (index >= 0)
        {
            // The definition of the job object carries the application entry; the query result
            // only holds a __ref to it.
            var start = index + key.Length;
            var window = html.Length - start >= 48 ? html.Substring(start, 48) : html[start..];
            if (window.Contains("\":{\"__typename\":\"VisibleJob\"", StringComparison.Ordinal)) break;
            index = html.IndexOf(key, start, StringComparison.Ordinal);
        }
        if (index < 0) return (null, null);
        var appIndex = html.IndexOf("\"application\":{", index, StringComparison.Ordinal);
        if (appIndex < 0) return (null, null);
        var json = ExtractObject(html, appIndex + "\"application\":".Length);
        if (json is null) return (null, null);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var type = JobBoardJson.String(root, "__typename") ?? "";
            var direct = type.StartsWith("JobXing", StringComparison.Ordinal) ? true
                : type.Equals("UrlApplication", StringComparison.Ordinal) ? false
                : (bool?)null;
            var applyUrl = direct == false ? JobBoardJson.String(root, "applyUrl") : null;
            return (direct, string.IsNullOrWhiteSpace(applyUrl) ? null : applyUrl);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>The JSON object that starts at <paramref name="start"/>, matched to its closing brace.</summary>
    private static string? ExtractObject(string text, int start)
    {
        if (start < 0 || start >= text.Length || text[start] != '{') return null;
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < text.Length; i++)
        {
            var character = text[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (character == '\\') escaped = true;
                else if (character == '"') inString = false;
                continue;
            }
            if (character == '"') inString = true;
            else if (character == '{') depth++;
            else if (character == '}')
            {
                depth--;
                if (depth == 0) return text.Substring(start, i - start + 1);
            }
        }
        return null;
    }

    private static JsonElement? ChildOrFirst(JsonElement? element)
    {
        if (element is null) return null;
        if (element.Value.ValueKind == JsonValueKind.Object) return element;
        if (element.Value.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in element.Value.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object) return item;
        return null;
    }

    private static string? ReadEmploymentType(JsonElement posting)
    {
        if (!posting.TryGetProperty("employmentType", out var value)) return null;
        if (value.ValueKind == JsonValueKind.String) return value.GetString();
        if (value.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in value.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String) return item.GetString();
        return null;
    }

    private static string? ReadLocation(JsonElement posting)
    {
        if (!posting.TryGetProperty("jobLocation", out var value)) return null;
        var places = value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().ToList()
            : [value];
        foreach (var place in places)
        {
            if (place.ValueKind != JsonValueKind.Object) continue;
            var address = JobBoardJson.Child(place, "address");
            if (address is null) continue;
            var city = JobBoardJson.String(address, "addressLocality");
            var region = JobBoardJson.String(address, "addressRegion");
            var countryCode = JobBoardJson.String(address, "addressCountry");
            var country = string.IsNullOrWhiteSpace(countryCode)
                ? null
                : JobBoardCountries.CountryFromIndeedCode(countryCode) ?? countryCode;
            var joined = JobBoardText.JoinLocation(city, region, country);
            if (!string.IsNullOrWhiteSpace(joined)) return joined;
        }
        return null;
    }

    private static string? ParseCardLogo(string chunk)
    {
        string? fallback = null;
        foreach (Match match in ImageTag().Matches(chunk))
        {
            var url = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
            if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
            if (url.Contains("xing.com/imagecache", StringComparison.OrdinalIgnoreCase)) return url;
            fallback ??= url;
        }
        return fallback;
    }

    private static string? CleanLocation(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var cleaned = value.Replace('\u00a0', ' ');
        cleaned = MoreLocations().Replace(cleaned, "");
        cleaned = Spaces().Replace(cleaned, " ").Trim().TrimEnd(',').Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    private static DateOnly? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTimeOffset.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? DateOnly.FromDateTime(parsed.UtcDateTime)
            : null;
    }

    private static bool IsRemoteJob(string? title, string? location, string? locationType)
    {
        if (string.Equals(locationType, "TELECOMMUTE", StringComparison.OrdinalIgnoreCase)) return true;
        var text = ((title ?? "") + " " + (location ?? "")).ToLowerInvariant();
        return text.Contains("remote", StringComparison.Ordinal) ||
               text.Contains("homeoffice", StringComparison.Ordinal) ||
               text.Contains("home office", StringComparison.Ordinal) ||
               text.Contains("work from home", StringComparison.Ordinal);
    }

    private static string? XingTypeFromLabel(string label)
    {
        var text = label.Trim().ToLowerInvariant();
        if (text.Contains("vollzeit") || text.Contains("full time") || text.Contains("full-time")) return "fulltime";
        if (text.Contains("teilzeit") || text.Contains("part time") || text.Contains("part-time")) return "parttime";
        if (text.Contains("praktikum") || text.Contains("internship")) return "internship";
        if (text.Contains("freelance") || text.Contains("selbstständig") || text.Contains("contract")) return "contract";
        if (text.Contains("befristet") || text.Contains("temporary")) return "temporary";
        return null;
    }

    public sealed record XingSalary(string? Interval, decimal? MinAmount, decimal? MaxAmount, string? Currency);

    /// <summary>
    /// Parses a card salary marker such as "64.000 € – 88.000 €" (Xing shows yearly ranges).
    /// Amounts under 100 are read as hourly pay.
    /// </summary>
    public static XingSalary? ParseSalary(string? marker)
    {
        if (string.IsNullOrWhiteSpace(marker)) return null;
        var text = marker.Replace('\u00a0', ' ').Replace("–", "-").Replace("—", "-");
        var match = SalaryText().Match(text);
        if (!match.Success) return null;
        if (!TryParseEuro(match.Groups[1].Value, out var low) || low <= 0) return null;
        decimal? high = null;
        if (match.Groups[2].Success && TryParseEuro(match.Groups[2].Value, out var highValue) && highValue >= low)
            high = highValue;
        var interval = low < 100 ? "hourly" : "yearly";
        return new XingSalary(interval, low, high, Currency);
    }

    private static bool TryParseEuro(string value, out decimal amount)
    {
        var text = value.Trim().Replace(" ", "").Replace(".", "").Replace(",", ".");
        return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out amount);
    }

    [GeneratedRegex(@"<article\b[^>]*data-testid=[""']job-search-result[""'][^>]*>(.*?)</article>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CardTag();

    [GeneratedRegex(@"<a\b[^>]*href=[""'](/jobs/[^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex JobLink();

    [GeneratedRegex(@"-(\d+)$")]
    private static partial Regex JobIdFromPath();

    [GeneratedRegex(@"<h2\b[^>]*data-testid=[""']job-teaser-list-title[""'][^>]*>(.*?)</h2>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TitleTag();

    [GeneratedRegex(@"<p\b[^>]*data-xds=[""']BodyCopy[""'][^>]*>(.*?)</p>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex BodyCopyParagraph();

    [GeneratedRegex(@"<time\b[^>]*(?:dateTime|datetime)=[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex TimeTag();

    [GeneratedRegex(@"<img\b[^>]*src=[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex ImageTag();

    [GeneratedRegex(@"<span\b[^>]*data-xds=[""']Marker[""'][^>]*>\s*<span\b[^>]*>(.*?)</span>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex MarkerSpan();

    [GeneratedRegex(@"<li\b[^>]*>(.*?)</li>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex BulletTag();

    [GeneratedRegex(@"<script[^>]*type=[""']application/ld\+json[""'][^>]*>(.*?)</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex JsonLdTag();

    [GeneratedRegex(@"^\s*null\s*$", RegexOptions.Multiline)]
    private static partial Regex NullLine();

    [GeneratedRegex(@"\+\s*\d+\s*weitere\b")]
    private static partial Regex MoreLocations();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"(\d[\d.]*)\s*€(?:\s*-\s*(\d[\d.]*)\s*€)?")]
    private static partial Regex SalaryText();
}
