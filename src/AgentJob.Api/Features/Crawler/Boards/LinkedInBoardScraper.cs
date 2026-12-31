using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AgentJob.Api.Features.Listings;

namespace AgentJob.Api.Features.Crawler;

/// <summary>
/// Direct LinkedIn scraper: the guest
/// jobs API pages 10 jobs at a time, cards are parsed from HTML and an optional detail read
/// fetches the posting page. Session cookies are kept between pages so the guest search tolerates a
/// longer run of pages.
/// The first page of a batch comes from the public jobs search page instead, which answers with
/// 60 cards in one request (measured, same order as the six seeMore pages).
/// </summary>
public sealed partial class LinkedInBoardScraper(
    ICrawlerHttp http,
    ILogger logger,
    int pageDelayMilliseconds = 7000,
    int throttleDelaySeconds = 8,
    LinkedInPagePacer? pacer = null,
    LinkedInSearchPageCache? searchPageCache = null) : IBoardScraper
{
    public string Site => "linkedin";

    /// <summary>Jobs in one seeMoreJobPostings page.</summary>
    public const int JobsPerPage = 10;

    /// <summary>Jobs in one jobs/search page (the public search page returns 60 cards, measured).</summary>
    public const int SearchPageResults = 60;

    public const int MaxResults = 2000;
    public const string BaseUrl = "https://www.linkedin.com";

    /// <summary>How often one guest search page is asked again after a 429 before the batch gives up.</summary>
    public const int MaxPageThrottleRetries = 4;

    /// <summary>
    /// How often one guest search page is asked again when the shared pacer paces the reads: the
    /// pacer already waits out the refusal window (and doubles the gap on every 429), so a refused
    /// page gets one more try after that pause. If the address is still refused, the scan queues
    /// the batch for the board's cooldown instead of poking the blocked address again.
    /// </summary>
    public const int MaxPacedPageThrottles = 1;

    private const string EmptyPage = "<!DOCTYPE html>\n\n<!---->";
    private const int DefaultDistance = 50;

    private static readonly Dictionary<string, string> Currencies = new(StringComparer.Ordinal)
    {
        ["$"] = "USD", ["CA$"] = "CAD", ["£"] = "GBP", ["€"] = "EUR", ["₹"] = "INR",
    };

    private static readonly Dictionary<string, string> PayIntervals = new(StringComparer.Ordinal)
    {
        ["/hr"] = "hourly", ["/mo"] = "monthly", ["/yr"] = "yearly",
    };

    private static readonly Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["accept"] = "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,image/apng,*/*;q=0.8,application/signed-exchange;v=b3;q=0.7",
        ["accept-language"] = "en-US,en;q=0.9",
    };

    public async Task<BoardScrapeResult> ScrapeAsync(CrawlerSearchRequest request, CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        string? error = null;
        if (request.RemoteOnly) warnings.Add("is_remote isn't supported, ignoring it");
        if (!string.IsNullOrWhiteSpace(request.JobType)) warnings.Add("job_type isn't supported, ignoring it");

        var jobs = new List<CrawlerJob>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var waitBeforePage = true;
        var requests = 0;

        // One guest page: paced, with a throttle (HTTP 429, a 403 bot wall, a read that stalls
        // until the timeout, or the block page without job cards) waited out and the same page
        // asked again instead of the batch ending. The guest endpoints share one quota per exit
        // address (measured: ~3 reads in a row pass, the 4th answers 429, and the wait is ~30 s
        // up to a minute), so with the shared pacer every request — the search pages here and the
        // listing page reads of the background polish — takes its turn in the same learned gap.
        // Without a pacer the scraper keeps its own fixed pause and throttle backoff.
        var paced = pacer is not null && !http.Rotates;
        var maxThrottles = paced ? MaxPacedPageThrottles : MaxPageThrottleRetries;
        async Task<List<Card>?> ReadPageAsync(string url)
        {
            var pageThrottles = 0;
            while (true)
            {
                if (!paced && waitBeforePage && !http.Rotates && pageDelayMilliseconds > 0)
                    await Task.Delay(CrawlerOptions.Paced(pageDelayMilliseconds), cancellationToken);
                waitBeforePage = true;

                var turn = paced ? await pacer!.AcquireAsync(cancellationToken, http.Address) : null;
                CrawlerHttpResult response;
                try
                {
                    response = await http.SendAsync(
                        new CrawlerHttpRequest(HttpMethod.Get, url, Headers, ClearCookies: false),
                        cancellationToken);
                }
                catch
                {
                    if (turn is not null)
                    {
                        turn.Failed();
                        await turn.DisposeAsync();
                    }
                    throw;
                }
                requests++;

                if (IsThrottled(response))
                {
                    // The pacer doubles the gap and pauses the next read for the refusal window;
                    // the retry below then takes its turn after that pause.
                    // Measured: a 429 answer hands out the session cookies (bcookie, lidc,
                    // JSESSIONID) and the very next read that replays them answers 200 with the
                    // job cards, while a fresh jar is refused again — so the jar stays. Only
                    // HTTP 999 is different: its body is a bot-check page that sets trkCode /
                    // trkInfo, and replaying those keeps the address on 999.
                    if (response.StatusCode == 999) http.ResetCookies();
                    if (turn is not null)
                    {
                        turn.RateLimited(response.RetryAfter);
                        await turn.DisposeAsync();
                    }
                    if (pageThrottles >= maxThrottles)
                    {
                        error = response.Error ?? StatusError(response.StatusCode);
                        return null;
                    }
                    pageThrottles++;
                    logger.LogInformation(
                        "LinkedIn guest search throttled ({Reason}); waiting before retry {Attempt} of {Max}",
                        response.Error ?? StatusError(response.StatusCode), pageThrottles, maxThrottles);
                    if (!paced)
                    {
                        var pause = TimeSpan.FromSeconds(throttleDelaySeconds * pageThrottles);
                        if (pause > TimeSpan.Zero) await Task.Delay(pause, cancellationToken);
                        // The pause already gave the board time: the same page is asked again right away.
                        waitBeforePage = false;
                    }
                    continue;
                }

                if (response.Error is not null)
                {
                    if (turn is not null)
                    {
                        turn.Failed();
                        await turn.DisposeAsync();
                    }
                    error = response.Error;
                    return null;
                }
                if (response.StatusCode != 200)
                {
                    if (turn is not null)
                    {
                        turn.Failed();
                        await turn.DisposeAsync();
                    }
                    error = StatusError(response.StatusCode);
                    return null;
                }

                var cards = ParseCards(response.Body);
                if (cards.Count == 0 && response.Body.Trim() != EmptyPage)
                {
                    // LinkedIn answers a run of requests with a page that has no job cards at all
                    // (its block page). That is the same rate limit as a 429, so it takes the same
                    // pause and the same page is asked again instead of losing the batch.
                    if (turn is not null)
                    {
                        turn.RateLimited(null);
                        await turn.DisposeAsync();
                    }
                    if (pageThrottles >= maxThrottles)
                    {
                        error = "unexpected page with no jobs (blocked?)";
                        return null;
                    }
                    pageThrottles++;
                    logger.LogInformation(
                        "LinkedIn guest search returned no job cards; waiting before retry {Attempt} of {Max}",
                        pageThrottles, maxThrottles);
                    if (!paced)
                    {
                        var pause = TimeSpan.FromSeconds(throttleDelaySeconds * pageThrottles);
                        if (pause > TimeSpan.Zero) await Task.Delay(pause, cancellationToken);
                        waitBeforePage = false;
                    }
                    continue;
                }

                if (turn is not null)
                {
                    turn.Succeeded();
                    await turn.DisposeAsync();
                }
                return cards;
            }
        }

        // Parses the cards, skips ids already seen and returns how many were new.
        async Task<int> AddCardsAsync(IReadOnlyList<Card> cards, int limit)
        {
            var newCards = new List<Card>();
            foreach (var card in cards)
            {
                if (card.Id.Length == 0) continue;
                if (seen.Add(card.Id)) newCards.Add(card);
            }

            foreach (var card in newCards)
            {
                CrawlerJob? job;
                try
                {
                    job = await ProcessJobAsync(card, request, warnings, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogDebug(exception, "LinkedIn card {JobId} skipped", card.Id);
                    warnings.Add($"skipping job: {exception.Message}");
                    continue;
                }
                if (job is null) continue;
                jobs.Add(job);
                if (jobs.Count >= limit) break;
            }
            return newCards.Count;
        }

        var start = request.Offset;
        var cacheKey = BuildQuery(request, 0);

        // The public jobs search page answers with the first results of a term in one request,
        // in the same order as the seeMoreJobPostings pages (measured: 60 cards, the same order as
        // the first six seeMore pages). It is read once per term: the batch returns only the slice
        // it asked for, and the remaining cards stay in the page cache for the next batches, so
        // the desk fills batch by batch while the term still costs the same page reads.
        // Guests only get the first page: start=25 is redirected back to start=0, so deeper
        // results still come from seeMoreJobPostings.
        if (request.Offset == 0)
        {
            var searchPage = await ReadPageAsync($"{BaseUrl}/jobs/search?{cacheKey}");
            if (searchPage is { Count: > 0 })
            {
                // One request pays for up to 60 cards; the slice the request asked for (one 10-job
                // batch) is returned now and the rest waits in the cache for the next batches.
                searchPageCache?.Store(cacheKey, searchPage);
                await AddCardsAsync(searchPage, request.ResultsWanted);
                // The next page starts where the search page stopped. The card count is not stable
                // (LinkedIn answers 59 cards when one posting is gone), so it is used as it is
                // instead of pretending only a full 60-card page has more results behind it.
                start = searchPage.Count;
            }
            else if (searchPage is null)
            {
                // The search page could not be read. When the pacer recorded a refusal the address
                // is blocked: asking the seeMore endpoint right away only burns the quota, so the
                // batch ends here and the scan retries it after the board's cooldown. A plain
                // failure still falls back to seeMoreJobPostings paging from the start.
                if (paced && pacer!.IsBlocked(http.Address))
                    return new BoardScrapeResult(jobs, warnings, error);
                error = null;
            }
        }

        var repeatPages = 0;
        while (jobs.Count < request.ResultsWanted && start < MaxResults)
        {
            // A slice the cached search page already covers costs no request: the next batch of
            // the term takes its 10 cards from there.
            List<Card>? cards = request.Offset > 0
                ? searchPageCache?.Take(cacheKey, start, JobsPerPage)
                : null;
            if (cards is null || cards.Count == 0)
            {
                var url = $"{BaseUrl}/jobs-guest/jobs/api/seeMoreJobPostings/search?{BuildQuery(request, start)}";
                cards = await ReadPageAsync(url);
            }
            if (cards is null) break;
            if (cards.Count == 0)
            {
                if (start > 0)
                    warnings.Add($"empty page at start={start} (the end of the results, or throttled)");
                break;
            }

            var added = await AddCardsAsync(cards, request.ResultsWanted);
            // The page read stops when the board returned fewer than its page size (10). A page that only
            // repeated known cards is asked once more, because a page that was read slightly off
            // the board's own offset overlaps the previous one.
            if (cards.Count < JobsPerPage) break;
            if (added == 0 && ++repeatPages >= 2) break;
            if (added > 0) repeatPages = 0;
            start += JobsPerPage;
        }

        logger.LogDebug("LinkedIn direct scrape collected {Count} job(s) in {Requests} request(s)", jobs.Count, requests);
        return new BoardScrapeResult(jobs, warnings, error);
    }

    /// <summary>Builds the LinkedIn guest search query for one page (50 km distance).</summary>
    public static string BuildQuery(CrawlerSearchRequest request, int start)
    {
        var builder = new StringBuilder();
        void Add(string key, string? value)
        {
            if (value is null) return;
            if (builder.Length > 0) builder.Append('&');
            builder.Append(key).Append('=').Append(Encode(value));
        }

        Add("keywords", request.SearchTerm ?? "");
        if (!string.IsNullOrWhiteSpace(request.Location)) Add("location", request.Location!.Trim());
        Add("distance", DefaultDistance.ToString(CultureInfo.InvariantCulture));
        if (request.EasyApplyOnly) Add("f_AL", "true");
        if (request.HoursOld is > 0) Add("f_TPR", $"r{request.HoursOld.Value * 3600}");
        Add("start", start.ToString(CultureInfo.InvariantCulture));
        return builder.ToString();
    }

    private static string Encode(string value) =>
        Uri.EscapeDataString(value).Replace("%20", "+", StringComparison.Ordinal);

    private static string StatusError(int code) =>
        $"response status code {code}{(code is 403 or 429 or 999 ? " (blocked: use a proxy)" : "")}";

    /// <summary>
    /// LinkedIn throttles a guest search in three ways: HTTP 429, a 403 bot wall or its HTTP 999
    /// block (a replayed bot-check cookie or the address being flagged), and a read that stalls
    /// until the request times out. All clear within about a minute, so the page is asked again
    /// instead of the batch ending.
    /// </summary>
    private static bool IsThrottled(CrawlerHttpResult response) =>
        response.StatusCode is 429 or 403 or 999 ||
        (response.Error is not null && response.Error.Contains("timed out", StringComparison.OrdinalIgnoreCase));

    /// <summary>Every base-search-card of one LinkedIn guest search page.</summary>
    public static List<Card> ParseCards(string? html)
    {
        var cards = new List<Card>();
        if (string.IsNullOrWhiteSpace(html)) return cards;
        var matches = CardOpen().Matches(html);
        for (var index = 0; index < matches.Count; index++)
        {
            var match = matches[index];
            var end = index + 1 < matches.Count ? matches[index + 1].Index : html.Length;
            var chunk = html[match.Index..end];
            var entity = EntityUrn().Match(chunk);
            var id = entity.Success ? entity.Groups[1].Value.Split(':')[^1].Trim() : "";
            cards.Add(new Card(id, chunk));
        }
        return cards;
    }

    private async Task<CrawlerJob?> ProcessJobAsync(
        Card card,
        CrawlerSearchRequest request,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var titleMatch = TitleTag().Match(card.Html);
        var title = titleMatch.Success ? JobBoardText.StripTags(titleMatch.Groups[1].Value) : null;
        if (string.IsNullOrWhiteSpace(title)) throw new InvalidOperationException("no title");

        var companyMatch = CompanyTag().Match(card.Html);
        if (!companyMatch.Success) throw new InvalidOperationException("no company");
        var companyHtml = companyMatch.Groups[1].Value;
        var company = JobBoardText.StripTags(companyHtml) ?? "";
        string? companyUrl = null;
        var link = CompanyLink().Match(companyHtml);
        if (link.Success)
        {
            var href = WebUtility.HtmlDecode(link.Groups[1].Value).Trim();
            if (href.Length > 0) companyUrl = href.Split('?')[0];
        }

        var locationMatch = LocationTag().Match(card.Html);
        if (!locationMatch.Success) throw new InvalidOperationException("no location");
        var locationText = JobBoardText.StripTags(locationMatch.Groups[1].Value);
        var location = JobBoardText.ParseLinkedInLocation(locationText);

        DateOnly? datePosted = null;
        var timeMatch = TimeTag().Match(card.Html);
        if (timeMatch.Success &&
            DateOnly.TryParseExact(timeMatch.Groups[1].Value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
            datePosted = parsedDate;

        // The card carries the first lines of the posting as a snippet. It is not the full text
        // (the job page still replaces it with the structured description), but it is enough to
        // tell a card that is about something else apart before its page is read.
        var snippetMatch = SnippetTag().Match(card.Html);
        var snippet = snippetMatch.Success
            ? JobBoardText.StripTags(snippetMatch.Groups[1].Value)?.Trim()
            : null;

        var job = new CrawlerJob
        {
            Id = $"li-{card.Id}",
            Site = "linkedin",
            Title = title!,
            Company = company,
            CompanyUrl = companyUrl,
            Location = location,
            IsRemote = JobBoardText.IsLinkedInRemote(title!, location),
            DatePosted = datePosted,
            JobUrl = $"{BaseUrl}/jobs/view/{card.Id}",
            Description = string.IsNullOrEmpty(snippet) ? null : snippet,
            // The card already embeds the company logo (artdeco-entity-image), so the company page
            // and website logo steps have nothing left to look up for this listing.
            CompanyLogo = ParseLogo(card.Html),
            // The guest search does not mark each card, but the f_AL filter only returns postings
            // that apply on LinkedIn itself.
            EasyApply = request.EasyApplyOnly ? true : null,
        };

        if (request.FetchDescriptions)
        {
            var detail = await FetchDetailsAsync(card.Id, request, warnings, cancellationToken);
            if (detail is not null)
            {
                job = job with
                {
                    Description = detail.Description ?? job.Description,
                    Emails = detail.Emails ?? job.Emails,
                    SalaryInterval = detail.Interval ?? job.SalaryInterval,
                    SalaryMin = detail.MinAmount ?? job.SalaryMin,
                    SalaryMax = detail.MaxAmount ?? job.SalaryMax,
                    SalaryCurrency = detail.Currency ?? job.SalaryCurrency,
                    SalarySource = detail.SalarySource ?? job.SalarySource,
                    JobType = detail.JobType ?? job.JobType,
                    JobLevel = detail.JobLevel ?? job.JobLevel,
                    JobFunction = detail.JobFunction ?? job.JobFunction,
                    CompanyIndustry = detail.CompanyIndustry ?? job.CompanyIndustry,
                    CompanyLogo = detail.CompanyLogo ?? job.CompanyLogo,
                };
            }
        }
        return job;
    }

    private sealed record Detail(
        string? Description,
        string? Emails,
        string? Interval,
        decimal? MinAmount,
        decimal? MaxAmount,
        string? Currency,
        string? SalarySource,
        string? JobType,
        string? JobLevel,
        string? JobFunction,
        string? CompanyIndustry,
        string? CompanyLogo);

    /// <summary>One job page per posting, skipped on failure.</summary>
    private async Task<Detail?> FetchDetailsAsync(
        string jobId,
        CrawlerSearchRequest request,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var url = $"{BaseUrl}/jobs/view/{jobId}";
        CrawlerHttpResult response;
        try
        {
            response = await http.SendAsync(
                new CrawlerHttpRequest(HttpMethod.Get, url, Headers, ClearCookies: true),
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            warnings.Add($"job {jobId}: {exception.Message}");
            return null;
        }
        if (response.Error is not null)
        {
            warnings.Add($"job {jobId}: {response.Error}");
            return null;
        }
        if (response.StatusCode != 200)
        {
            warnings.Add($"job {jobId}: {StatusError(response.StatusCode)}");
            return null;
        }
        if (Uri.TryCreate(response.FinalUrl, UriKind.Absolute, out var finalUri) &&
            !finalUri.AbsolutePath.StartsWith("/jobs/view/", StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add($"job {jobId}: redirected to {finalUri.AbsolutePath}");
            return null;
        }

        var html = response.Body;
        var descriptionHtml = ExtractDescriptionHtml(html);
        var (description, emails) = JobBoardText.LinkedInDescriptionFields(descriptionHtml);

        var salaryMatch = SalaryTag().Match(html);
        var pay = salaryMatch.Success
            ? ParseSalary(JobBoardText.StripTags(salaryMatch.Groups[1].Value) ?? "")
            : null;
        string? source = null;
        if (pay is null && JobBoardCountries.IsUsa(request.IndeedCountry))
        {
            var guessed = GuessSalary(descriptionHtml is null ? null : JobBoardText.StripTags(descriptionHtml));
            if (guessed is not null)
            {
                pay = guessed;
                source = "description";
            }
        }

        var employment = Criteria(html, "Employment type");
        var level = Criteria(html, "Seniority level");
        return new Detail(
            description,
            emails,
            pay?.Interval,
            pay?.MinAmount,
            pay?.MaxAmount,
            pay?.Currency,
            source,
            employment is null ? null : JobBoardJobTypes.LinkedInType(employment),
            level?.ToLowerInvariant(),
            Criteria(html, "Job function"),
            Criteria(html, "Industries"),
            ParseLogo(html));
    }

    private static string? ParseLogo(string html)
    {
        foreach (Match match in ImageTag().Matches(html))
        {
            if (!match.Value.Contains("artdeco-entity-image", StringComparison.OrdinalIgnoreCase)) continue;
            var url = DelayedUrl().Match(match.Value);
            if (url.Success)
            {
                var value = WebUtility.HtmlDecode(url.Groups[1].Value).Trim();
                if (value.Length > 0) return value;
            }
        }
        return null;
    }

    private static string? Criteria(string html, string heading)
    {
        foreach (Match match in CriteriaItem().Matches(html))
        {
            var label = JobBoardText.StripTags(match.Groups[1].Value) ?? "";
            if (!label.Contains(heading, StringComparison.OrdinalIgnoreCase)) continue;
            var value = JobBoardText.StripTags(match.Groups[2].Value);
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return null;
    }

    private static string? ExtractDescriptionHtml(string html)
    {
        const string marker = "show-more-less-html__markup";
        var index = html.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return null;
        var tagStart = html.LastIndexOf("<div", index, StringComparison.OrdinalIgnoreCase);
        if (tagStart < 0) tagStart = html.LastIndexOf('<', index);
        if (tagStart < 0) return null;
        var open = html.IndexOf('>', index);
        if (open < 0) return null;
        var start = open + 1;
        var depth = 1;
        var position = start;
        while (position < html.Length)
        {
            var nextOpen = html.IndexOf("<div", position, StringComparison.OrdinalIgnoreCase);
            var nextClose = html.IndexOf("</div", position, StringComparison.OrdinalIgnoreCase);
            if (nextClose < 0) break;
            if (nextOpen >= 0 && nextOpen < nextClose)
            {
                depth++;
                position = nextOpen + 4;
                continue;
            }
            depth--;
            if (depth == 0) return html[start..nextClose];
            position = nextClose + 5;
        }
        var sectionEnd = html.IndexOf("</section", start, StringComparison.OrdinalIgnoreCase);
        return sectionEnd > start ? html[start..sectionEnd] : html[start..Math.Min(html.Length, start + 20000)];
    }

    public sealed record Salary(string? Interval, decimal? MinAmount, decimal? MaxAmount, string? Currency);

    /// <summary>Parses a salary string like "$117,000.00/yr - $234,000.00/yr".</summary>
    public static Salary? ParseSalary(string text)
    {
        var normalized = Whitespace().Replace(text, " ").Trim();
        var match = SalaryText().Match(normalized);
        if (!match.Success) return null;
        var currency = match.Groups[1].Value;
        var low = decimal.TryParse(match.Groups[2].Value.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var lowValue) ? lowValue : 0;
        var high = decimal.TryParse(match.Groups[4].Value.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var highValue) ? highValue : 0;
        PayIntervals.TryGetValue(match.Groups[3].Value, out var interval);
        Currencies.TryGetValue(currency, out var mappedCurrency);
        return new Salary(interval, low, high, mappedCurrency ?? currency);
    }

    /// <summary>Guesses the salary from the first "$min - $max" in the posting text.</summary>
    public static Salary? GuessSalary(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return null;
        var match = SalaryRange().Match(description);
        if (!match.Success) return null;
        if (!decimal.TryParse(match.Groups[1].Value.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var low)) return null;
        if (!decimal.TryParse(match.Groups[3].Value.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var high)) return null;
        if (match.Groups[2].Value.Length > 0 || match.Groups[4].Value.Length > 0)
        {
            if (low < 1000) low = Math.Round(low * 1000, 2);
            if (high < 1000) high = Math.Round(high * 1000, 2);
        }
        if (low < 1) return null;
        const decimal hourlyThreshold = 350, monthlyThreshold = 30000, lowerLimit = 1000, upperLimit = 700000;
        string interval;
        decimal below;
        if (low < hourlyThreshold)
        {
            interval = "hourly";
            below = hourlyThreshold;
        }
        else if (low < monthlyThreshold)
        {
            interval = "monthly";
            below = monthlyThreshold;
        }
        else
        {
            interval = "yearly";
            below = upperLimit + 1;
        }
        var factor = interval switch { "hourly" => 2080m, "monthly" => 12m, _ => 1m };
        if (high >= below || !(lowerLimit <= low * factor && low * factor < high * factor && high * factor <= upperLimit))
            return null;
        return new Salary(interval, low, high, "USD");
    }

    public sealed record Card(string Id, string Html);

    [GeneratedRegex(@"<(?:li|div)\b[^>]*class=[""'][^""']*(?<![\w-])base-search-card(?![\w-])[^""']*[""'][^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CardOpen();

    [GeneratedRegex(@"data-entity-urn=[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex EntityUrn();

    [GeneratedRegex(@"<h3\b[^>]*class=[""'][^""']*base-search-card__title[^""']*[""'][^>]*>(.*?)</h3>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TitleTag();

    [GeneratedRegex(@"<h4\b[^>]*class=[""'][^""']*base-search-card__subtitle[^""']*[""'][^>]*>(.*?)</h4>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CompanyTag();

    [GeneratedRegex(@"<a\b[^>]*href=[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex CompanyLink();

    [GeneratedRegex(@"<(?:p|div|span)\b[^>]*class=[""'][^""']*(?:job-search-card|base-search-card)__snippet[^""']*[""'][^>]*>(.*?)</(?:p|div|span)>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SnippetTag();

    [GeneratedRegex(@"<span\b[^>]*class=[""'][^""']*job-search-card__location[^""']*[""'][^>]*>(.*?)</span>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LocationTag();

    [GeneratedRegex(@"<time\b[^>]*datetime=[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex TimeTag();

    [GeneratedRegex(@"<img\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ImageTag();

    [GeneratedRegex(@"data-delayed-url=[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex DelayedUrl();

    [GeneratedRegex(@"<h3[^>]*description__job-criteria-subheader[^>]*>(.*?)</h3>\s*<span[^>]*description__job-criteria-text[^>]*>(.*?)</span>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CriteriaItem();

    [GeneratedRegex(@"<div\b[^>]*class=[""'][^""']*compensation__salary[^""']*[""'][^>]*>(.*?)</div>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SalaryTag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^([^\d\s]+) ?([\d,]+\.\d\d)(/\w+) - [^\d\s]+ ?([\d,]+\.\d\d)/\w+$")]
    private static partial Regex SalaryText();

    [GeneratedRegex(@"\$(?<!CAD \$)(?!(?:\d(?:\.\d+)?|[\d,.]+[kK])\s*to\b)(\d+(?:,\d+)?(?:\.\d+)?)([kK]?)\s*(?:[-—–]|to)\s*\$?(\d+(?:,\d+)?(?:\.\d+)?)([kK]?)(?![.,]?\d|(?i:[mb]|\s*(?:mm|[mb]illion))\b)")]
    private static partial Regex SalaryRange();
}
