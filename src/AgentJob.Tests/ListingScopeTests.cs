using AgentJob.Api.Data;
using AgentJob.Api.Features;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Listings;
using AgentJob.Api.Features.Profiles;
using AgentJob.Api.Features.Scans;
using AgentJob.Api.Features.Scoring;
using AgentJob.Api.Features.Workspaces;
using AgentJob.Api.Crawler;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentJob.Tests;

public class ListingScopeTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"autojob-scope-{Guid.NewGuid():N}.db");
    private readonly FixedTimeProvider _time = new(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class TestDbContextFactory(string connectionString) : IDbContextFactory<AgentJobDb>
    {
        public AgentJobDb CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<AgentJobDb>().UseSqlite(connectionString).Options;
            return new AgentJobDb(options);
        }

        public Task<AgentJobDb> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private sealed class FakeProvider : ICrawlerSearchProvider
    {
        public Task<CrawlerInfo> PingAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new CrawlerInfo("direct", "1.0.0"));

        public Task<CrawlerSearchResponse> SearchAsync(CrawlerSearchRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CrawlerSearchResponse("search", new Dictionary<string, int>(), [], [], []));

        public Task<CrawlerDetailsResponse> GetDetailsAsync(
            string searchId,
            IReadOnlyList<string> jobIds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new CrawlerDetailsResponse([], []));
    }

    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = _databasePath, ForeignKeys = true }.ToString();
    private TestDbContextFactory Factory() => new(ConnectionString);

    public async Task InitializeAsync()
    {
        await using var db = Factory().CreateDbContext();
        await SchemaUpgrade.EnsureAsync(db);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_databasePath); } catch { /* best effort */ }
        return Task.CompletedTask;
    }

    private WorkspaceService CreateService()
    {
        var scans = new ScanService(
            Factory(),
            new FakeProvider(),
            new ScoreEngine(),
            _time,
            NullLogger<ScanService>.Instance);
        return new WorkspaceService(Factory(), new ScoreEngine(), _time, scans, new StoragePaths(Path.GetTempPath()));
    }

    private async Task<Guid> SeedAsync()
    {
        var workspaceId = Guid.NewGuid();
        await using var db = await Factory().CreateDbContextAsync();
        db.Workspaces.Add(new Workspace
        {
            Id = workspaceId,
            Title = "C# Germany",
            Goal = "Find C# roles",
            ProfileJson = WorkspaceJson.Write(new SearchProfile
            {
                Roles = ["C# Developer"],
                Skills = ["C#", ".NET"],
                Locations = ["Germany"],
                MinScore = 70,
            }.Normalized()),
            SourceOptionsJson = WorkspaceJson.Write(new SourceOptions
            {
                Boards = ["linkedin"],
                Terms = ["C#"],
                Location = "Germany",
                HoursOld = 720,
            }.Normalized()),
            CvText = "Jane Example\nC# and .NET developer",
            CvFileName = "cv.pdf",
            IntervalMinutes = 720,
            ScheduleEnabled = false,
            CreatedAt = _time.GetUtcNow(),
            UpdatedAt = _time.GetUtcNow(),
        });
        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        db.Listings.AddRange(
            Listing(workspaceId, "linkedin", "li-1", today.AddDays(-2), 90),
            Listing(workspaceId, "indeed", "in-1", today.AddDays(-2), 90),
            Listing(workspaceId, "linkedin", "li-old", today.AddDays(-60), 90),
            Listing(workspaceId, "linkedin", "li-undated", null, 40));
        await db.SaveChangesAsync();
        return workspaceId;
    }

    private Listing Listing(Guid workspaceId, string source, string externalId, DateOnly? posted, int score) => new()
    {
        Id = Guid.NewGuid(),
        WorkspaceId = workspaceId,
        Source = source,
        ExternalId = externalId,
        Title = "Senior .NET Developer",
        Company = "Contoso " + externalId,
        Location = "Berlin, Germany",
        JobUrl = "https://example.test/job/" + externalId,
        PostedDate = posted,
        Description = "C# and .NET with SQL",
        Score = score,
        Status = "new",
        FirstSeenAt = _time.GetUtcNow(),
        LastSeenAt = _time.GetUtcNow(),
    };

    [Fact]
    public async Task Listing_feed_and_counts_only_include_listings_from_current_workspace_settings()
    {
        var workspaceId = await SeedAsync();
        var service = new ListingService(Factory(), _time);

        var page = await service.ListAsync(workspaceId, new ListingQuery { Status = "active", Take = 100 });

        Assert.Equal(2, page.Total);
        Assert.Equal(2, page.Counts.Total);
        Assert.Equal(
            ["https://example.test/job/li-1", "https://example.test/job/li-undated"],
            page.Items.Select(item => item.JobUrl).OrderBy(url => url).ToList());
    }

    [Fact]
    public async Task Export_only_includes_listings_from_current_workspace_settings()
    {
        var workspaceId = await SeedAsync();
        var service = new ListingService(Factory(), _time);

        var file = await service.ExportAsync(workspaceId, "csv");

        var rows = file.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, rows.Length); // header + two tracked listings
        Assert.DoesNotContain("job/in-1", file.Content);
        Assert.DoesNotContain("job/li-old", file.Content);
    }

    [Fact]
    public async Task Workspace_tracked_and_strong_counts_follow_workspace_settings()
    {
        var workspaceId = await SeedAsync();
        var service = CreateService();

        var detail = await service.GetAsync(workspaceId);

        Assert.Equal(2, detail.Stats.Total);
        Assert.Equal(1, detail.Stats.StrongMatches);

        var summary = Assert.Single(await service.ListAsync());
        Assert.Equal(2, summary.TotalListings);
        Assert.Equal(1, summary.StrongMatches);
    }

    [Fact]
    public async Task Saving_the_search_description_reranks_listings_by_the_description_keywords()
    {
        var workspaceId = Guid.NewGuid();
        var listingId = Guid.NewGuid();
        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        await using (var db = await Factory().CreateDbContextAsync())
        {
            db.Workspaces.Add(new Workspace
            {
                Id = workspaceId,
                Title = "Platform jobs",
                Goal = "",
                ProfileJson = WorkspaceJson.Write(new SearchProfile
                {
                    Roles = ["C# Developer"],
                    Skills = ["C#"],
                    Locations = ["Germany"],
                    MinScore = 70,
                }.Normalized()),
                SourceOptionsJson = WorkspaceJson.Write(new SourceOptions
                {
                    Boards = ["linkedin"],
                    Terms = ["C#"],
                    Location = "Germany",
                    HoursOld = 720,
                }.Normalized()),
                CvText = "Jane Example\nC# and .NET developer",
                CvFileName = "cv.pdf",
                IntervalMinutes = 720,
                ScheduleEnabled = false,
                CreatedAt = _time.GetUtcNow(),
                UpdatedAt = _time.GetUtcNow(),
            });
            db.Listings.Add(new Listing
            {
                Id = listingId,
                WorkspaceId = workspaceId,
                Source = "linkedin",
                ExternalId = "li-docker",
                Title = "Platform Engineer",
                Company = "Contoso",
                Location = "Berlin, Germany",
                JobUrl = "https://example.test/job/docker",
                PostedDate = today.AddDays(-1),
                Description = "Backend developer role building services with Docker and Kubernetes.",
                Score = 0,
                Status = "new",
                FirstSeenAt = _time.GetUtcNow(),
                LastSeenAt = _time.GetUtcNow(),
            });
            await db.SaveChangesAsync();
        }

        var service = CreateService();
        var before = await ScoreOfAsync(listingId);
        await service.UpdateAsync(
            workspaceId,
            new UpdateWorkspaceRequest(
                null,
                null,
                null,
                new SourceOptions
                {
                    Boards = ["linkedin"],
                    Terms = ["C#"],
                    Description = "Backend developer with Docker",
                    Location = "Germany",
                    HoursOld = 720,
                },
                null,
                null));
        var after = await ScoreOfAsync(listingId);

        Assert.Equal(0, before);
        Assert.True(after > before, $"score was {before} before saving the description and {after} after");
    }

    private async Task<int> ScoreOfAsync(Guid listingId)
    {
        await using var db = await Factory().CreateDbContextAsync();
        var listing = await db.Listings.FindAsync(listingId);
        return listing!.Score;
    }
}
