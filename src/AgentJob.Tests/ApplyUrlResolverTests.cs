using AgentJob.Api.Data;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Listings;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentJob.Tests;

public class ApplyUrlResolverTests
{
    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeCompanyPages(string? website) : LinkedInJobPageClient(NullLogger<LinkedInJobPageClient>.Instance)
    {
        public int Calls { get; private set; }

        public override Task<LinkedInPageResult> FetchCompanyAsync(string companyUrl, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new LinkedInPageResult(
                LinkedInPageStatus.Ok,
                new LinkedInPageData(null, null, null, null, null, null, CompanyWebsite: website)));
        }
    }

    private sealed class FakeResolver(Dictionary<string, string> pages, LinkedInJobPageClient? companyPages)
        : ApplyUrlResolver(NullLogger<ApplyUrlResolver>.Instance, companyPages, new FixedTimeProvider(new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero)))
    {
        protected override Task<FetchedPage?> FetchAsync(string url, CancellationToken cancellationToken) =>
            Task.FromResult(pages.TryGetValue(url, out var html) ? new FetchedPage(html, url) : null);
    }

    private static string PostingPage(string title, string description) =>
        $$"""
        <html><head><script type="application/ld+json">
        {"@context":"https://schema.org","@type":"JobPosting","title":"{{title}}","description":"{{description}}"}
        </script></head><body></body></html>
        """;

    [Fact]
    public void Company_website_is_read_from_the_linkedin_redirect_link()
    {
        const string html = """
            <a class="link" href="https://www.linkedin.com/redir/redirect?url=https%3A%2F%2Fwww%2Eberenberg%2Ede%2F&amp;urlhash=pc_x&amp;trk=about_website">Website</a>
            <a href="https://de.linkedin.com/company/berenberg-bank?trk=top-card">Berenberg</a>
            """;
        Assert.Equal("https://www.berenberg.de/", LinkedInJobPageClient.ParseCompanyWebsite(html));
    }

    [Fact]
    public void Company_page_without_a_website_yields_nothing()
    {
        const string html = """<a href="https://www.linkedin.com/company/acme">Acme</a>""";
        Assert.Null(LinkedInJobPageClient.ParseCompanyWebsite(html));
    }

    [Fact]
    public void Career_pages_and_portal_hosts_are_recognised()
    {
        Assert.True(ApplyUrlResolver.IsCareerPage("https://www.acme.de/karriere", "Karriere", "acme.de"));
        Assert.True(ApplyUrlResolver.IsCareerPage("https://karriere.acme.de/", "Jobs", "acme.de"));
        Assert.False(ApplyUrlResolver.IsCareerPage("https://www.acme.de/impressum", "Impressum", "acme.de"));
        Assert.False(ApplyUrlResolver.IsCareerPage("https://www.linkedin.com/company/acme/jobs", "Jobs", "acme.de"));
        Assert.True(ApplyUrlResolver.IsJobHost("https://acme.jobs.personio.de/job/12345", "acme.de"));
    }

    [Fact]
    public void Title_match_counts_the_distinctive_words()
    {
        Assert.Equal(1d, ApplyUrlResolver.TitleMatch(
            "Senior Software Engineer .NET (m/w/d)",
            "Senior Software Engineer .NET (m/w/d) - Hamburg"));
        Assert.True(ApplyUrlResolver.TitleMatch(
            "Software Engineer C#/.NET and Angular",
            "Software Engineer C#/.NET and Angular, 3152") >= 0.9);
        Assert.True(ApplyUrlResolver.TitleMatch(
            "Softwareentwickler:in C#/.NET",
            "Softwareentwickler C#/.NET Backend") >= 0.6);
        Assert.True(ApplyUrlResolver.TitleMatch(
            "Senior Backend / Full Stack .NET Developer",
            "Rezeptionist (m/w/d) Teilzeit") < 0.3);
        Assert.Equal(0d, ApplyUrlResolver.TitleMatch("", "Software Engineer"));
    }

    [Fact]
    public void Posting_page_title_is_read_from_the_structured_data()
    {
        var posting = JobPostingPageClient.PostingFromHtml(
            PostingPage("Software Engineer .NET", "<p>Long enough description of the role.</p>"));
        Assert.NotNull(posting);
        Assert.Equal("Software Engineer .NET", posting!.Title);
    }

    [Fact]
    public void Search_query_names_the_title_and_the_employer()
    {
        var listing = new Listing { Title = "C# / .Net Software Engineer*", Company = "Berenberg" };
        Assert.Equal("\"C# / .Net Software Engineer\" Berenberg", ApplyUrlResolver.SearchQuery(listing));
        var other = new Listing { Title = "Senior .NET Developer", Company = "SimonsVoss Technologies GmbH | Allegion" };
        Assert.Equal("\"Senior .NET Developer\" SimonsVoss Technologies GmbH", ApplyUrlResolver.SearchQuery(other));
        Assert.Equal("", ApplyUrlResolver.SearchQuery(new Listing { Company = "Acme" }));
    }

    [Fact]
    public void Bing_redirect_links_are_decoded_to_the_result_address()
    {
        // base64url of https://careers.berenberg.com/de
        const string encoded = "aHR0cHM6Ly9jYXJlZXJzLmJlcmVuYmVyZy5jb20vZGU";
        Assert.Equal("https://careers.berenberg.com/de",
            ApplyUrlResolver.DecodeSearchLink($"https://www.bing.com/ck/a?!&&p=abc&u=a1{encoded}&ntb=1"));
        Assert.Equal("https://www.acme.de/karriere",
            ApplyUrlResolver.DecodeSearchLink("https://www.acme.de/karriere"));
        Assert.Equal("", ApplyUrlResolver.DecodeSearchLink("https://www.bing.com/ck/a?!&&p=abc"));
        Assert.Equal("", ApplyUrlResolver.DecodeSearchLink(""));
    }

    [Fact]
    public async Task Posting_is_found_through_the_search_when_the_site_has_no_job_links()
    {
        var listing = new Listing
        {
            Id = Guid.NewGuid(),
            Company = "Acme GmbH",
            Title = "Software Engineer .NET",
            JobUrl = "https://www.linkedin.com/jobs/view/4502535140",
            CompanyUrlDirect = "https://www.acme.de/",
        };
        var pages = new Dictionary<string, string>
        {
            ["https://www.acme.de/"] = "<html><body>Built in script</body></html>",
            ["https://www.acme.de/karriere"] = "<html><body>Built in script</body></html>",
            ["https://www.acme.de/careers"] = "<html><body>Built in script</body></html>",
            ["https://jobs.acme.de/posting/4711"] =
                PostingPage("Software Engineer .NET (m/w/d)", "<p>Build the .NET backend of our platform.</p>"),
        };
        var resolver = new SearchResolver(
            pages,
            new Dictionary<string, List<ApplyUrlResolver.PageLink>>
            {
                [ApplyUrlResolver.SearchQuery(listing)] =
                [
                    new ApplyUrlResolver.PageLink("https://www.linkedin.com/jobs/view/4502535140", "Software Engineer .NET"),
                    new ApplyUrlResolver.PageLink("https://jobs.acme.de/posting/4711", "Software Engineer .NET (m/w/d) - Acme"),
                ],
            });
        var budget = new LookupBudget(30, TimeSpan.FromSeconds(60), new FixedTimeProvider(DateTimeOffset.UtcNow));

        var updated = await resolver.FillAsync([listing], budget);

        Assert.Equal(1, updated);
        Assert.Equal("https://jobs.acme.de/posting/4711", listing.DirectUrl);
    }

    private sealed class SearchResolver(
        Dictionary<string, string> pages,
        Dictionary<string, List<ApplyUrlResolver.PageLink>> results)
        : ApplyUrlResolver(NullLogger<ApplyUrlResolver>.Instance, null, new FixedTimeProvider(new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero)))
    {
        protected override bool CanSearch => true;

        protected override Task<FetchedPage?> FetchAsync(string url, CancellationToken cancellationToken) =>
            Task.FromResult(pages.TryGetValue(url, out var html) ? new FetchedPage(html, url) : null);

        protected override Task<List<PageLink>> SearchAsync(string query, CancellationToken cancellationToken) =>
            Task.FromResult(results.TryGetValue(query, out var found) ? found : []);
    }

    [Fact]
    public void Listings_with_a_board_link_only_need_the_lookup()
    {
        var linkedInOnly = new Listing { JobUrl = "https://www.linkedin.com/jobs/view/1" };
        var withApplyPage = new Listing
        {
            JobUrl = "https://www.linkedin.com/jobs/view/2",
            DirectUrl = "https://acme.jobs.personio.de/job/12345",
        };
        var checkedBefore = new Listing
        {
            JobUrl = "https://www.linkedin.com/jobs/view/3",
            ApplyUrlCheckedAt = DateTimeOffset.UtcNow,
        };
        Assert.True(ApplyUrlResolver.NeedsLookup(linkedInOnly));
        Assert.False(ApplyUrlResolver.NeedsLookup(withApplyPage));
        Assert.False(ApplyUrlResolver.NeedsLookup(checkedBefore));
    }

    [Fact]
    public async Task Employer_posting_is_found_on_the_company_website()
    {
        var pages = new Dictionary<string, string>
        {
            ["https://www.acme.de/"] =
                """<a href="/karriere">Karriere</a><a href="/impressum">Impressum</a>""",
            ["https://www.acme.de/karriere"] = """
                <a href="/karriere/jobs/software-engineer-net">Software Engineer .NET (m/w/d)</a>
                <a href="/karriere/jobs/rezeption-teilzeit">Rezeptionist Teilzeit</a>
                """,
            ["https://www.acme.de/karriere/jobs/software-engineer-net"] =
                PostingPage("Software Engineer .NET (m/w/d)", "<p>Build the .NET backend of our platform.</p>"),
        };
        var companyPages = new FakeCompanyPages("https://www.acme.de/");
        var resolver = new FakeResolver(pages, companyPages);
        var listing = new Listing
        {
            Company = "Acme GmbH",
            Title = "Software Engineer .NET (m/w/d)",
            JobUrl = "https://www.linkedin.com/jobs/view/4502535132",
            CompanyUrl = "https://de.linkedin.com/company/acme",
            Score = 90,
        };
        var budget = new LookupBudget(30, TimeSpan.FromSeconds(60), new FixedTimeProvider(DateTimeOffset.UtcNow));

        var updated = await resolver.FillAsync([listing], budget);

        Assert.Equal(1, updated);
        Assert.Equal("https://www.acme.de/karriere/jobs/software-engineer-net", listing.DirectUrl);
        Assert.Equal("https://www.acme.de/", listing.CompanyUrlDirect);
        Assert.NotNull(listing.ApplyUrlCheckedAt);
        Assert.Equal(1, companyPages.Calls);
    }

    [Fact]
    public async Task A_posting_that_does_not_name_the_role_is_not_stored()
    {
        var pages = new Dictionary<string, string>
        {
            ["https://www.acme.de/"] = """<a href="/karriere">Karriere</a>""",
            ["https://www.acme.de/karriere"] =
                """<a href="/karriere/jobs/software-engineer-net">Software Engineer .NET</a>""",
            ["https://www.acme.de/karriere/jobs/software-engineer-net"] =
                PostingPage("Rezeptionist Teilzeit", "<p>Welcome our guests at the front desk every day.</p>"),
        };
        var resolver = new FakeResolver(pages, new FakeCompanyPages("https://www.acme.de/"));
        var listing = new Listing
        {
            Company = "Acme GmbH",
            Title = "Software Engineer .NET",
            JobUrl = "https://www.linkedin.com/jobs/view/4502535133",
            CompanyUrl = "https://de.linkedin.com/company/acme",
        };
        var budget = new LookupBudget(30, TimeSpan.FromSeconds(60), new FixedTimeProvider(DateTimeOffset.UtcNow));

        var updated = await resolver.FillAsync([listing], budget);

        // The careers overview is a related page, not the posting: Apply keeps the board link.
        Assert.Equal(0, updated);
        Assert.Null(listing.DirectUrl);
        Assert.NotNull(listing.ApplyUrlCheckedAt);
    }

    [Fact]
    public async Task A_listing_without_a_company_page_stays_without_an_apply_page()
    {
        var resolver = new FakeResolver([], new FakeCompanyPages(null));
        var listing = new Listing
        {
            Company = "Acme GmbH",
            Title = "Software Engineer .NET",
            JobUrl = "https://www.linkedin.com/jobs/view/4502535134",
            CompanyUrl = "https://de.linkedin.com/company/acme",
        };
        var budget = new LookupBudget(30, TimeSpan.FromSeconds(60), new FixedTimeProvider(DateTimeOffset.UtcNow));

        var updated = await resolver.FillAsync([listing], budget);

        Assert.Equal(0, updated);
        Assert.Null(listing.DirectUrl);
        Assert.NotNull(listing.ApplyUrlCheckedAt);
    }
}
