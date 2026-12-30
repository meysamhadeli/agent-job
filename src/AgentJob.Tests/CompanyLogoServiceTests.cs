using AgentJob.Api.Data;
using AgentJob.Api.Features.Listings;
using AgentJob.Api.Features.Crawler;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentJob.Tests;

public class CompanyLogoServiceTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"autojob-logo-test-{Guid.NewGuid():N}.db");
    private readonly FixedTime _time = new(new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero));

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class TestDbContextFactory(string connectionString) : IDbContextFactory<AgentJobDb>
    {
        public AgentJobDb CreateDbContext()
            => new(new DbContextOptionsBuilder<AgentJobDb>().UseSqlite(connectionString).Options);

        public async Task<AgentJobDb> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            return CreateDbContext();
        }
    }

    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = _databasePath, ForeignKeys = true }.ToString();

    public async Task InitializeAsync()
    {
        await using var db = new TestDbContextFactory(ConnectionString).CreateDbContext();
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_databasePath); } catch { /* best effort */ }
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData("Atlas Copco Group", "atlas copco")]
    [InlineData("Atlas Copco", "atlas copco")]
    [InlineData("adesso SE", "adesso")]
    [InlineData("ROHDE & SCHWARZ GmbH & Co. KG", "rohde schwarz")]
    [InlineData("The Company", "company")]
    [InlineData("", "")]
    public void CompanyKey_normalizes_company_names_across_wordings(string company, string expected)
        => Assert.Equal(expected, CompanyLogoService.CompanyKey(company));

    [Fact]
    public async Task ApplyKnownLogos_copies_a_known_logo_to_every_listing_of_the_same_company()
    {
        var factory = new TestDbContextFactory(ConnectionString);
        var listings = new List<Listing>
        {
            new() { Source = "linkedin", Company = "Atlas Copco", CompanyLogo = "https://media.licdn.com/atlas_logo.png" },
            new() { Source = "indeed", Company = "Atlas Copco Group" },
            new() { Source = "indeed", Company = "Other Company" },
        };
        await using var db = factory.CreateDbContext();
        var service = new CompanyLogoService(factory, new LinkedInJobPageClient(NullLogger<LinkedInJobPageClient>.Instance), _time,
            NullLogger<CompanyLogoService>.Instance);

        var updated = await service.ApplyKnownLogosAsync(db, listings);

        Assert.Equal(1, updated);
        Assert.Equal("https://media.licdn.com/atlas_logo.png", listings[1].CompanyLogo);
        Assert.True(string.IsNullOrEmpty(listings[2].CompanyLogo));
    }

    [Fact]
    public async Task RememberAsync_stores_the_logo_for_other_listings_of_the_company()
    {
        var factory = new TestDbContextFactory(ConnectionString);
        var listings = new List<Listing>
        {
            new() { Source = "linkedin", Company = "cigus", CompanyLogo = "https://media.licdn.com/cigus.png" },
            new() { Source = "linkedin", Company = "cigus" },
            new() { Source = "indeed", Company = "cigus GmbH" },
        };
        await using var db = factory.CreateDbContext();
        var service = new CompanyLogoService(factory, new LinkedInJobPageClient(NullLogger<LinkedInJobPageClient>.Instance), _time,
            NullLogger<CompanyLogoService>.Instance);

        await service.RememberAsync(db, "cigus", "https://media.licdn.com/cigus.png", "linkedin-job", listings);
        await db.SaveChangesAsync();

        Assert.Equal("https://media.licdn.com/cigus.png", listings[1].CompanyLogo);
        Assert.Equal("https://media.licdn.com/cigus.png", listings[2].CompanyLogo);
        var row = await db.CompanyLogos.SingleAsync();
        Assert.Equal("cigus", row.Key);
        Assert.Equal("https://media.licdn.com/cigus.png", row.LogoUrl);
    }

    [Fact]
    public async Task ApplyKnownLogos_uses_the_cached_company_logo()
    {
        var factory = new TestDbContextFactory(ConnectionString);
        await using (var seed = factory.CreateDbContext())
        {
            seed.CompanyLogos.Add(new CompanyLogo
            {
                Key = "hannover re",
                Company = "Hannover Re",
                LogoUrl = "https://media.licdn.com/hannover.png",
                Source = "linkedin-company",
                CheckedAt = _time.GetUtcNow(),
            });
            await seed.SaveChangesAsync();
        }
        var listing = new Listing { Source = "indeed", Company = "Hannover Re" };
        await using var db = factory.CreateDbContext();
        var service = new CompanyLogoService(factory, new LinkedInJobPageClient(NullLogger<LinkedInJobPageClient>.Instance), _time,
            NullLogger<CompanyLogoService>.Instance);

        var updated = await service.ApplyKnownLogosAsync(db, [listing]);

        Assert.Equal(1, updated);
        Assert.Equal("https://media.licdn.com/hannover.png", listing.CompanyLogo);
    }

    private sealed class FakeCompanyPages(LinkedInPageStatus status = LinkedInPageStatus.Ok)
        : LinkedInJobPageClient(NullLogger<LinkedInJobPageClient>.Instance)
    {
        public List<string> Requested { get; } = [];
        public Dictionary<string, string> Logos { get; } = [];

        public override Task<LinkedInPageResult> FetchCompanyAsync(string companyUrl, CancellationToken cancellationToken = default)
        {
            Requested.Add(companyUrl);
            if (status != LinkedInPageStatus.Ok)
                return Task.FromResult(new LinkedInPageResult(status, null, "HTTP 429"));
            return Task.FromResult(Logos.TryGetValue(companyUrl, out var logo)
                ? new LinkedInPageResult(LinkedInPageStatus.Ok, new LinkedInPageData(null, logo, null, null, null, null))
                : new LinkedInPageResult(LinkedInPageStatus.NotFound, null, "HTTP 404"));
        }
    }

    [Fact]
    public async Task FetchMissingLogos_reads_one_company_page_and_logs_every_listing_of_that_company()
    {
        var factory = new TestDbContextFactory(ConnectionString);
        var listings = new List<Listing>
        {
            new() { Source = "linkedin", Company = "Hannover Re", CompanyUrl = "https://de.linkedin.com/company/hannover-re" },
            new() { Source = "linkedin", Company = "Hannover Re" },
            new() { Source = "indeed", Company = "Hannover Re" },
        };
        var pages = new FakeCompanyPages();
        pages.Logos["https://de.linkedin.com/company/hannover-re"] =
            "https://media.licdn.com/dms/image/v2/hannover_re_logo";
        var service = new CompanyLogoService(factory, pages, _time, NullLogger<CompanyLogoService>.Instance,
            Options.Create(new CrawlerOptions { LinkedInPageDelayMilliseconds = 0, RateLimitRetryCount = 0 }));

        await using var db = factory.CreateDbContext();
        var updated = await service.FetchMissingLogosAsync(db, listings);
        await db.SaveChangesAsync();

        Assert.Equal(3, updated);
        Assert.Single(pages.Requested);
        Assert.All(listings, listing => Assert.Equal("https://media.licdn.com/dms/image/v2/hannover_re_logo", listing.CompanyLogo));
        var row = await db.CompanyLogos.SingleAsync();
        Assert.Equal("hannover re", row.Key);
        Assert.EndsWith("/hannover_re_logo", row.LogoUrl);
    }

    [Fact]
    public async Task FetchMissingLogos_skips_companies_without_a_linkedin_company_link()
    {
        var factory = new TestDbContextFactory(ConnectionString);
        var listings = new List<Listing>
        {
            new() { Source = "indeed", Company = "Some Local GmbH", CompanyUrl = "https://de.indeed.com/cmp/Some-Local-Gmbh" },
        };
        var pages = new FakeCompanyPages();
        var service = new CompanyLogoService(factory, pages, _time, NullLogger<CompanyLogoService>.Instance,
            Options.Create(new CrawlerOptions { LinkedInPageDelayMilliseconds = 0, RateLimitRetryCount = 0 }));

        await using var db = factory.CreateDbContext();
        var updated = await service.FetchMissingLogosAsync(db, listings);

        Assert.Equal(0, updated);
        Assert.Empty(pages.Requested);
    }

    [Fact]
    public async Task FetchMissingLogos_stops_on_rate_limit_and_leaves_the_rest_for_the_next_run()
    {
        var factory = new TestDbContextFactory(ConnectionString);
        var listings = new List<Listing>
        {
            new() { Source = "linkedin", Company = "Acme", CompanyUrl = "https://de.linkedin.com/company/acme" },
            new() { Source = "linkedin", Company = "Beta", CompanyUrl = "https://de.linkedin.com/company/beta" },
        };
        var pages = new FakeCompanyPages(LinkedInPageStatus.RateLimited);
        var service = new CompanyLogoService(factory, pages, _time, NullLogger<CompanyLogoService>.Instance,
            Options.Create(new CrawlerOptions { LinkedInPageDelayMilliseconds = 0, RateLimitRetryCount = 0 }));

        await using var db = factory.CreateDbContext();
        var issues = new List<AgentJob.Api.Features.Dtos.ScanIssue>();
        var updated = await service.FetchMissingLogosAsync(db, listings, issues);

        Assert.Equal(0, updated);
        Assert.Single(pages.Requested);
        Assert.Contains(issues, issue => issue.Message.Contains("company pages", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ParseCompanyLogo_reads_the_logo_from_a_company_page_with_escaped_slashes()
    {
        const string html = """
            <html><body>
            <img data-delayed-url="https://static.licdn.com/aero-v1/sc/h/other" />
            <img data-delayed-url="https://media.licdn.com/dms/image/v2/C4E0BAQ/company-logo_200_200/0/hannover_re_logo?e=2147483647&amp;v=beta&amp;t=abc" />
            <script>{"logo":"https:\/\/media.licdn.com\/dms\/image\/v2\/C4E0BAQ\/company-logo_100_100\/0\/hannover_re_logo?e=1\u0026v=beta"}</script>
            </body></html>
            """;

        var logo = LinkedInJobPageClient.ParseCompanyLogo(html);

        Assert.Equal(
            "https://media.licdn.com/dms/image/v2/C4E0BAQ/company-logo_200_200/0/hannover_re_logo?e=2147483647&v=beta&t=abc",
            logo);
    }

    [Fact]
    public void ParseCompanyLogo_reads_a_json_escaped_logo_when_there_is_no_img_tag()
    {
        const string html = """<html><script>{"logo":"https:\/\/media.licdn.com\/dms\/image\/v2\/abcd\/company-logo_200_200\/0\/acme_logo?e=1\u0026v=beta"}</script></html>""";

        var logo = LinkedInJobPageClient.ParseCompanyLogo(html);

        Assert.Equal("https://media.licdn.com/dms/image/v2/abcd/company-logo_200_200/0/acme_logo?e=1&v=beta", logo);
    }

    [Fact]
    public void CompanySlug_reads_the_slug_from_a_linkedin_company_url()
    {
        Assert.Equal("hannover-re", LinkedInJobPageClient.CompanySlug("https://de.linkedin.com/company/hannover-re?trk=public"));
        Assert.Null(LinkedInJobPageClient.CompanySlug("https://de.indeed.com/cmp/Airbus"));
        Assert.Null(LinkedInJobPageClient.CompanySlug(null));
    }

    [Fact]
    public void MergeRawJson_keeps_company_details_when_a_preview_record_arrives_later()
    {
        const string detail = """{"id":"in-1","site":"indeed","title":"Old","company_logo":"https://logo.png","company_rating":4.2,"company_url":"https://de.indeed.com/cmp/Acme","description":"Long text"}""";
        const string preview = """{"id":"in-1","site":"indeed","title":"New title","company":"Acme","description":null,"location":"Berlin, Germany"}""";

        var merged = ListingMapping.MergeRawJson(detail, preview);

        Assert.Contains("\"title\":\"New title\"", merged);
        Assert.Contains("\"location\":\"Berlin, Germany\"", merged);
        Assert.Contains("\"company_logo\":\"https://logo.png\"", merged);
        Assert.Contains("\"company_rating\":4.2", merged);
        Assert.Contains("\"description\":\"Long text\"", merged);
    }
}
