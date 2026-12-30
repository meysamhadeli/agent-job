using AgentJob.Api.Data;
using AgentJob.Api.Features.Listings;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentJob.Tests;

public class JobPostingDescriptionTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"autojob-posting-page-test-{Guid.NewGuid():N}.db");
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

    [Fact]
    public void DescriptionFromHtml_reads_the_structured_posting_out_of_the_pages_json_ld()
    {
        const string html = """
            <html><head>
            <script type="application/ld+json">{"@context":"https://schema.org","@type":"JobPosting","title":"Senior Backend Developer","description":"<h2>Deine Aufgaben</h2><p>Du baust <strong>Services</strong> mit C#.</p><ul><li>REST APIs entwerfen</li><li>Tests schreiben</li></ul>"}</script>
            </head><body></body></html>
            """;

        var text = JobPostingPageClient.DescriptionFromHtml(html);

        Assert.NotNull(text);
        Assert.Contains("## Deine Aufgaben", text);
        Assert.Contains("**Services**", text);
        Assert.Contains("• REST APIs entwerfen", text);
        Assert.Contains("• Tests schreiben", text);
    }

    [Fact]
    public void DescriptionFromHtml_decodes_an_html_escaped_description()
    {
        const string html = """
            <script type="application/ld+json">{"@type":"JobPosting","description":"&lt;p&gt;Intro&lt;/p&gt;&lt;ol&gt;&lt;li&gt;Erster Schritt&lt;/li&gt;&lt;/ol&gt;"}</script>
            """;

        // Too short to be a real posting: the guard keeps a stub from replacing a description.
        Assert.Null(JobPostingPageClient.DescriptionFromHtml(html));

        var longEscaped = "<script type=\"application/ld+json\">{\"@type\":\"JobPosting\",\"description\":\"&lt;p&gt;Intro&lt;/p&gt;&lt;ol&gt;&lt;li&gt;Erster Schritt&lt;/li&gt;&lt;/ol&gt;"
            + new string('x', 200) + "\"}</script>";
        var text = JobPostingPageClient.DescriptionFromHtml(longEscaped);

        Assert.NotNull(text);
        Assert.Contains("Intro", text);
        Assert.Contains("• Erster Schritt", text);
    }

    [Fact]
    public void DescriptionFromHtml_ignores_pages_without_a_job_posting()
    {
        const string html = """
            <html><head><script type="application/ld+json">{"@type":"Organization","name":"Some Company"}</script></head></html>
            """;

        Assert.Null(JobPostingPageClient.DescriptionFromHtml(html));
    }

    [Fact]
    public void DescriptionFromLdJson_finds_the_posting_inside_an_array_of_blocks()
    {
        const string json = """
            [{"@type":"BreadcrumbList"},{"@type":["JobPosting"],"description":"<p>Der Text der Anzeige ist lang genug, damit er im Reader sauber angezeigt wird und nicht verworfen wird.</p>"}]
            """;

        var text = JobPostingPageClient.DescriptionFromLdJson(json);

        Assert.NotNull(text);
        Assert.Contains("Der Text der Anzeige", text);
    }

    [Theory]
    [InlineData("Wir suchen dich. Deine Aufgaben Du baust Software. Dein Profil Du hast Erfahrung.", true)]
    [InlineData("## Deine Aufgaben\n\n• Du baust Software", false)]
    [InlineData("• Du baust Software", false)]
    [InlineData("", false)]
    public void IsFlat_tells_a_run_on_record_from_a_structured_description(string text, bool expected)
        => Assert.Equal(expected, DescriptionHealService.IsFlat(text));

    [Fact]
    public void Normalize_breaks_a_plain_text_posting_into_paragraphs()
    {
        var runOn = string.Join(" ", Enumerable.Range(1, 12).Select(index =>
            $"Satz Nummer {index} beschreibt die Aufgabe im Team und ist lang genug fuer einen Absatz."));

        var text = JobPostingPageClient.Normalize(runOn);

        Assert.NotNull(text);
        Assert.Contains("\n\n", text);
        Assert.False(DescriptionHealService.IsFlat(text));
        Assert.Contains("z.B", JobPostingPageClient.Normalize(
            "Die Anforderungen sind z.B. C# Kenntnisse. " + runOn));
    }

    [Fact]
    public void PostingPageUrl_never_points_at_the_board_page()
    {
        var board = new Listing
        {
            Source = "indeed",
            JobUrl = "https://de.indeed.com/viewjob?jk=abc",
            DirectUrl = "https://de.indeed.com/viewjob?jk=abc",
        };

        Assert.Null(DescriptionHealService.PostingPageUrl(board));
    }

    private sealed class FakePages(string? text) : JobPostingPageClient(NullLogger<JobPostingPageClient>.Instance)
    {
        public List<string> Requested { get; } = [];

        public override Task<string?> ReadDescriptionAsync(string url, CancellationToken cancellationToken = default)
        {
            Requested.Add(url);
            return Task.FromResult(text);
        }
    }

    [Fact]
    public async Task HealListingsAsync_replaces_flat_descriptions_and_shares_one_page_between_listings()
    {
        var factory = new TestDbContextFactory(ConnectionString);
        var structured = "## Deine Aufgaben\n\n• Du baust Services\n\n" + new string('x', 300);
        var pages = new FakePages(structured);
        var service = new DescriptionHealService(
            factory,
            pages,
            _time,
            NullLogger<DescriptionHealService>.Instance);
        var flat = new string('a', 400);
        var listings = new List<Listing>
        {
            new()
            {
                Source = "indeed",
                Company = "Some Local GmbH",
                Description = flat,
                DirectUrl = "https://some-local.heyrecruit.de/job/1",
            },
            new()
            {
                Source = "indeed",
                Company = "Some Local GmbH",
                Description = flat,
                DirectUrl = "https://some-local.heyrecruit.de/job/1",
            },
            new()
            {
                Source = "indeed",
                Company = "Board Only GmbH",
                Description = flat,
                JobUrl = "https://de.indeed.com/viewjob?jk=zzz",
            },
        };

        await using var db = factory.CreateDbContext();
        var updated = await service.HealListingsAsync(listings);

        Assert.Equal(2, updated);
        Assert.Equal(["https://some-local.heyrecruit.de/job/1"], pages.Requested);
        Assert.Equal(structured, listings[0].Description);
        Assert.Equal(structured, listings[1].Description);
        Assert.Equal(flat, listings[2].Description);
    }

    [Fact]
    public async Task HealListingsAsync_keeps_the_old_text_when_the_posting_page_is_much_shorter()
    {
        var factory = new TestDbContextFactory(ConnectionString);
        var pages = new FakePages("## Kurz\n\n• Zu wenig Text");
        var service = new DescriptionHealService(
            factory,
            pages,
            _time,
            NullLogger<DescriptionHealService>.Instance);
        var flat = new string('a', 900);
        var listing = new Listing
        {
            Source = "indeed",
            Description = flat,
            DirectUrl = "https://some-local.heyrecruit.de/job/1",
        };

        var updated = await service.HealListingsAsync([listing]);

        Assert.Equal(0, updated);
        Assert.Equal(flat, listing.Description);
    }
}
