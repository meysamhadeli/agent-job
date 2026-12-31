using AgentJob.Api.Data;
using AgentJob.Api.Features.Dtos;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Listings;
using AgentJob.Api.Features.Workspaces;
using AgentJob.Api.Features.Scans;
using AgentJob.Api.Features.Scoring;
using AgentJob.Api.Features.Crawler;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentJob.Tests;

/// <summary>
/// The pasted text resume is the only resume text AI prompts and scoring may read; the uploaded
/// CV file's extracted text (CvText) stays attachment-only.
/// </summary>
public class ResumeTextTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"agentjob-resume-{Guid.NewGuid():N}.db");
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

    private async Task<Guid> SeedAsync(string cvText, string resumeText)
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
                Roles = ["Platform Engineer"],
                Skills = ["C#"],
                Locations = ["Germany"],
                MinScore = 70,
            }.Normalized()),
            SourceOptionsJson = WorkspaceJson.Write(new SourceOptions { Terms = ["C#"], Location = "Germany" }.Normalized()),
            CvText = cvText,
            CvFileName = "cv.pdf",
            ResumeText = resumeText,
            IntervalMinutes = 720,
            ScheduleEnabled = false,
            CreatedAt = _time.GetUtcNow(),
            UpdatedAt = _time.GetUtcNow(),
        });
        db.Listings.Add(new Listing
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            Source = "linkedin",
            ExternalId = "li-1",
            Title = "Platform Engineer",
            Company = "Contoso",
            Location = "Berlin, Germany",
            JobUrl = "https://example.test/job/li-1",
            Description = "Docker and Kubernetes platform work.",
            Score = 10,
            Status = "new",
            FirstSeenAt = _time.GetUtcNow(),
            LastSeenAt = _time.GetUtcNow(),
        });
        await db.SaveChangesAsync();
        return workspaceId;
    }

    [Fact]
    public void Resume_for_ai_reads_only_the_pasted_resume_text()
    {
        var workspace = new Workspace { CvText = "Secret PDF text with Rust", ResumeText = "  Pasted resume  " };

        Assert.Equal("Pasted resume", WorkspaceResume.ForAi(workspace));
        Assert.Equal("", WorkspaceResume.ForAi(null));
        Assert.Equal("", WorkspaceResume.ForAi(new Workspace { CvText = "Secret PDF text" }));
    }

    [Fact]
    public void Suggest_seniority_reads_the_resume_headline()
    {
        Assert.Equal("senior", WorkspaceResume.SuggestSeniority("Meysam Hadeli\nSenior Software Engineer | AI Engineer\n10 years"));
        Assert.Equal("lead", WorkspaceResume.SuggestSeniority("Jane Doe\nPrincipal Engineer"));
        Assert.Equal("junior", WorkspaceResume.SuggestSeniority("Jane Doe\nJunior .NET Developer"));
        Assert.Equal("intern", WorkspaceResume.SuggestSeniority("Jane Doe\nPraktikum Softwareentwicklung"));
    }

    [Fact]
    public void Suggest_seniority_falls_back_to_the_stated_years()
    {
        Assert.Equal("senior", WorkspaceResume.SuggestSeniority("Developer with 12 years of backend work"));
        Assert.Equal("mid", WorkspaceResume.SuggestSeniority("Developer with 5 years of backend work"));
        Assert.Equal("junior", WorkspaceResume.SuggestSeniority("Developer with 2 years of backend work"));
        Assert.Equal("", WorkspaceResume.SuggestSeniority("Skills: C#, .NET, Docker"));
        Assert.Equal("", WorkspaceResume.SuggestSeniority(""));
    }

    [Fact]
    public void Suggest_seniority_ignores_lead_as_a_verb()
    {
        Assert.Equal("senior", WorkspaceResume.SuggestSeniority("Senior Developer. I lead the migration to .NET 9."));
        Assert.Equal("", WorkspaceResume.SuggestSeniority("Developer. I lead the migration to .NET 9."));
        Assert.Equal("lead", WorkspaceResume.SuggestSeniority("Developer. Tech lead for the platform team."));
    }

    [Fact]
    public void Resume_clean_caps_and_trims_the_pasted_text()
    {
        var longText = new string('a', WorkspaceResume.MaxLength + 100);

        Assert.Equal("trimmed", WorkspaceResume.Clean("  trimmed  "));
        Assert.Equal(WorkspaceResume.MaxLength, WorkspaceResume.Clean(longText).Length);
        Assert.Equal("", WorkspaceResume.Clean(null));
    }

    [Fact]
    public void Long_resume_text_does_not_dilute_a_focused_profile()
    {
        var engine = new ScoreEngine();
        var profile = new SearchProfile
        {
            Roles = ["C# Developer"],
            Skills = ["C#", ".NET", "ASP.NET Core", "SQL"],
            MinScore = 70,
        }.Normalized();
        var listing = new ListingText(
            "Senior Backend Developer", "Contoso", "Berlin", "C#, .NET, ASP.NET Core and SQL with Docker.",
            false, "fulltime", null, new DateOnly(2026, 12, 20), null, null);
        var resumeText = "Senior Software Engineer with 10 years. Skills: " +
            "Docker, Kubernetes, React, Angular, TypeScript, JavaScript, Redis, RabbitMQ, Kafka, Azure, AWS.";

        var plain = engine.Score(listing, profile, new DateOnly(2026, 12, 25));
        var withResume = engine.Score(listing, profile, new DateOnly(2026, 12, 25), new ScoreContext(ResumeText: resumeText));

        // Four of the five asks come from the profile; the resume text closes the Docker gap without
        // the eleven unused skills it also names dragging the line down.
        Assert.Equal(0.8, plain.Lines.Single(line => line.Key == "skills").Ratio);
        Assert.Equal(1.0, withResume.Lines.Single(line => line.Key == "skills").Ratio);
        Assert.Contains("Job needs C#, .NET, ASP.NET Core, SQL", withResume.Lines.Single(line => line.Key == "skills").Note);
        Assert.Contains("from the resume text", withResume.Lines.Single(line => line.Key == "skills").Note);
        Assert.True(withResume.Total >= plain.Total);
    }

    [Fact]
    public void Resume_skills_cover_the_asks_the_profile_alone_does_not()
    {
        var engine = new ScoreEngine();
        var profile = new SearchProfile
        {
            Roles = ["C# Developer"],
            Skills = ["C#", ".NET", "ASP.NET Core", "SQL"],
            MinScore = 70,
        }.Normalized();
        var listing = new ListingText(
            "Backend Developer", "Contoso", "Berlin", "C# and .NET with Docker, Kubernetes and React.",
            false, "fulltime", null, new DateOnly(2026, 12, 20), null, null);
        var resumeText = "Skills: Docker, Kubernetes, React, Angular, TypeScript, Redis.";

        var plain = engine.Score(listing, profile, new DateOnly(2026, 12, 25));
        var result = engine.Score(listing, profile, new DateOnly(2026, 12, 25), new ScoreContext(ResumeText: resumeText));
        var skills = result.Lines.Single(line => line.Key == "skills");

        // The ad asks for five skills: the profile covers two, the resume text the other three.
        Assert.Equal(0.4, plain.Lines.Single(line => line.Key == "skills").Ratio);
        Assert.Equal(1.0, skills.Ratio);
        Assert.Contains("Job needs C#, .NET", skills.Note);
        Assert.Contains("from the resume text", skills.Note);
    }

    [Fact]
    public void Seniority_is_read_from_the_resume_text_when_the_profile_leaves_it_empty()
    {
        var engine = new ScoreEngine();
        var profile = new SearchProfile
        {
            Roles = ["C# Developer"],
            Skills = ["C#", ".NET"],
            Seniority = "",
            MinScore = 70,
        }.Normalized();
        var resumeText = "Jane Doe\nSenior Software Engineer | AI Engineer\n10 years of backend work";
        var internship = new ListingText(
            "Praktikum Software-Entwicklung C# / .NET", "Contoso", "Berlin", "C# and .NET",
            false, "internship", null, new DateOnly(2026, 12, 20), null, null);
        var seniorAd = new ListingText(
            "Senior Backend Developer C# / .NET", "Contoso", "Berlin", "C# and .NET",
            false, "fulltime", "senior", new DateOnly(2026, 12, 20), null, null);

        var plain = engine.Score(internship, profile, new DateOnly(2026, 12, 25));
        Assert.DoesNotContain(plain.Lines, line => line.Key == "seniority");

        var context = new ScoreContext(ResumeText: resumeText);
        var internScore = engine.Score(internship, profile, new DateOnly(2026, 12, 25), context);
        var seniorScore = engine.Score(seniorAd, profile, new DateOnly(2026, 12, 25), context);
        var line = internScore.Lines.Single(item => item.Key == "seniority");

        Assert.Equal(0.0, line.Ratio);
        Assert.Contains("read from the resume text", line.Note);
        Assert.True(seniorScore.Total > internScore.Total, $"senior {seniorScore.Total} vs intern {internScore.Total}");
    }

    [Fact]
    public async Task Schema_upgrade_keeps_the_resume_text_column_and_is_idempotent()
    {
        await using var db = await Factory().CreateDbContextAsync();
        var first = await db.Database
            .SqlQueryRaw<int>("SELECT COUNT(*) AS \"Value\" FROM pragma_table_info('Workspaces') WHERE name = 'ResumeText'")
            .SingleAsync();
        Assert.Equal(1, first);

        await SchemaUpgrade.EnsureAsync(db);

        var second = await db.Database
            .SqlQueryRaw<int>("SELECT COUNT(*) AS \"Value\" FROM pragma_table_info('Workspaces') WHERE name = 'ResumeText'")
            .SingleAsync();
        Assert.Equal(1, second);
    }

    [Fact]
    public async Task Rescore_ignores_the_uploaded_cv_text_and_uses_the_pasted_resume_text()
    {
        // The PDF extraction lists Docker/Kubernetes, the pasted resume text does not.
        var workspaceId = await SeedAsync("Skills: Docker, Kubernetes", "");

        var result = await CreateService().RescoreAsync(workspaceId);

        await using var db = await Factory().CreateDbContextAsync();
        var listing = await db.Listings.AsNoTracking().SingleAsync(l => l.WorkspaceId == workspaceId);
        var lines = WorkspaceJson.ReadList<ScoreLine>(listing.ScoreJson);
        var skills = lines.Single(line => line.Key == "skills");
        Assert.Equal(0, skills.Ratio);
        Assert.DoesNotContain("from the resume text", skills.Note);
        Assert.Equal(1, result.Total);
    }

    [Fact]
    public async Task Rescore_scores_the_pasted_resume_text_skills()
    {
        var workspaceId = await SeedAsync("Skills: PHP", "Skills: Docker, Kubernetes");

        await CreateService().RescoreAsync(workspaceId);

        await using var db = await Factory().CreateDbContextAsync();
        var listing = await db.Listings.AsNoTracking().SingleAsync(l => l.WorkspaceId == workspaceId);
        var skills = WorkspaceJson.ReadList<ScoreLine>(listing.ScoreJson).Single(line => line.Key == "skills");
        Assert.True(skills.Ratio > 0);
        Assert.Contains("from the resume text", skills.Note);
        Assert.DoesNotContain("PHP", skills.Note);
    }

    [Fact]
    public async Task Updating_resume_text_persists_it_and_reranks_the_feed()
    {
        var workspaceId = await SeedAsync("Skills: PHP", "");
        var service = CreateService();

        var updated = await service.UpdateAsync(workspaceId, new UpdateWorkspaceRequest(
            null, null, null, null, null, null, "Skills: Docker, Kubernetes"));

        Assert.Equal("Skills: Docker, Kubernetes", updated.ResumeText);
        Assert.Equal("Skills: PHP", updated.CvText);
        await using var db = await Factory().CreateDbContextAsync();
        var listing = await db.Listings.AsNoTracking().SingleAsync(l => l.WorkspaceId == workspaceId);
        var skills = WorkspaceJson.ReadList<ScoreLine>(listing.ScoreJson).Single(line => line.Key == "skills");
        Assert.True(skills.Ratio > 0);
        Assert.Contains("from the resume text", skills.Note);
    }

    [Fact]
    public async Task Rescoring_after_a_resume_text_change_keeps_the_uploaded_cv_text_out_of_the_score()
    {
        var workspaceId = await SeedAsync("Skills: Docker, Kubernetes", "Skills: PHP, Go");
        var service = CreateService();

        // Going from a pasted resume with an extra skill to one with skills the listing lacks drops the skill line.
        var updated = await service.UpdateAsync(workspaceId, new UpdateWorkspaceRequest(
            null, null, null, null, null, null, "Skills: PHP"));

        Assert.Equal("Skills: PHP", updated.ResumeText);
        await using var db = await Factory().CreateDbContextAsync();
        var listing = await db.Listings.AsNoTracking().SingleAsync(l => l.WorkspaceId == workspaceId);
        var skills = WorkspaceJson.ReadList<ScoreLine>(listing.ScoreJson).Single(line => line.Key == "skills");
        Assert.Equal(0, skills.Ratio);
    }
}
