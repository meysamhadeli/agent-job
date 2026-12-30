using AgentJob.Api.Data;
using AgentJob.Api.Features.Listings;
using AgentJob.Api.Features.Crawler;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentJob.Tests;

public class CompanyWebsiteLogoClientTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"autojob-website-logo-test-{Guid.NewGuid():N}.db");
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
    [InlineData("https://www.webit.de/karriere?job=1", "webit.de")]
    [InlineData("http://phorn.de", "phorn.de")]
    [InlineData("https://de.indeed.com/cmp/Xivotec", null)]
    [InlineData("https://de.linkedin.com/company/hannover-re", null)]
    [InlineData("https://bertrandt.softgarden.de/jobs/1", null)]
    [InlineData("https://www.google.com/search?q=x", null)]
    [InlineData("", null)]
    [InlineData("not a url", null)]
    public void DomainFrom_reads_the_company_host_and_ignores_boards_and_portals(string url, string? expected)
        => Assert.Equal(expected, CompanyWebsiteLogoClient.DomainFrom(url));

    [Theory]
    [InlineData("loco-soft.at", "Loco-Soft Austria GmbH", true)]
    [InlineData("karriere.d-velop.de", "d.velop AG", true)]
    [InlineData("www.evolution-online.net", "(r)evolution GmbH", true)]
    [InlineData("k62872.coveto.de", "MONDI Sp. z o.o.", false)]
    [InlineData("jobs.ashbyhq.com", "Onebrief", false)]
    [InlineData("ansat.de", "Eckardt Software Management ESM GmbH", false)]
    [InlineData("example.com", "", false)]
    public void HostMatchesCompany_only_accepts_career_domains_that_carry_the_employer_name(string domain, string company, bool expected)
        => Assert.Equal(expected, CompanyWebsiteLogoClient.HostMatchesCompany(domain, company));

    [Fact]
    public void CompanySiteFor_prefers_the_employer_site_over_the_board_listing()
    {
        var listing = new Listing
        {
            Source = "indeed",
            Company = "Some Local GmbH",
            JobUrl = "https://de.indeed.com/viewjob?jk=abc",
            CompanyUrl = "https://de.indeed.com/cmp/Some-Local-Gmbh",
            DirectUrl = "https://some-local.heyrecruit.de/job/1",
            CompanyUrlDirect = "https://www.some-local.de/karriere",
        };

        Assert.Equal("some-local.de", CompanyWebsiteLogoClient.CompanySiteFor(listing));
    }

    [Fact]
    public void CompanySiteFor_returns_null_for_a_portal_apply_page()
    {
        var listing = new Listing
        {
            Source = "indeed",
            Company = "Some Local GmbH",
            JobUrl = "https://de.indeed.com/viewjob?jk=abc",
            CompanyUrl = "https://de.indeed.com/cmp/Some-Local-Gmbh",
            DirectUrl = "https://some-local.heyrecruit.de/job/1",
        };

        Assert.Null(CompanyWebsiteLogoClient.CompanySiteFor(listing));
        Assert.Equal("https://some-local.heyrecruit.de/job/1", CompanyWebsiteLogoClient.ApplyPageFor(listing));
    }

    [Fact]
    public void ResolveIconFromHtml_prefers_the_apple_touch_icon_and_resolves_relative_paths()
    {
        const string html = """
            <html><head>
            <link rel="icon" href="/favicon-32x32.png" sizes="32x32" />
            <link rel="apple-touch-icon" href="/img/touch.png" sizes="180x180" />
            <link rel="stylesheet" href="/site.css" />
            </head><body></body></html>
            """;

        var icon = CompanyWebsiteLogoClient.ResolveIconFromHtml(html, "https://www.example.com/");

        Assert.Equal("https://www.example.com/img/touch.png", icon);
    }

    [Fact]
    public void ResolveIconFromHtml_returns_null_without_an_icon_link()
    {
        const string html = "<html><head><link rel=\"stylesheet\" href=\"/site.css\" /></head></html>";

        Assert.Null(CompanyWebsiteLogoClient.ResolveIconFromHtml(html, "https://www.example.com/"));
    }

    private sealed class FakeWebsiteLogos(string? logo = null) : CompanyWebsiteLogoClient(NullLogger<CompanyWebsiteLogoClient>.Instance)
    {
        public List<string> Requested { get; } = [];

        public override Task<string?> FindAsync(string domain, CancellationToken cancellationToken = default)
        {
            Requested.Add(domain);
            return Task.FromResult(logo);
        }
    }

    [Fact]
    public void ResolveLogoFromHtml_reads_the_employer_logo_out_of_the_structured_job_data()
    {
        const string html = """
            <html><head>
            <meta property="og:image" content="https://app.ashbyhq.com/api/images/org-theme-social/abc/social.png" />
            <script type="application/ld+json">{"@type":"JobPosting","hiringOrganization":{"@type":"Organization","name":"Onebrief","sameAs":"https://onebrief.com/","logo":"https:\/\/app.ashbyhq.com\/api\/images\/org-theme-logo\/89941b01\/cf7d6d1e\/e9ad3e8c.png"}}</script>
            </head><body></body></html>
            """;

        var logo = CompanyWebsiteLogoClient.ResolveLogoFromHtml(html, "https://jobs.ashbyhq.com/onebrief/123");

        Assert.Equal("https://app.ashbyhq.com/api/images/org-theme-logo/89941b01/cf7d6d1e/e9ad3e8c.png", logo);
        Assert.Equal("https://onebrief.com/", CompanyWebsiteLogoClient.ResolveCompanyWebsiteFromHtml(html, "https://jobs.ashbyhq.com/onebrief/123"));
    }

    [Fact]
    public void ResolveLogoFromHtml_prefers_the_logo_image_over_a_social_share_picture()
    {
        const string html = """
            <html><head>
            <meta property="og:image" content="https://cdn.join.com/ogimages/17051626/1797592493338.png" />
            </head><body>
            <header><img src="https://cdn.join.com/6abbb67153ac6e000900d9f2/manugy-gmb-h-logo-l.png"></header>
            <img class="benefit-icon" src="https://cdn.join.com/logo-benefit.svg">
            </body></html>
            """;

        var logo = CompanyWebsiteLogoClient.ResolveLogoFromHtml(html, "https://join.com/companies/manugycom/17051626");

        Assert.Equal("https://cdn.join.com/6abbb67153ac6e000900d9f2/manugy-gmb-h-logo-l.png", logo);
    }

    [Fact]
    public void ResolveLogoFromHtml_rejects_share_images_and_keyword_free_banners()
    {
        const string html = """
            <html><head>
            <meta property="og:image" content="https://app.softgarden.io/assets/public/media/share.jpg" />
            <meta name="twitter:image" content="https://app.softgarden.io/assets/public/media/JobPostingTest01.png" />
            </head><body>
            <img src="https://mediaassets.softgarden.de/customer/Wenglor/Buero.jpg">
            </body></html>
            """;

        Assert.Null(CompanyWebsiteLogoClient.ResolveLogoFromHtml(html, "https://jobdb.softgarden.de/jobdb/1"));
    }

    [Fact]
    public async Task FetchMissingLogos_falls_back_to_the_company_website_icon_for_indeed_listings()
    {
        var factory = new TestDbContextFactory(ConnectionString);
        var listings = new List<Listing>
        {
            new()
            {
                Source = "indeed",
                Company = "Some Local GmbH",
                CompanyUrl = "https://de.indeed.com/cmp/Some-Local-Gmbh",
                CompanyUrlDirect = "https://www.some-local.de/karriere",
            },
            new()
            {
                Source = "indeed",
                Company = "Some Local GmbH",
                CompanyUrl = "https://de.indeed.com/cmp/Some-Local-Gmbh",
            },
        };
        var sites = new FakeWebsiteLogos("https://www.some-local.de/img/touch.png");
        var service = new CompanyLogoService(
            factory,
            new LinkedInJobPageClient(NullLogger<LinkedInJobPageClient>.Instance),
            _time,
            NullLogger<CompanyLogoService>.Instance,
            Options.Create(new CrawlerOptions { LinkedInPageDelayMilliseconds = 0, RateLimitRetryCount = 0 }),
            sites);

        await using var db = factory.CreateDbContext();
        var updated = await service.FetchMissingLogosAsync(db, listings);
        await db.SaveChangesAsync();

        Assert.Equal(2, updated);
        Assert.All(listings, listing => Assert.Equal("https://www.some-local.de/img/touch.png", listing.CompanyLogo));
        Assert.Equal(["some-local.de"], sites.Requested);
        var row = await db.CompanyLogos.SingleAsync();
        Assert.Equal("some local", row.Key);
        Assert.Equal("website", row.Source);
    }

    [Fact]
    public async Task FetchMissingLogos_does_not_ask_a_website_again_after_it_had_no_icon()
    {
        var factory = new TestDbContextFactory(ConnectionString);
        var listings = new List<Listing>
        {
            new()
            {
                Source = "indeed",
                Company = "No Logo GmbH",
                CompanyUrlDirect = "https://www.nologo.de/",
            },
        };
        var sites = new FakeWebsiteLogos();
        var service = new CompanyLogoService(
            factory,
            new LinkedInJobPageClient(NullLogger<LinkedInJobPageClient>.Instance),
            _time,
            NullLogger<CompanyLogoService>.Instance,
            Options.Create(new CrawlerOptions { WebsiteLogoRequestsPerRun = 5 }),
            sites);

        await using (var db = factory.CreateDbContext())
        {
            await service.FetchMissingLogosAsync(db, listings);
            await db.SaveChangesAsync();
        }
        await using (var db = factory.CreateDbContext())
        {
            await service.FetchMissingLogosAsync(db, listings);
        }

        Assert.Single(sites.Requested);
    }
}
