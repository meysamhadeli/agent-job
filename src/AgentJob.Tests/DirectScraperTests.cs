using System.Text.Json;
using AgentJob.Api.Features.Crawler;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentJob.Tests;

public class DirectScraperTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 10, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Options with every pause at zero: the tests must not wait out the pacing.</summary>
    private static readonly CrawlerOptions FastPacing = new()
    {
        LinkedInSearchPageDelayMilliseconds = 0,
        RateLimitRetryDelaySeconds = 0,
    };

    private sealed class FakeHttp : ICrawlerHttp
    {
        private readonly Func<CrawlerHttpRequest, CrawlerHttpResult> _respond;

        public FakeHttp(Func<CrawlerHttpRequest, CrawlerHttpResult> respond) => _respond = respond;

        public List<CrawlerHttpRequest> Requests { get; } = [];

        public bool Rotates { get; init; }

        public Task<CrawlerHttpResult> SendAsync(CrawlerHttpRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(_respond(request));
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private const string LinkedInPage = """
        <ul>
          <li>
            <div class="base-card base-search-card base-search-card--link job-search-card" data-entity-urn="urn:li:jobPosting:4437821096">
              <div class="base-search-card__info">
                <h3 class="base-search-card__title">
                  Softwareentwickler (m/w/d) Backend (C#/.NET) - hybrid
                </h3>
                <h4 class="base-search-card__subtitle">
                  <a class="hidden-nested-link" href="https://de.linkedin.com/company/interface-ag?trk=public_jobs_jserp-result_job-search-card-subtitle">
                    InterFace AG &amp; Individualsoftware
                  </a>
                </h4>
                <div class="base-search-card__metadata">
                  <span class="job-search-card__location">
                    Munich, Bavaria, Germany
                  </span>
                  <time class="job-search-card__listdate" datetime="2026-04-03">3 weeks ago</time>
                </div>
              </div>
            </div>
          </li>
          <li>
            <div class="base-search-card job-search-card" data-entity-urn="urn:li:jobPosting:4438581367">
              <h3 class="base-search-card__title">Remote .NET Engineer</h3>
              <h4 class="base-search-card__subtitle"><a href="https://de.linkedin.com/company/other">Other GmbH</a></h4>
              <span class="job-search-card__location">Berlin, Germany</span>
              <time class="job-search-card__listdate--new" datetime="2026-05-01">1 week ago</time>
            </div>
          </li>
        </ul>
        """;

    private const string LinkedInJobPage = """
        <html><body>
        <img class="artdeco-entity-image" data-delayed-url="https://media.licdn.com/logo.png" alt="">
        <div class="compensation__salary">$117,000.00/yr - $234,000.00/yr</div>
        <div class="show-more-less-html__markup">
          <h2>About the role</h2>
          <p>Backend development in C# and .NET.</p>
          <div><p>Nested div stays inside the description.</p></div>
          <p>Contact jobs@example.com</p>
        </div>
        <ul>
          <li><h3 class="description__job-criteria-subheader">Employment type</h3><span class="description__job-criteria-text">Full-time</span></li>
          <li><h3 class="description__job-criteria-subheader">Seniority level</h3><span class="description__job-criteria-text">Mid-Senior level</span></li>
          <li><h3 class="description__job-criteria-subheader">Job function</h3><span class="description__job-criteria-text">Engineering</span></li>
          <li><h3 class="description__job-criteria-subheader">Industries</h3><span class="description__job-criteria-text">IT Services</span></li>
        </ul>
        </body></html>
        """;

    [Fact]
    public async Task LinkedIn_scraper_reads_the_search_page_cards()
    {
        var http = new FakeHttp(request =>
        {
            // The first page of a batch comes from the public search page (60 cards); the tests
            // answer both endpoints with the same two-card fixture.
            Assert.True(request.Url.Contains("/jobs/search?") || request.Url.Contains("seeMoreJobPostings/search"));
            // The guest search keeps the session cookies: measured, the read that replays the
            // cookies of a 429 answer passes while a fresh jar is refused again. The referer of
            // the jobs search page must not be sent: measured, that header alone turns a passing
            // read into HTTP 999.
            Assert.False(request.ClearCookies);
            Assert.NotNull(request.Headers);
            Assert.False(request.Headers!.ContainsKey("referer"));
            return new CrawlerHttpResult(200, LinkedInPage);
        });
        var scraper = new LinkedInBoardScraper(http, NullLogger.Instance, pageDelayMilliseconds: 0);

        var result = await scraper.ScrapeAsync(new CrawlerSearchRequest
        {
            SearchTerm = "C#",
            Location = "Germany",
            Sites = ["linkedin"],
            ResultsWanted = 25,
            HoursOld = 168,
            EasyApplyOnly = true,
        });

        Assert.Null(result.Error);
        Assert.Equal(2, result.Jobs.Count);
        var first = result.Jobs[0];
        Assert.Equal("li-4437821096", first.Id);
        Assert.Equal("linkedin", first.Site);
        Assert.Equal("Softwareentwickler (m/w/d) Backend (C#/.NET) - hybrid", first.Title);
        Assert.Equal("InterFace AG & Individualsoftware", first.Company);
        Assert.Equal("https://de.linkedin.com/company/interface-ag", first.CompanyUrl);
        Assert.Equal("Munich, Bavaria, Germany", first.Location);
        Assert.Equal(new DateOnly(2026, 4, 3), first.DatePosted);
        Assert.Equal("https://www.linkedin.com/jobs/view/4437821096", first.JobUrl);
        Assert.False(first.IsRemote);
        Assert.True(result.Jobs[1].IsRemote);
        Assert.Contains("/jobs/search?", http.Requests[0].Url);
        Assert.Contains("keywords=C%23", http.Requests[0].Url);
        Assert.Contains("location=Germany", http.Requests[0].Url);
        Assert.Contains("distance=50", http.Requests[0].Url);
        Assert.Contains("f_AL=true", http.Requests[0].Url);
        Assert.Contains("f_TPR=r604800", http.Requests[0].Url);
        Assert.Contains("start=0", http.Requests[0].Url);
    }

    [Fact]
    public async Task LinkedIn_scraper_reads_the_card_logo_and_snippet_without_a_job_page()
    {
        const string card = """
            <ul>
              <li>
                <div class="base-search-card job-search-card" data-entity-urn="urn:li:jobPosting:4437821096">
                  <div class="search-entity-media">
                    <img class="artdeco-entity-image artdeco-entity-image--square-4"
                         data-delayed-url="https://media.licdn.com/company-logo_100_100/acme.png"
                         data-ghost-url="https://static.licdn.com/aero-v1/sc/h/6puxblwmhnodu6fjircz4dn4h" alt>
                  </div>
                  <h3 class="base-search-card__title">C# Backend Developer</h3>
                  <h4 class="base-search-card__subtitle"><a href="https://de.linkedin.com/company/acme">Acme GmbH</a></h4>
                  <span class="job-search-card__location">Berlin, Germany</span>
                  <p class="job-search-card__snippet">Build services with C# and .NET.</p>
                  <time class="job-search-card__listdate" datetime="2026-05-01">1 week ago</time>
                </div>
              </li>
            </ul>
            """;
        var http = new FakeHttp(_ => new CrawlerHttpResult(200, card));
        var scraper = new LinkedInBoardScraper(http, NullLogger.Instance, pageDelayMilliseconds: 0);

        var result = await scraper.ScrapeAsync(new CrawlerSearchRequest { SearchTerm = "C#", ResultsWanted = 10 });

        var job = Assert.Single(result.Jobs);
        // The search card already carries the company logo and the preview text, so the job page
        // does not need to be read for them before the listing is scored.
        Assert.Equal("https://media.licdn.com/company-logo_100_100/acme.png", job.CompanyLogo);
        Assert.Equal("Build services with C# and .NET.", job.Description);
        // No job page was read for the logo or the text.
        Assert.DoesNotContain(http.Requests, request => request.Url.Contains("/jobs/view/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LinkedIn_scraper_waits_out_a_throttled_page_instead_of_losing_the_batch()
    {
        var calls = 0;
        var http = new FakeHttp(_ => ++calls == 1
            ? new CrawlerHttpResult(429, "")
            : new CrawlerHttpResult(200, LinkedInPage));
        var scraper = new LinkedInBoardScraper(http, NullLogger.Instance, pageDelayMilliseconds: 0, throttleDelaySeconds: 0);

        var result = await scraper.ScrapeAsync(new CrawlerSearchRequest
        {
            SearchTerm = "C#",
            Location = "Germany",
            ResultsWanted = 10,
        });

        Assert.Null(result.Error);
        Assert.Equal(2, result.Jobs.Count);
        // The throttled search page, the same page asked again, and one seeMore page that comes
        // back short and ends the batch.
        Assert.Equal(3, http.Requests.Count);
        Assert.Equal(http.Requests[0].Url, http.Requests[1].Url);
    }

    [Fact]
    public async Task LinkedIn_scraper_asks_a_page_without_cards_again()
    {
        var calls = 0;
        var http = new FakeHttp(_ => ++calls == 1
            ? new CrawlerHttpResult(200, "<html><body>Let's slow down</body></html>")
            : new CrawlerHttpResult(200, LinkedInPage));
        var scraper = new LinkedInBoardScraper(http, NullLogger.Instance, pageDelayMilliseconds: 0, throttleDelaySeconds: 0);

        var result = await scraper.ScrapeAsync(new CrawlerSearchRequest { SearchTerm = "C#", ResultsWanted = 10 });

        Assert.Null(result.Error);
        Assert.Equal(2, result.Jobs.Count);
        // The block page, the same page asked again, then one seeMore page that comes back short.
        Assert.Equal(3, http.Requests.Count);
        Assert.Equal(http.Requests[0].Url, http.Requests[1].Url);
    }

    [Fact]
    public async Task LinkedIn_scraper_paces_through_the_shared_pacer()
    {
        var calls = 0;
        var http = new FakeHttp(_ => ++calls <= 1
            ? new CrawlerHttpResult(429, "")
            : new CrawlerHttpResult(200, LinkedInPage));
        // Pacing at zero so the test does not wait the learned gap; the leases are still taken
        // and every refusal is reported to the address's learner.
        var pacer = new AgentJob.Api.Features.Listings.LinkedInPagePacer(
            new FixedTimeProvider(Now),
            Options.Create(new CrawlerOptions { LinkedInPageDelayMilliseconds = 0 }));
        var scraper = new LinkedInBoardScraper(http, NullLogger.Instance, pageDelayMilliseconds: 0, pacer: pacer);

        var result = await scraper.ScrapeAsync(new CrawlerSearchRequest { SearchTerm = "C#", ResultsWanted = 10 });

        Assert.Null(result.Error);
        Assert.Equal(2, result.Jobs.Count);
        // The refused search page was asked again (paced), the card page after it passed (which
        // clears the block count) and one seeMore page came back short and ended the batch.
        Assert.Equal(3, http.Requests.Count);
        Assert.Equal(http.Requests[0].Url, http.Requests[1].Url);
        Assert.Equal(0, pacer.ConsecutiveBlocks);
    }

    [Fact]
    public async Task LinkedIn_scraper_leaves_a_blocked_address_to_the_scan_cooldown()
    {
        // When the address stays refused after the pacer's single retry, the batch ends with the
        // error instead of asking the seeMore endpoint into the same block: the scan queues it
        // for the board's cooldown and asks the same offset again afterwards.
        var http = new FakeHttp(_ => new CrawlerHttpResult(429, ""));
        var pacer = new AgentJob.Api.Features.Listings.LinkedInPagePacer(
            new FixedTimeProvider(Now),
            Options.Create(new CrawlerOptions { LinkedInPageDelayMilliseconds = 0 }));
        var scraper = new LinkedInBoardScraper(http, NullLogger.Instance, pageDelayMilliseconds: 0, pacer: pacer);

        var result = await scraper.ScrapeAsync(new CrawlerSearchRequest { SearchTerm = "C#", ResultsWanted = 10 });

        Assert.Equal("response status code 429 (blocked: use a proxy)", result.Error);
        Assert.Empty(result.Jobs);
        Assert.Equal(1 + LinkedInBoardScraper.MaxPacedPageThrottles, http.Requests.Count);
        Assert.Equal(http.Requests[0].Url, http.Requests[1].Url);
        Assert.True(pacer.IsBlocked());
    }

    [Fact]
    public async Task LinkedIn_scraper_gives_up_after_the_throttle_retries()
    {
        var http = new FakeHttp(_ => new CrawlerHttpResult(429, ""));
        var scraper = new LinkedInBoardScraper(http, NullLogger.Instance, pageDelayMilliseconds: 0, throttleDelaySeconds: 0);

        var result = await scraper.ScrapeAsync(new CrawlerSearchRequest { SearchTerm = "C#", ResultsWanted = 10 });

        Assert.Equal("response status code 429 (blocked: use a proxy)", result.Error);
        Assert.Empty(result.Jobs);
        // The search page uses its own round of throttle retries, then the seeMore fallback from
        // the start of the results uses another one before the batch gives up.
        Assert.Equal(2 * (1 + LinkedInBoardScraper.MaxPageThrottleRetries), http.Requests.Count);
    }

    [Fact]
    public async Task LinkedIn_scraper_keeps_paging_when_the_search_page_returns_59_cards()
    {
        static string Cards(int from, int count) =>
            string.Concat(Enumerable.Range(from, count).Select(index =>
                $"""
                <li><div class="base-card base-search-card job-search-card" data-entity-urn="urn:li:jobPosting:{6000000000 + index}">
                  <h3 class="base-search-card__title">Job {index}</h3>
                  <h4 class="base-search-card__subtitle"><a href="https://de.linkedin.com/company/acme">Acme {index}</a></h4>
                  <span class="job-search-card__location">Berlin, Germany</span>
                </div></li>
                """));

        var http = new FakeHttp(request =>
        {
            if (request.Url.Contains("/jobs/search?"))
                return new CrawlerHttpResult(200, $"<ul>{Cards(0, 59)}</ul>");
            var start = int.Parse(System.Text.RegularExpressions.Regex.Match(request.Url, @"start=(\d+)").Groups[1].Value);
            // The board answers the exact offset asked for, so start=59 repeats the last card of
            // the search page and adds the nine after it.
            return new CrawlerHttpResult(200, $"<ul>{Cards(start, 10)}</ul>");
        });
        var scraper = new LinkedInBoardScraper(http, NullLogger.Instance, pageDelayMilliseconds: 0);

        var result = await scraper.ScrapeAsync(new CrawlerSearchRequest { SearchTerm = "C#", ResultsWanted = 69 });

        Assert.Null(result.Error);
        Assert.Equal(69, result.Jobs.Count);
        Assert.Equal(69, result.Jobs.Select(job => job.Id).Distinct().Count());
        Assert.Contains("start=59", http.Requests[1].Url);
    }

    [Fact]
    public async Task LinkedIn_scraper_reads_60_cards_from_the_search_page_then_pages_with_seemore()
    {
        static string Cards(int from, int count) =>
            string.Concat(Enumerable.Range(from, count).Select(index =>
                $"""
                <li><div class="base-card base-search-card job-search-card" data-entity-urn="urn:li:jobPosting:{5000000000 + index}">
                  <h3 class="base-search-card__title">Job {index}</h3>
                  <h4 class="base-search-card__subtitle"><a href="https://de.linkedin.com/company/acme">Acme {index}</a></h4>
                  <span class="job-search-card__location">Berlin, Germany</span>
                  <time class="job-search-card__listdate" datetime="2026-05-01">today</time>
                </div></li>
                """));

        var http = new FakeHttp(request =>
        {
            if (request.Url.Contains("/jobs/search?"))
                return new CrawlerHttpResult(200, $"<ul>{Cards(0, 60)}</ul>");
            // seeMoreJobPostings starts at the same offset the search page covered.
            var start = int.Parse(System.Text.RegularExpressions.Regex.Match(request.Url, @"start=(\d+)").Groups[1].Value);
            return new CrawlerHttpResult(200, $"<ul>{Cards(start, 10)}</ul>");
        });
        var scraper = new LinkedInBoardScraper(http, NullLogger.Instance, pageDelayMilliseconds: 0);

        var result = await scraper.ScrapeAsync(new CrawlerSearchRequest { SearchTerm = "C#", ResultsWanted = 75 });

        Assert.Null(result.Error);
        Assert.Equal(75, result.Jobs.Count);
        Assert.Equal(75, result.Jobs.Select(job => job.Id).Distinct().Count());
        // One search page request plus two seeMore pages instead of eight seeMore requests.
        Assert.Equal(3, http.Requests.Count);
        Assert.Contains("/jobs/search?", http.Requests[0].Url);
        Assert.Contains("seeMoreJobPostings/search", http.Requests[1].Url);
        Assert.Contains("start=60", http.Requests[1].Url);
        Assert.Contains("start=70", http.Requests[2].Url);
    }

    [Fact]
    public async Task LinkedIn_scraper_slices_the_search_page_into_batches_of_ten()
    {
        static string Cards(int from, int count) =>
            string.Concat(Enumerable.Range(from, count).Select(index =>
                $"""
                <li><div class="base-card base-search-card job-search-card" data-entity-urn="urn:li:jobPosting:{7000000000 + index}">
                  <h3 class="base-search-card__title">Job {index}</h3>
                  <h4 class="base-search-card__subtitle"><a href="https://de.linkedin.com/company/acme">Acme {index}</a></h4>
                  <span class="job-search-card__location">Berlin, Germany</span>
                  <time class="job-search-card__listdate" datetime="2026-05-01">today</time>
                </div></li>
                """));

        var http = new FakeHttp(_ => new CrawlerHttpResult(200, $"<ul>{Cards(0, 60)}</ul>"));
        var cache = new LinkedInSearchPageCache();
        var scraper = new LinkedInBoardScraper(http, NullLogger.Instance, pageDelayMilliseconds: 0, searchPageCache: cache);

        // A 10-job batch at the start of a 100-job term gets one slice of the 60-card search page,
        // and the next batches take their slices from the page cache: the term still costs the
        // same one page read while the desk fills batch by batch.
        var first = await scraper.ScrapeAsync(new CrawlerSearchRequest { SearchTerm = "C#", ResultsWanted = 10, MaxResults = 100 });
        var second = await scraper.ScrapeAsync(new CrawlerSearchRequest { SearchTerm = "C#", ResultsWanted = 10, MaxResults = 100, Offset = 10 });
        var third = await scraper.ScrapeAsync(new CrawlerSearchRequest { SearchTerm = "C#", ResultsWanted = 10, MaxResults = 100, Offset = 20 });

        Assert.Null(first.Error);
        Assert.Equal(10, first.Jobs.Count);
        Assert.Equal(10, second.Jobs.Count);
        Assert.Equal(10, third.Jobs.Count);
        Assert.Empty(first.Jobs.Select(job => job.Id).Intersect(second.Jobs.Select(job => job.Id)));
        Assert.Empty(second.Jobs.Select(job => job.Id).Intersect(third.Jobs.Select(job => job.Id)));
        Assert.Single(http.Requests);
        Assert.Contains("/jobs/search?", http.Requests[0].Url);
    }

    [Fact]
    public async Task LinkedIn_details_fill_description_pay_logo_and_criteria()
    {
        var http = new FakeHttp(request =>
            request.Url.Contains("/jobs/view/4437821096")
                ? new CrawlerHttpResult(200, LinkedInJobPage, FinalUrl: "https://www.linkedin.com/jobs/view/4437821096")
                : request.Url.Contains("/jobs/view/4438581367")
                    ? new CrawlerHttpResult(200, LinkedInJobPage, FinalUrl: "https://www.linkedin.com/jobs/view/4438581367")
                    : new CrawlerHttpResult(200, LinkedInPage));
        var scraper = new LinkedInBoardScraper(http, NullLogger.Instance, pageDelayMilliseconds: 0);

        var result = await scraper.ScrapeAsync(new CrawlerSearchRequest
        {
            SearchTerm = "C#",
            ResultsWanted = 25,
            FetchDescriptions = true,
            IndeedCountry = "germany",
        });

        var job = result.Jobs[0];
        Assert.Contains("Backend development in C# and .NET.", job.Description);
        Assert.Contains("Nested div stays inside the description.", job.Description);
        Assert.Equal("jobs@example.com", job.Emails);
        Assert.Equal("yearly", job.SalaryInterval);
        Assert.Equal(117000m, job.SalaryMin);
        Assert.Equal(234000m, job.SalaryMax);
        Assert.Equal("USD", job.SalaryCurrency);
        Assert.Equal("fulltime", job.JobType);
        Assert.Equal("mid-senior level", job.JobLevel);
        Assert.Equal("Engineering", job.JobFunction);
        Assert.Equal("IT Services", job.CompanyIndustry);
        Assert.Equal("https://media.licdn.com/logo.png", job.CompanyLogo);
    }

    [Fact]
    public void LinkedIn_salary_parse_and_guess_read_the_posting_salary()
    {
        var parsed = LinkedInBoardScraper.ParseSalary("$117,000.00/yr - $234,000.00/yr");
        Assert.NotNull(parsed);
        Assert.Equal("yearly", parsed!.Interval);
        Assert.Equal(117000m, parsed.MinAmount);
        Assert.Equal(234000m, parsed.MaxAmount);
        Assert.Equal("USD", parsed.Currency);

        var hourly = LinkedInBoardScraper.GuessSalary("The pay is $40 - $60 per hour.");
        Assert.NotNull(hourly);
        Assert.Equal("hourly", hourly!.Interval);
        Assert.Equal(40m, hourly.MinAmount);
        Assert.Equal(60m, hourly.MaxAmount);

        var yearly = LinkedInBoardScraper.GuessSalary("Compensation: $120,000 - $150,000.");
        Assert.NotNull(yearly);
        Assert.Equal("yearly", yearly!.Interval);
        Assert.Equal(120000m, yearly.MinAmount);

        Assert.Null(LinkedInBoardScraper.GuessSalary("No salary here."));
    }

    [Fact]
    public void Indeed_filters_cover_the_search_options()
    {
        var warnings = new List<string>();
        var filters = IndeedBoardScraper.BuildFilters(new CrawlerSearchRequest
        {
            HoursOld = 168,
            JobType = "contract",
            RemoteOnly = true,
            EasyApplyOnly = true,
        }, "germany", warnings);

        Assert.Contains("date: { field: \"dateOnIndeed\", start: \"168h\" }", filters);
        Assert.Contains("composite: { filters: [", filters);
        Assert.Contains("keys: [\"NJXCK\"]", filters);
        Assert.Contains("keys: [\"T9BXE\"]", filters);
        Assert.Contains("keys: [\"T65DZ\"]", filters);
        Assert.Contains("operation: OR", filters);
        Assert.Contains("keys: [\"DSQF7\"]", filters);
        Assert.Contains("keys: [\"PAXZC\"], match: MUST_NOT", filters);
        Assert.Contains("indeedApplyScope", filters);
        Assert.Empty(warnings);

        var japan = new List<string>();
        var japanFilters = IndeedBoardScraper.BuildFilters(
            new CrawlerSearchRequest { JobType = "fulltime" }, "japan", japan);
        Assert.Contains("composite", japanFilters);
        Assert.Contains("CF3CP", japanFilters);
        Assert.Contains("5QWDV", japanFilters);

        var unsupported = new List<string>();
        var other = IndeedBoardScraper.BuildFilters(
            new CrawlerSearchRequest { JobType = "other" }, "usa", unsupported);
        Assert.Equal("", other);
        Assert.Contains("job_type other isn't supported, ignoring it", unsupported.Single());
    }

    [Fact]
    public void Indeed_query_uses_the_mobile_graphql_api()
    {
        var filters = IndeedBoardScraper.BuildFilters(new CrawlerSearchRequest { HoursOld = 24 }, "usa", []);
        var query = IndeedBoardScraper.BuildQuery(new CrawlerSearchRequest
        {
            SearchTerm = "C# \"senior\"",
            Location = "Munich",
        }, filters, "cursor-2");

        Assert.Contains("query GetJobData", query);
        Assert.Contains("what: \"C# \\\"senior\\\"\"", query);
        Assert.Contains("location: {where: \"Munich\", radius: 50, radiusUnit: MILES}", query);
        Assert.Contains("limit: 100", query);
        Assert.Contains("cursor: \"cursor-2\"", query);
        Assert.Contains("start: \"24h\"", query);
    }

    [Fact]
    public void Indeed_process_job_maps_the_search_result()
    {
        using var document = JsonDocument.Parse("""
            {
              "key": "abc123",
              "title": "Backend Engineer",
              "sourceEmployerName": "Source GmbH",
              "dateOnIndeed": 1700000000000,
              "description": { "html": "<p>We use <b>C#</b> and .NET. Write to jobs@example.com</p>" },
              "location": { "countryCode": "DE", "admin1Code": "BY", "city": "Munich" },
              "compensation": {
                "baseSalary": { "unitOfWork": "HOUR", "range": { "min": 40, "max": 60 } },
                "currencyCode": "EUR"
              },
              "attributes": [{ "key": "CF3CP" }, { "key": "DSQF7" }],
              "employer": {
                "name": "Example GmbH",
                "relativeCompanyPageUrl": "/cmp/Example",
                "ugcStats": { "ratings": { "overallRating": { "value": 4.2, "count": 120 } } },
                "dossier": {
                  "employerDetails": {
                    "addresses": ["Musterstr. 1, Munich"],
                    "industry": "Iv1_Software_Development",
                    "employeesLocalizedLabel": "201-500 employees",
                    "revenueLocalizedLabel": "$50M",
                    "briefDescription": "Example builds software."
                  },
                  "images": { "squareLogoUrl": "https://cdn.example/logo.png" },
                  "links": { "corporateWebsite": "https://example.com" }
                }
              },
              "recruit": { "viewJobUrl": "https://www.indeed.com/viewjob?jk=abc123" }
            }
            """);

        var job = IndeedBoardScraper.ProcessJob(
            document.RootElement, new CrawlerSearchRequest { IndeedCountry = "germany" }, "germany", "https://de.indeed.com");

        Assert.NotNull(job);
        Assert.Equal("in-abc123", job!.Id);
        Assert.Equal("indeed", job.Site);
        Assert.Equal("Backend Engineer", job.Title);
        Assert.Equal("Example GmbH", job.Company);
        Assert.Equal("https://de.indeed.com/cmp/Example", job.CompanyUrl);
        Assert.Equal("https://example.com", job.CompanyUrlDirect);
        Assert.Equal("Munich, BY, Germany", job.Location);
        Assert.Contains("**C#**", job.Description);
        Assert.Contains(".NET", job.Description);
        Assert.Equal("jobs@example.com", job.Emails);
        Assert.Equal("hourly", job.SalaryInterval);
        Assert.Equal(40m, job.SalaryMin);
        Assert.Equal(60m, job.SalaryMax);
        Assert.Equal("EUR", job.SalaryCurrency);
        Assert.Equal("fulltime", job.JobType);
        Assert.True(job.IsRemote);
        Assert.Equal(DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(1700000000).UtcDateTime), job.DatePosted);
        Assert.Equal("https://de.indeed.com/viewjob?jk=abc123", job.JobUrl);
        Assert.Null(job.JobUrlDirect);
        Assert.Equal("Musterstr. 1, Munich", job.CompanyAddresses);
        Assert.Equal("Software Development", job.CompanyIndustry);
        Assert.Equal("201-500 employees", job.CompanyNumEmployees);
        Assert.Equal("$50M", job.CompanyRevenue);
        Assert.Equal("Example builds software.", job.CompanyDescription);
        Assert.Equal("https://cdn.example/logo.png", job.CompanyLogo);
        Assert.Equal(4.2m, job.CompanyRating);
        Assert.Equal(120, job.CompanyReviewsCount);
        // No employer apply link: the posting is applied to on Indeed itself.
        Assert.True(job.EasyApply);
    }

    [Fact]
    public async Task Indeed_easy_apply_only_drops_employer_site_postings()
    {
        const string payload = """
            {
              "data": {
                "jobSearch": {
                  "pageInfo": { "nextCursor": null },
                  "results": [
                    { "job": { "key": "native1", "title": "C# Developer", "dateOnIndeed": 1700000000000,
                        "description": { "html": "<p>C#</p>" }, "location": { "countryCode": "DE" },
                        "attributes": [{ "key": "DSQF7" }],
                        "recruit": { "viewJobUrl": "https://de.indeed.com/viewjob?jk=native1" } } },
                    { "job": { "key": "extern1", "title": ".NET Developer", "dateOnIndeed": 1700000000000,
                        "description": { "html": "<p>.NET</p>" }, "location": { "countryCode": "DE" },
                        "attributes": [{ "key": "DSQF7" }],
                        "recruit": { "viewJobUrl": "https://jobs.example.com/apply/extern1" } } }
                  ]
                }
              }
            }
            """;
        var http = new FakeHttp(_ => new CrawlerHttpResult(200, payload));
        var scraper = new IndeedBoardScraper(http, NullLogger.Instance);

        var all = await scraper.ScrapeAsync(new CrawlerSearchRequest
        {
            SearchTerm = "C#",
            Sites = ["indeed"],
            ResultsWanted = 10,
            IndeedCountry = "germany",
        });
        Assert.Equal(2, all.Jobs.Count);
        Assert.True(all.Jobs.Single(job => job.Id == "in-native1").EasyApply);
        var external = all.Jobs.Single(job => job.Id == "in-extern1");
        Assert.False(external.EasyApply);
        Assert.Equal("https://jobs.example.com/apply/extern1", external.JobUrlDirect);

        var easy = await scraper.ScrapeAsync(new CrawlerSearchRequest
        {
            SearchTerm = "C#",
            Sites = ["indeed"],
            ResultsWanted = 10,
            IndeedCountry = "germany",
            EasyApplyOnly = true,
        });
        var job = Assert.Single(easy.Jobs);
        Assert.Equal("in-native1", job.Id);
    }

    private const string XingSearchPage = """
        <article data-testid="job-search-result" aria-label="Senior .NET Developer">
          <a href="/jobs/senior-net-developer-berlin-123456"><img src="https://www.xing.com/imagecache/logo.jpg" alt=""></a>
          <h2 data-testid="job-teaser-list-title">Senior .NET Developer</h2>
          <p data-xds="BodyCopy">Example GmbH</p>
          <p data-xds="BodyCopy">Berlin + 2 weitere</p>
          <span data-xds="Marker"><span data-xds="BodyCopy">Vollzeit | 64.000 € – 88.000 € | Dringend gesucht</span></span>
          <ul>
            <li>Build APIs with C#</li>
            <li>Own the .NET platform</li>
          </ul>
          <button aria-label="Einfach bewerben"><span>Einfach bewerben</span></button>
          <time dateTime="2026-05-08T09:00:00Z"></time>
        </article>
        """;

    private const string XingJobPage = """
        <html><head>
        <script type="application/ld+json">
        {
          "@context": "https://schema.org",
          "@type": "JobPosting",
          "title": "Senior .NET Developer",
          "description": "\n null\n <h2>Deine Aufgaben</h2><ul><li>Build APIs with <strong>C#</strong></li><li>Own the .NET platform</li></ul><p>Contact us: jobs@example.com</p>",
          "datePosted": "2026-05-08T09:00:00Z",
          "directApply": true,
          "url": "https://www.xing.com/jobs/senior-net-developer-berlin-123456",
          "employmentType": "FULL_TIME",
          "industry": "IT Services",
          "jobLocation": { "address": { "addressLocality": "Berlin", "addressRegion": "Berlin", "addressCountry": "DE" } },
          "hiringOrganization": {
            "name": "Example GmbH",
            "url": "https://example.com",
            "logo": "https://cdn.example/logo.png"
          }
        }
        </script>
        </head><body></body></html>
        """;

    [Fact]
    public void Xing_search_url_encodes_the_query_and_page()
    {
        var url = XingBoardScraper.BuildSearchUrl(new CrawlerSearchRequest
        {
            SearchTerm = "C# .NET",
            Location = "Berlin",
        }, 2);

        Assert.Equal("https://www.xing.com/jobs/search?keywords=C%23%20.NET&location=Berlin&radius=50&page=2", url);
    }

    [Fact]
    public async Task Xing_scraper_maps_cards_and_job_page_details()
    {
        var http = new FakeHttp(request => request.Url.Contains("/jobs/search")
            ? new CrawlerHttpResult(200, XingSearchPage)
            : new CrawlerHttpResult(200, XingJobPage));
        var scraper = new XingBoardScraper(http, NullLogger.Instance, new FixedTimeProvider(Now));

        var result = await scraper.ScrapeAsync(new CrawlerSearchRequest
        {
            SearchTerm = "C# .NET",
            Location = "Berlin",
            Sites = ["xing"],
            ResultsWanted = 5,
            // ScanService asks direct boards without detail reads (they return complete records):
            // Xing still reads each job page itself to complete the card.
            FetchDescriptions = false,
            JobType = "fulltime",
            RemoteOnly = true,
            EasyApplyOnly = true,
        });

        Assert.Null(result.Error);
        Assert.Contains(result.Warnings, warning => warning.Contains("is_remote isn't supported"));
        Assert.Contains(result.Warnings, warning => warning.Contains("job_type isn't supported"));
        var job = Assert.Single(result.Jobs);
        Assert.Equal("xing-123456", job.Id);
        Assert.Equal("xing", job.Site);
        Assert.Equal("Senior .NET Developer", job.Title);
        Assert.Equal("Example GmbH", job.Company);
        Assert.Equal("https://example.com", job.CompanyUrl);
        Assert.Equal("https://cdn.example/logo.png", job.CompanyLogo);
        Assert.Equal("Berlin, Berlin, Germany", job.Location);
        Assert.Equal("https://www.xing.com/jobs/senior-net-developer-berlin-123456", job.JobUrl);
        Assert.Equal(new DateOnly(2026, 5, 8), job.DatePosted);
        Assert.Equal("fulltime", job.JobType);
        Assert.False(job.IsRemote);
        Assert.Equal("yearly", job.SalaryInterval);
        Assert.Equal(64000m, job.SalaryMin);
        Assert.Equal(88000m, job.SalaryMax);
        Assert.Equal("EUR", job.SalaryCurrency);
        Assert.Equal("estimated", job.SalarySource);
        Assert.Equal("IT Services", job.CompanyIndustry);
        Assert.Contains("## Deine Aufgaben", job.Description);
        Assert.Contains("• Build APIs with **C#**", job.Description);
        Assert.Equal("jobs@example.com", job.Emails);
        // Applied on Xing itself: no employer apply link is stored, Apply stays on the posting.
        Assert.Null(job.JobUrlDirect);
        // First page, then one detail read, then page 2 repeats the same card and stops.
        Assert.Equal(3, http.Requests.Count);
    }

    [Fact]
    public async Task Xing_scraper_slices_a_search_into_disjoint_batches()
    {
        // One search page of 8 easy-apply cards, then an empty page 2 (the end of the results).
        // The batches of a term continue the same search through the shared state, so each one
        // starts where the previous stopped: an offset counted in returned postings cannot land
        // back on cards the previous batch already read (measured: 30 returned, 14 distinct).
        var cards = string.Concat(Enumerable.Range(1, 8)
            .Select(n => XingCard($"{100 + n}", $"Engineer {n}", "<button aria-label=\"Einfach bewerben\"></button>")));
        var http = new FakeHttp(request => request.Url.Contains("/jobs/search")
            ? (request.Url.Contains("page=1") ? new CrawlerHttpResult(200, cards) : new CrawlerHttpResult(200, "<html></html>"))
            : new CrawlerHttpResult(200, XingPage(request.Url.Split('/').Last().Split('-')[0], true, "{\"__typename\":\"JobXingApplication\"}")));
        var cache = new XingSearchCache(new FixedTimeProvider(Now));
        var scraper = new XingBoardScraper(http, NullLogger.Instance, new FixedTimeProvider(Now), 0, cache);
        var request = new CrawlerSearchRequest
        {
            SearchTerm = "C# .NET",
            Location = "Berlin",
            Sites = ["xing"],
            ResultsWanted = 3,
            EasyApplyOnly = true,
        };

        var first = await scraper.ScrapeAsync(request with { Offset = 0 });
        var second = await scraper.ScrapeAsync(request with { Offset = 3 });
        var third = await scraper.ScrapeAsync(request with { Offset = 6 });

        var ids = first.Jobs.Concat(second.Jobs).Concat(third.Jobs).Select(job => job.Id).ToList();
        Assert.Equal(8, ids.Count);
        Assert.Equal(8, ids.Distinct().Count());
        Assert.Equal(3, first.Jobs.Count);
        Assert.Equal(2, third.Jobs.Count);
        // The search page is read once for the whole term (plus the empty page 2 that ends it)
        // and each job page once: the batches do not re-read anything.
        Assert.Equal(10, http.Requests.Count);
    }

    private static string XingCard(string id, string title, string applyButton) => $$"""
        <article data-testid="job-search-result" aria-label="{{title}}">
          <a href="/jobs/{{id}}-{{id}}"><img src="https://www.xing.com/imagecache/logo.jpg" alt=""></a>
          <h2 data-testid="job-teaser-list-title">{{title}}</h2>
          <p data-xds="BodyCopy">Example GmbH</p>
          <p data-xds="BodyCopy">Berlin</p>
          <time dateTime="2026-05-08T09:00:00Z"></time>
          {{applyButton}}
        </article>
        """;

    private static string XingPage(string jobId, bool directApply, string applicationJson) => XingJobPageTemplate
        .Replace("__JOBID__", jobId)
        .Replace("__DIRECT__", directApply ? "true" : "false")
        .Replace("__APPLICATION__", applicationJson);

    private const string XingJobPageTemplate = """
        <html><head>
        <script type="application/ld+json">
        {
          "@context": "https://schema.org",
          "@type": "JobPosting",
          "title": "Senior .NET Developer",
          "description": "<p>Build the .NET backend with C#.</p>",
          "datePosted": "2026-05-08T09:00:00Z",
          "directApply": __DIRECT__,
          "url": "https://www.xing.com/jobs/senior-net-developer-__JOBID__",
          "hiringOrganization": { "name": "Example GmbH" }
        }
        </script>
        <script id="runtime-config">window.crate = {"serverData":{"APOLLO_STATE":{
          "Query":{"job":{"__ref":"VisibleJob:__JOBID__.abc123"}},
          "VisibleJob:__JOBID__.abc123":{"__typename":"VisibleJob","id":"__JOBID__.abc123","similarJobs":{"__typename":"SimilarJobs","collection":[]},"application":__APPLICATION__}
        }}}</script>
        </head><body></body></html>
        """;

    [Fact]
    public async Task Xing_easy_apply_drops_postings_that_apply_on_the_employer_site()
    {
        var search = XingCard("111", "Easy .NET Developer", "<button aria-label=\"Einfach bewerben\"><span>Einfach bewerben</span></button>")
            + XingCard("222", "External .NET Developer", "<button aria-label=\"Zur Arbeitgeber-Website\"><span>Zur Arbeitgeber-Website</span></button>");
        var easyPage = XingPage("111", true, "{\"__typename\":\"JobXingApplication\"}");
        var http = new FakeHttp(request =>
        {
            if (request.Url.Contains("/jobs/search")) return new CrawlerHttpResult(200, search);
            return request.Url.EndsWith("-111") || request.Url.Contains("-111")
                ? new CrawlerHttpResult(200, easyPage)
                : new CrawlerHttpResult(200, XingPage("222", false, "{\"__typename\":\"UrlApplication\",\"applyUrl\":\"https:\\u002F\\u002Fjobs.example.com\\u002Fapply\\u002F222\"}"));
        });
        var scraper = new XingBoardScraper(http, NullLogger.Instance, new FixedTimeProvider(Now));

        var result = await scraper.ScrapeAsync(new CrawlerSearchRequest
        {
            SearchTerm = "C# .NET",
            Location = "Berlin",
            Sites = ["xing"],
            ResultsWanted = 5,
            EasyApplyOnly = true,
        });

        Assert.Null(result.Error);
        var job = Assert.Single(result.Jobs);
        Assert.Equal("xing-111", job.Id);
        Assert.True(job.EasyApply);
        // The card that only links to the employer is skipped before its page is read: one
        // search page, one job page, then the repeat page ends the term.
        Assert.Equal(3, http.Requests.Count);
        Assert.DoesNotContain(http.Requests, request => request.Url.Contains("-222"));
    }

    [Fact]
    public async Task Xing_external_apply_url_is_the_direct_url_and_is_dropped_for_easy_apply_only()
    {
        // No apply button on the card: only the job page can say how the posting is applied to.
        var search = XingCard("333", "Senior .NET Developer", "");
        var page = XingPage("333", false, "{\"__typename\":\"UrlApplication\",\"applyUrl\":\"https:\\u002F\\u002Fjobs.example.com\\u002Fapply\\u002F333\"}");
        var all = new FakeHttp(request => request.Url.Contains("/jobs/search")
            ? new CrawlerHttpResult(200, search)
            : new CrawlerHttpResult(200, page));

        var scraper = new XingBoardScraper(all, NullLogger.Instance, new FixedTimeProvider(Now));
        var result = await scraper.ScrapeAsync(new CrawlerSearchRequest
        {
            SearchTerm = "C# .NET",
            Location = "Berlin",
            Sites = ["xing"],
            ResultsWanted = 5,
        });

        var job = Assert.Single(result.Jobs);
        Assert.Equal("https://jobs.example.com/apply/333", job.JobUrlDirect);
        Assert.Equal("https://www.xing.com/jobs/333-333", job.JobUrl);
        Assert.False(job.EasyApply);
        var detail = XingBoardScraper.ParseJobPosting(page, "333");
        Assert.NotNull(detail);
        Assert.False(detail!.DirectApply);

        var easyOnly = await scraper.ScrapeAsync(new CrawlerSearchRequest
        {
            SearchTerm = "C# .NET",
            Location = "Berlin",
            Sites = ["xing"],
            ResultsWanted = 5,
            EasyApplyOnly = true,
        });
        Assert.Empty(easyOnly.Jobs);
    }

    [Fact]
    public void Xing_job_page_company_profile_link_is_not_an_employer_website()
    {
        var html = XingJobPage.Replace("https://example.com", "https://www.xing.com/pages/example");
        var detail = XingBoardScraper.ParseJobPosting(html);

        Assert.NotNull(detail);
        Assert.Null(detail!.CompanyUrl);
    }

    [Fact]
    public void Xing_job_page_states_whether_the_posting_applies_on_xing()
    {
        var external = XingPage("444", false, "{\"__typename\":\"UrlApplication\",\"applyUrl\":\"https://jobs.example.com/apply/444\"}");
        var native = XingPage("555", true, "{\"__typename\":\"JobXingCustomApplication\"}");

        Assert.False(XingBoardScraper.ParseJobPosting(external, "444")!.DirectApply);
        Assert.True(XingBoardScraper.ParseJobPosting(native, "555")!.DirectApply);
    }

    [Fact]
    public async Task Xing_scraper_drops_jobs_older_than_hours_old()
    {
        var http = new FakeHttp(_ => new CrawlerHttpResult(200, XingSearchPage));
        var scraper = new XingBoardScraper(http, NullLogger.Instance, new FixedTimeProvider(Now));

        var result = await scraper.ScrapeAsync(new CrawlerSearchRequest
        {
            SearchTerm = "C#",
            Location = "Berlin",
            Sites = ["xing"],
            ResultsWanted = 5,
            HoursOld = 24,
        });

        // The card is from 2026-05-08 and Now is 2026-05-10, so nothing survives a 24 h window.
        Assert.Empty(result.Jobs);
    }

    [Fact]
    public async Task Indeed_easy_apply_only_keeps_postings_applied_to_on_indeed()
    {
        static string Card(string key, string viewJobUrl) => $$"""
            {
              "key": "{{key}}",
              "title": "Backend Engineer",
              "sourceEmployerName": "Example GmbH",
              "dateOnIndeed": 1700000000000,
              "description": { "html": "<p>We use <b>C#</b>.</p>" },
              "location": { "countryCode": "DE", "city": "Munich" },
              "recruit": { "viewJobUrl": "{{viewJobUrl}}" }
            }
            """;
        // The Indeed apply filter also returns employer-site postings; only the one without an
        // employer apply link is handed out when Easy apply only is on.
        var json = $$"""
            {
              "data": {
                "jobSearch": {
                  "pageInfo": { "nextCursor": null },
                  "results": [
                    { "job": {{Card("native1", "https://de.indeed.com/viewjob?jk=native1")}} },
                    { "job": {{Card("extern1", "https://jobs.example.com/apply/1")}} }
                  ]
                }
              }
            }
            """;
        var http = new FakeHttp(_ => new CrawlerHttpResult(200, json));
        var scraper = new IndeedBoardScraper(http, NullLogger.Instance);

        var all = await scraper.ScrapeAsync(new CrawlerSearchRequest
        {
            SearchTerm = "C#",
            Sites = ["indeed"],
            ResultsWanted = 25,
            IndeedCountry = "germany",
        });
        Assert.Equal(2, all.Jobs.Count);
        Assert.True(all.Jobs.Single(job => job.Id == "in-native1").EasyApply);
        Assert.False(all.Jobs.Single(job => job.Id == "in-extern1").EasyApply);

        var easyOnly = await scraper.ScrapeAsync(new CrawlerSearchRequest
        {
            SearchTerm = "C#",
            Sites = ["indeed"],
            ResultsWanted = 25,
            IndeedCountry = "germany",
            EasyApplyOnly = true,
        });
        var kept = Assert.Single(easyOnly.Jobs);
        Assert.Equal("in-native1", kept.Id);
    }

    [Fact]
    public async Task Direct_provider_combines_boards_and_marks_records_complete()
    {
        const string indeedJson = """
            {
              "data": {
                "jobSearch": {
                  "pageInfo": { "nextCursor": null },
                  "results": [
                    {
                      "job": {
                        "key": "abc123",
                        "title": "Backend Engineer",
                        "sourceEmployerName": "Source GmbH",
                        "dateOnIndeed": 1700000000000,
                        "description": { "html": "<p>We use <b>C#</b>.</p>" },
                        "location": { "countryCode": "DE", "admin1Code": "BY", "city": "Munich" },
                        "compensation": {
                          "baseSalary": { "unitOfWork": "HOUR", "range": { "min": 40, "max": 60 } },
                          "currencyCode": "EUR"
                        },
                        "attributes": [{ "key": "CF3CP" }],
                        "employer": { "name": "Example GmbH", "relativeCompanyPageUrl": "/cmp/Example" },
                        "recruit": { "viewJobUrl": "https://de.indeed.com/viewjob?jk=abc123" }
                      }
                    }
                  ]
                }
              }
            }
            """;
        var http = new FakeHttp(request =>
            request.Url.Contains("apis.indeed.com")
                ? new CrawlerHttpResult(200, indeedJson)
                : new CrawlerHttpResult(200, LinkedInPage));
        var provider = new BoardsCrawlerSearchProvider(
            Options.Create(FastPacing),
            null,
            NullLogger<BoardsCrawlerSearchProvider>.Instance,
            new FixedTimeProvider(Now),
            (_, _) => http);

        var response = await provider.SearchAsync(new CrawlerSearchRequest
        {
            SearchTerm = "C#",
            Location = "Germany",
            Sites = ["linkedin", "indeed"],
            ResultsWanted = 25,
            IndeedCountry = "germany",
        });

        Assert.True(response.Complete);
        Assert.Equal(2, response.Counts["linkedin"]);
        Assert.Equal(1, response.Counts["indeed"]);
        Assert.Equal(3, response.Jobs.Count);
        Assert.Empty(response.Errors);

        var indeed = response.Jobs.Single(job => job.Site == "indeed");
        // enforce_annual_salary=true turns the hourly pay into a yearly figure.
        Assert.Equal("yearly", indeed.SalaryInterval);
        Assert.Equal(40m * 2080, indeed.SalaryMin);
        Assert.Equal(60m * 2080, indeed.SalaryMax);
        Assert.Contains("\"id\":\"in-abc123\"", indeed.RawJson);
        Assert.Contains("\"salary_source\":\"direct_data\"", indeed.RawJson);

        var details = await provider.GetDetailsAsync(response.SearchId, ["in-abc123", "missing"]);
        Assert.Single(details.Jobs);
        Assert.Equal("in-abc123", details.Jobs[0].Id);
        Assert.Equal(["missing"], details.NotFound);
    }

    [Fact]
    public async Task Direct_provider_maps_site_errors_and_warnings()
    {
        var http = new FakeHttp(_ => new CrawlerHttpResult(429, ""));
        var provider = new BoardsCrawlerSearchProvider(
            Options.Create(FastPacing),
            null,
            NullLogger<BoardsCrawlerSearchProvider>.Instance,
            new FixedTimeProvider(Now),
            (_, _) => http);

        var response = await provider.SearchAsync(new CrawlerSearchRequest
        {
            SearchTerm = "C#",
            Sites = ["linkedin", "naukri"],
            ResultsWanted = 25,
        });

        Assert.True(response.Complete);
        Assert.Equal("response status code 429 (blocked: use a proxy)", response.Errors["linkedin"]);
        Assert.Contains("naukri", response.Errors["naukri"]);
        Assert.Empty(response.Jobs);
        Assert.Equal(0, response.Counts["linkedin"]);
    }

    [Fact]
    public async Task Direct_provider_reports_proxy_errors_for_readable_board_error()
    {
        var http = new FakeHttp(_ => new CrawlerHttpResult(0, "", "ProxyError: Unable to connect to proxy http://dead.local:8080: connection refused"));
        var provider = new BoardsCrawlerSearchProvider(
            Options.Create(FastPacing),
            null,
            NullLogger<BoardsCrawlerSearchProvider>.Instance,
            new FixedTimeProvider(Now),
            (_, _) => http);

        var response = await provider.SearchAsync(new CrawlerSearchRequest
        {
            SearchTerm = "C#",
            Sites = ["indeed"],
            ResultsWanted = 25,
        });

        Assert.Contains("Unable to connect to proxy", response.Errors["indeed"]);
        Assert.Equal("http://dead.local:8080", ProxyPool.Culprit(response.Errors["indeed"], ["http://dead.local:8080"]));
    }

    [Fact]
    public async Task Indeed_region_block_is_reported_as_a_board_error_not_a_rate_limit()
    {
        // Indeed answers HTTP 403/429 with this plain-text body outside the countries it serves.
        // The scan must not wait out a cooldown for it, so the message may not look like a 429.
        const string body = "Indeed does not provide services in your region.";
        var http = new FakeHttp(_ => new CrawlerHttpResult(429, body));
        var scraper = new IndeedBoardScraper(http, NullLogger.Instance);

        var result = await scraper.ScrapeAsync(new CrawlerSearchRequest
        {
            SearchTerm = "C#",
            Location = "Germany",
            Sites = ["indeed"],
            ResultsWanted = 40,
            IndeedCountry = "germany",
        });

        Assert.NotNull(result.Error);
        Assert.Contains("does not provide services in your region", result.Error);
        Assert.Contains("Settings → Proxy", result.Error);
        Assert.DoesNotContain("429", result.Error);
        Assert.DoesNotContain("blocked", result.Error);
        Assert.Empty(result.Jobs);
        Assert.Single(http.Requests);
    }

    [Fact]
    public void Each_board_has_its_own_scraper_strategy()
    {
        // Every board is crawled in the same small batches: a 40-job term is two batches, each
        // saved to the feed as it arrives.
        Assert.True(BoardStrategy.LinkedIn.SmallBatches);
        Assert.True(BoardStrategy.Indeed.SmallBatches);
        Assert.True(BoardStrategy.Xing.SmallBatches);
        // LinkedIn and Xing answer 429 for a burst: the pause is waited out and retried.
        Assert.True(BoardStrategy.LinkedIn.WaitsOutRateLimits);
        Assert.True(BoardStrategy.Xing.WaitsOutRateLimits);
        // Indeed has no rate limit: a failure is reported at once, no sleep, no cooldown.
        Assert.False(BoardStrategy.Indeed.WaitsOutRateLimits);

        var http = new FakeHttp(_ => new CrawlerHttpResult(403, ""));
        var log = NullLogger.Instance;
        Assert.IsType<LinkedInBoardScraper>(BoardStrategy.For("LinkedIn").CreateScraper(http, log, new FixedTimeProvider(Now), FastPacing));
        Assert.IsType<IndeedBoardScraper>(BoardStrategy.For("indeed").CreateScraper(http, log, new FixedTimeProvider(Now), FastPacing));
        Assert.IsType<XingBoardScraper>(BoardStrategy.For("xing").CreateScraper(http, log, new FixedTimeProvider(Now), FastPacing));
        Assert.Null(BoardStrategy.For("naukri").CreateScraper(http, log, new FixedTimeProvider(Now), FastPacing));
    }

    [Fact]
    public void Direct_provider_keeps_a_separate_http_session_per_board()
    {
        // Each board keeps its own cookie jar and connection pool: LinkedIn/Indeed/Xing
        // never share session cookies, while the batches of one board reuse its session.
        var provider = new BoardsCrawlerSearchProvider(
            Options.Create(FastPacing),
            null,
            NullLogger<BoardsCrawlerSearchProvider>.Instance,
            new FixedTimeProvider(Now));
        var method = typeof(BoardsCrawlerSearchProvider).GetMethod(
            "HttpFor",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        string[] none = [];

        var linkedIn = method.Invoke(provider, [FastPacing, none, "linkedin"]);
        var linkedInAgain = method.Invoke(provider, [FastPacing, none, "linkedin"]);
        var indeed = method.Invoke(provider, [FastPacing, none, "indeed"]);
        var xing = method.Invoke(provider, [FastPacing, none, "xing"]);

        Assert.Same(linkedIn, linkedInAgain);
        Assert.NotNull(linkedIn);
        Assert.NotSame(linkedIn, indeed);
        Assert.NotSame(indeed, xing);
        Assert.NotSame(linkedIn, xing);
        Assert.IsType<CrawlerHttpSession>(linkedIn);
        Assert.IsType<CrawlerHttpSession>(indeed);
        Assert.IsType<CrawlerHttpSession>(xing);
    }
}
