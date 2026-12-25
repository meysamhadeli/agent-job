using AgentJob.Api.Data;
using AgentJob.Api.Features;
using AgentJob.Api.Features.Backups;
using AgentJob.Api.Features.Listings;
using AgentJob.Api.Features.Profiles;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentJob.Tests;

public class FeatureServiceTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"autojob-feature-{Guid.NewGuid():N}.db");
    private readonly FixedTimeProvider _time = new(new DateTimeOffset(2026, 12, 23, 9, 0, 0, TimeSpan.Zero));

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

    private async Task<(Guid WorkspaceId, Guid ListingId)> SeedAsync()
    {
        var workspaceId = Guid.NewGuid();
        var listingId = Guid.NewGuid();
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
            SourceOptionsJson = WorkspaceJson.Write(new SourceOptions().Normalized()),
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
            ExternalId = "li-1",
            Title = "Senior .NET Developer",
            Company = "Contoso",
            Location = "Berlin, Germany",
            JobUrl = "https://example.test/job",
            Description = "C# and .NET with SQL",
            Score = 90,
            Status = "shortlisted",
            Notes = "Recruiter call booked",
            CoverLetter = "Existing letter",
            FirstSeenAt = _time.GetUtcNow(),
            LastSeenAt = _time.GetUtcNow(),
        });
        await db.SaveChangesAsync();
        return (workspaceId, listingId);
    }

    [Fact]
    public async Task Marking_applied_generates_a_cover_letter_when_missing()
    {
        var (_, listingId) = await SeedAsync();
        await using (var db = await Factory().CreateDbContextAsync())
        {
            var listing = await db.Listings.FindAsync(listingId);
            listing!.CoverLetter = "";
            await db.SaveChangesAsync();
        }

        var service = new ListingService(Factory(), _time);
        var updated = await service.UpdateAsync(listingId, new UpdateListingRequest("applied", null, null, null));

        Assert.Equal("applied", updated.Status);
        Assert.Contains("Senior .NET Developer", updated.CoverLetter);
        Assert.Contains("Contoso", updated.CoverLetter);
        Assert.NotNull(updated.CoverLetterUpdatedAt);
    }

    [Fact]
    public async Task Mark_applied_by_url_matches_the_tracked_listing_and_sets_status()
    {
        var (_, listingId) = await SeedAsync();
        await using (var db = await Factory().CreateDbContextAsync())
        {
            var listing = await db.Listings.FindAsync(listingId);
            listing!.CoverLetter = "";
            await db.SaveChangesAsync();
        }

        var service = new ListingService(Factory(), _time);
        var result = await service.MarkAppliedByUrlAsync("https://www.example.test/job/?utm_source=newsletter");

        Assert.True(result.Found);
        Assert.Equal(listingId, result.ListingId);
        Assert.Equal("applied", result.Status);
        await using (var db = await Factory().CreateDbContextAsync())
        {
            var listing = await db.Listings.FindAsync(listingId);
            Assert.Equal("applied", listing!.Status);
            Assert.Contains("Senior .NET Developer", listing.CoverLetter);
        }
    }

    [Fact]
    public async Task Mark_applied_by_url_reports_unknown_pages()
    {
        await SeedAsync();
        var service = new ListingService(Factory(), _time);
        var result = await service.MarkAppliedByUrlAsync("https://other.test/careers/999");

        Assert.False(result.Found);
        Assert.Equal("No tracked listing matches this page.", result.Message);
    }

    [Fact]
    public async Task Mark_rejected_by_url_sets_rejected_without_cover_letter()
    {
        var (_, listingId) = await SeedAsync();
        await using (var db = await Factory().CreateDbContextAsync())
        {
            var listing = await db.Listings.FindAsync(listingId);
            listing!.CoverLetter = "";
            await db.SaveChangesAsync();
        }

        var service = new ListingService(Factory(), _time);
        var result = await service.MarkAppliedByUrlAsync("https://example.test/job", "rejected");

        Assert.True(result.Found);
        Assert.Equal("rejected", result.Status);
        await using (var db = await Factory().CreateDbContextAsync())
        {
            var listing = await db.Listings.FindAsync(listingId);
            Assert.Equal("rejected", listing!.Status);
            Assert.Equal("", listing.CoverLetter);
        }
    }

    [Fact]
    public async Task Listing_filter_follows_manual_stages()
    {
        var (workspaceId, listingId) = await SeedAsync();
        var service = new ListingService(Factory(), _time);

        var open = await service.ListAsync(workspaceId, new ListingQuery { ApplicationState = "all" });
        Assert.Contains(open.Items, item => item.Id == listingId);

        var applied = await service.ListAsync(workspaceId, new ListingQuery { ApplicationState = "applied" });
        Assert.DoesNotContain(applied.Items, item => item.Id == listingId);

        await service.UpdateAsync(listingId, new UpdateListingRequest("applied", null, null, null));
        var openAfter = await service.ListAsync(workspaceId, new ListingQuery { ApplicationState = "all" });
        Assert.DoesNotContain(openAfter.Items, item => item.Id == listingId);
        var appliedAfter = await service.ListAsync(workspaceId, new ListingQuery { ApplicationState = "applied" });
        Assert.Contains(appliedAfter.Items, item => item.Id == listingId);
    }

    [Fact]
    public async Task Cover_letter_can_be_edited_and_rendered_as_pdf()
    {
        var (_, listingId) = await SeedAsync();
        var service = new ListingService(Factory(), _time);

        var saved = await service.UpdateAsync(listingId, new UpdateListingRequest(null, null, null, "Edited letter text"));
        Assert.Equal("Edited letter text", saved.CoverLetter);

        var pdf = await service.CoverLetterPdfAsync(listingId);
        Assert.StartsWith("%PDF-1.4", System.Text.Encoding.ASCII.GetString(pdf.Content, 0, 8));
        Assert.Contains("cover-letter", pdf.FileName);
    }

    [Fact]
    public async Task Backup_export_and_replace_restore_round_trip()
    {
        var (_, listingId) = await SeedAsync();
        var service = new BackupService(Factory(), _time);

        var backup = await service.ExportAsync();
        Assert.Equal(2, backup.Version);
        var workspace = Assert.Single(backup.Workspaces);
        var exported = Assert.Single(workspace.Listings);
        Assert.Equal("Existing letter", exported.CoverLetter);
        Assert.Equal("shortlisted", exported.Status);

        var restored = await service.RestoreAsync(backup, "replace");
        Assert.Equal(1, restored.Workspaces);
        Assert.Equal(1, restored.Listings);

        await using var db = await Factory().CreateDbContextAsync();
        var listing = await db.Listings.SingleAsync();
        Assert.NotEqual(listingId, listing.Id);
        Assert.Equal("Existing letter", listing.CoverLetter);
        Assert.Equal("shortlisted", listing.Status);
        var restoredWorkspace = await db.Workspaces.SingleAsync();
        Assert.Contains("C#", restoredWorkspace.CvText);
    }

    [Fact]
    public async Task Merge_restore_does_not_duplicate_existing_listings()
    {
        await SeedAsync();
        var service = new BackupService(Factory(), _time);
        var backup = await service.ExportAsync();

        var merged = await service.RestoreAsync(backup, "merge");

        Assert.Equal(0, merged.Workspaces);
        Assert.Equal(0, merged.Listings);
        await using var db = await Factory().CreateDbContextAsync();
        Assert.Equal(1, await db.Listings.CountAsync());
    }
}
