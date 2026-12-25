using AgentJob.Api.Data;
using AgentJob.Api.Features.Listings;
using AgentJob.Api.Features.Profiles;
using AgentJob.Api.Features.Scans;
using AgentJob.Api.Features.Scoring;
using AgentJob.Api.JobSpy;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentJob.Tests;

public class ScanServiceTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"autojob-test-{Guid.NewGuid():N}.db");
    private readonly FixedTimeProvider _time = new(new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero));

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

        public async Task<AgentJobDb> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            return CreateDbContext();
        }
    }

    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = _databasePath, ForeignKeys = true }.ToString();

    private TestDbContextFactory Factory() => new(ConnectionString);

    public async Task InitializeAsync()
    {
        await using var db = Factory().CreateDbContext();
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_databasePath); } catch { /* best effort */ }
        return Task.CompletedTask;
    }

    private async Task<(Guid WorkspaceId, Guid RunId)> SeedWorkspaceAsync(
        List<string>? terms = null,
        int maxDetails = 40,
        List<string>? exclude = null,
        int resultsPerTerm = 25,
        List<string>? boards = null)
    {
        var profile = new SearchProfile
        {
            Roles = ["C# Developer", ".NET Developer"],
            Skills = ["C#", ".NET", "SQL"],
            Locations = ["Germany"],
            ExcludeKeywords = exclude ?? [],
            MinScore = 70,
        }.Normalized();
        var options = new SourceOptions
        {
            Boards = boards ?? ["linkedin"],
            Terms = terms ?? ["C#"],
            Location = "Germany",
            ResultsPerTerm = resultsPerTerm,
            FetchDescriptions = true,
            MaxDetailsPerRun = maxDetails,
        }.Normalized();
        var workspaceId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        await using var db = Factory().CreateDbContext();
        db.Workspaces.Add(new Workspace
        {
            Id = workspaceId,
            Title = "Test",
            Goal = "Find C# jobs",
            ProfileJson = WorkspaceJson.Write(profile),
            SourceOptionsJson = WorkspaceJson.Write(options),
            CreatedAt = _time.GetUtcNow(),
            UpdatedAt = _time.GetUtcNow(),
            ScheduleEnabled = false,
        });
        db.ScanRuns.Add(new ScanRun
        {
            Id = runId,
            WorkspaceId = workspaceId,
            Trigger = "manual",
            Status = "running",
            Stage = "starting",
            StartedAt = _time.GetUtcNow(),
        });
        await db.SaveChangesAsync();
        return (workspaceId, runId);
    }

    private ScanService CreateService(FakeProvider provider, JobSpyOptions? options = null, LinkedInJobPageClient? pages = null) =>
        new(Factory(), provider, new ScoreEngine(), _time, NullLogger<ScanService>.Instance,
            jobSpyOptions: options is null ? null : Microsoft.Extensions.Options.Options.Create(options),
            linkedInPages: pages);

    [Fact]
    public async Task ExecuteRun_skips_a_board_that_recently_rate_limited()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        var provider = new FakeProvider();
        provider.SearchResults["C#"] = new JobSpySearchResponse(
            "search-1",
            new Dictionary<string, int>(),
            [],
            new Dictionary<string, string> { ["linkedin"] = "response status code 429 (blocked: use a proxy)" },
            []);
        var options = new JobSpyOptions { SearchDelayMilliseconds = 0, DetailDelayMilliseconds = 0, RateLimitCooldownMinutes = 15, RateLimitRetryCount = 0 };
        var service = CreateService(provider, options);

        await service.ExecuteRunAsync(workspaceId, runId);

        var secondRunId = Guid.NewGuid();
        await using (var db = await Factory().CreateDbContextAsync())
        {
            db.ScanRuns.Add(new ScanRun
            {
                Id = secondRunId,
                WorkspaceId = workspaceId,
                Trigger = "manual",
                Status = "running",
                Stage = "starting",
                StartedAt = _time.GetUtcNow(),
            });
            await db.SaveChangesAsync();
        }
        await service.ExecuteRunAsync(workspaceId, secondRunId);

        Assert.Single(provider.SearchRequests);
        await using var check = await Factory().CreateDbContextAsync();
        var second = await check.ScanRuns.FindAsync(secondRunId);
        Assert.Equal("completed", second!.Status);
        Assert.Contains("slow down", second.IssuesJson);
    }

    [Fact]
    public async Task ExecuteRun_waits_and_retries_a_board_that_rate_limited()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        var provider = new FakeProvider();
        var linkedinCalls = 0;
        provider.SearchHandler = request =>
        {
            if (request.SearchTerm != "C#") return new JobSpySearchResponse($"search-{request.SearchTerm}", new(), [], [], []);
            linkedinCalls++;
            return linkedinCalls == 1
                ? new JobSpySearchResponse(
                    "search-failed",
                    new Dictionary<string, int>(),
                    [],
                    new Dictionary<string, string> { ["linkedin"] = "response status code 429 (blocked: use a proxy)" },
                    [])
                : new JobSpySearchResponse(
                    "search-ok",
                    new Dictionary<string, int> { ["linkedin"] = 1 },
                    [new JobSpyJob { Id = "li-1", Site = "linkedin", Title = "C# Developer", Company = "ACME", Location = "Berlin, Germany" }],
                    [],
                    []);
        };
        var options = new JobSpyOptions
        {
            SearchDelayMilliseconds = 0,
            DetailDelayMilliseconds = 0,
            RateLimitRetryCount = 2,
            RateLimitRetryDelaySeconds = 0,
            RateLimitCooldownMinutes = 15,
        };

        await CreateService(provider, options).ExecuteRunAsync(workspaceId, runId);

        Assert.Equal(2, linkedinCalls);
        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Equal("completed", run!.Status);
        Assert.DoesNotContain("429", run.IssuesJson);
        var listing = Assert.Single(await db.Listings.Where(l => l.WorkspaceId == workspaceId).ToListAsync());
        Assert.Equal("li-1", listing.ExternalId);
    }

    [Fact]
    public async Task ExecuteRun_saves_scores_and_fetches_details()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        var provider = new FakeProvider();
        provider.SearchResults["C#"] = new JobSpySearchResponse(
            "search-1",
            new Dictionary<string, int> { ["linkedin"] = 2 },
            [
                new JobSpyJob
                {
                    Id = "li-1",
                    Site = "linkedin",
                    Title = "C# .NET Developer",
                    Company = "ACME",
                    Location = "Berlin, Germany",
                    JobUrl = "https://www.linkedin.com/jobs/view/1",
                    DatePosted = new DateOnly(2026, 12, 21),
                },
                new JobSpyJob
                {
                    Id = "li-2",
                    Site = "linkedin",
                    Title = "PHP Developer",
                    Company = "Beta",
                    Location = "Berlin, Germany",
                    JobUrl = "https://www.linkedin.com/jobs/view/2",
                },
            ],
            [],
            []);
        provider.Details["li-1"] = "We work with C#, .NET and SQL every day.";

        var service = CreateService(provider);
        await service.ExecuteRunAsync(workspaceId, runId);

        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.NotNull(run);
        Assert.Equal("completed", run!.Status);
        Assert.Equal(2, run.FoundCount);
        Assert.Equal(2, run.NewCount);
        Assert.True(run.RequestsCount >= 2);

        var listings = await db.Listings.Where(l => l.WorkspaceId == workspaceId).OrderBy(l => l.ExternalId).ToListAsync();
        Assert.Equal(2, listings.Count);
        var first = listings.Single(l => l.ExternalId == "li-1");
        Assert.Equal("We work with C#, .NET and SQL every day.", first.Description);
        Assert.True(first.Score >= 70, $"score was {first.Score}");
        Assert.False(first.Excluded);
        Assert.NotEqual("[]", first.ScoreJson);
        Assert.Equal(runId, first.FirstRunId);
        Assert.Contains(listings, l => l.Title == "PHP Developer");
    }

    [Fact]
    public async Task ExecuteRun_upserts_existing_listing_instead_of_duplicating()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        var provider = new FakeProvider();
        provider.SearchResults["C#"] = new JobSpySearchResponse(
            "search-1",
            new Dictionary<string, int> { ["linkedin"] = 1 },
            [new JobSpyJob { Id = "li-1", Site = "linkedin", Title = "C# Developer", Company = "ACME", Location = "Berlin, Germany" }],
            [],
            []);

        await CreateService(provider).ExecuteRunAsync(workspaceId, runId);

        var secondRunId = Guid.NewGuid();
        await using (var db = await Factory().CreateDbContextAsync())
        {
            db.ScanRuns.Add(new ScanRun
            {
                Id = secondRunId,
                WorkspaceId = workspaceId,
                Trigger = "manual",
                Status = "running",
                Stage = "starting",
                StartedAt = _time.GetUtcNow(),
            });
            await db.SaveChangesAsync();
        }
        provider.SearchResults["C#"] = new JobSpySearchResponse(
            "search-2",
            new Dictionary<string, int> { ["linkedin"] = 1 },
            [new JobSpyJob { Id = "li-1", Site = "linkedin", Title = "C# Developer (updated)", Company = "ACME", Location = "Berlin, Germany" }],
            [],
            []);
        await CreateService(provider).ExecuteRunAsync(workspaceId, secondRunId);

        await using var check = await Factory().CreateDbContextAsync();
        var listings = await check.Listings.Where(l => l.WorkspaceId == workspaceId).ToListAsync();
        var listing = Assert.Single(listings);
        Assert.Equal("C# Developer (updated)", listing.Title);
        var second = await check.ScanRuns.FindAsync(secondRunId);
        Assert.Equal(1, second!.FoundCount);
        Assert.Equal(0, second.NewCount);
    }

    [Fact]
    public async Task ExecuteRun_reports_partial_status_when_a_board_fails()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        var provider = new FakeProvider();
        provider.SearchResults["C#"] = new JobSpySearchResponse(
            "search-1",
            new Dictionary<string, int> { ["linkedin"] = 1 },
            [new JobSpyJob { Id = "li-1", Site = "linkedin", Title = "C# Developer", Company = "ACME", Location = "Berlin, Germany" }],
            new Dictionary<string, string> { ["indeed"] = "429 rate limited" },
            []);

        await CreateService(provider).ExecuteRunAsync(workspaceId, runId);

        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Equal("partial", run!.Status);
        Assert.Contains("429 rate limited", run.IssuesJson);
    }

    [Fact]
    public async Task ExecuteRun_marks_failed_when_no_terms_are_configured()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync(terms: []);
        await using (var db = await Factory().CreateDbContextAsync())
        {
            var workspace = await db.Workspaces.FindAsync(workspaceId);
            workspace!.Goal = "";
            workspace.ProfileJson = WorkspaceJson.Write(new SearchProfile().Normalized());
            await db.SaveChangesAsync();
        }

        await CreateService(new FakeProvider()).ExecuteRunAsync(workspaceId, runId);

        await using var check = await Factory().CreateDbContextAsync();
        var run = await check.ScanRuns.FindAsync(runId);
        Assert.Equal("failed", run!.Status);
        Assert.Contains("search terms", run.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteRun_limits_linkedin_page_reads_to_max_details()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync(maxDetails: 2);
        var provider = new FakeProvider();
        provider.SearchResults["C#"] = new JobSpySearchResponse(
            "search-1",
            new Dictionary<string, int> { ["linkedin"] = 4 },
            Enumerable.Range(1, 4).Select(n => LinkedInJob(n)).ToList(),
            [],
            []);
        var pages = new FakeLinkedInPages(Enumerable.Range(1, 4).ToDictionary(
            n => (1000000 + n).ToString(),
            n => new LinkedInPageData($"Page description {n}", $"https://media.licdn.com/company-logo-{n}.png", null, null, null, null)));
        var options = new JobSpyOptions { SearchDelayMilliseconds = 0, DetailDelayMilliseconds = 0, LinkedInPageDelayMilliseconds = 0, LinkedInPageBudgetSeconds = 0 };

        await CreateService(provider, options, pages).ExecuteRunAsync(workspaceId, runId);

        Assert.Equal(["1000001", "1000002"], pages.Requested);
        await using var db = await Factory().CreateDbContextAsync();
        Assert.Equal(2, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId && l.CompanyLogo != null && l.CompanyLogo != ""));
        Assert.Equal(2, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId && l.Description != null && l.Description != ""));
    }

    [Fact]
    public async Task ExecuteRun_reads_linkedin_job_pages_for_logos_and_descriptions()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync(maxDetails: 10);
        var provider = new FakeProvider();
        provider.SearchResults["C#"] = new JobSpySearchResponse(
            "search-1",
            new Dictionary<string, int> { ["linkedin"] = 1 },
            [LinkedInJob(1)],
            [],
            []);
        var pages = new FakeLinkedInPages(new Dictionary<string, LinkedInPageData>
        {
            ["1000001"] = new LinkedInPageData(
                "Full description from the LinkedIn page.",
                "https://media.licdn.com/dms/image/v2/company-logo_100_100/test_logo",
                "mid-senior level",
                "fulltime",
                "engineering",
                "software development"),
        });
        var options = new JobSpyOptions { SearchDelayMilliseconds = 0, DetailDelayMilliseconds = 0, LinkedInPageDelayMilliseconds = 0, LinkedInPageBudgetSeconds = 0 };

        await CreateService(provider, options, pages).ExecuteRunAsync(workspaceId, runId);

        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Equal("completed", run!.Status);
        Assert.Equal(provider.SearchRequests.Count + provider.DetailCalls.Count + pages.Requested.Count, run.RequestsCount);
        Assert.Single(pages.Requested);
        var listing = await db.Listings.SingleAsync(l => l.WorkspaceId == workspaceId);
        Assert.Equal("https://media.licdn.com/dms/image/v2/company-logo_100_100/test_logo", listing.CompanyLogo);
        Assert.Equal("Full description from the LinkedIn page.", listing.Description);
        Assert.Equal("mid-senior level", listing.JobLevel);
        Assert.Equal("fulltime", listing.JobType);
        Assert.Equal("software development", listing.CompanyIndustry);
        Assert.Contains("engineering", listing.RawJson);
    }

    [Fact]
    public async Task ExecuteRun_stops_reading_linkedin_pages_when_rate_limited()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync(maxDetails: 10);
        var provider = new FakeProvider();
        provider.SearchResults["C#"] = new JobSpySearchResponse(
            "search-1",
            new Dictionary<string, int> { ["linkedin"] = 3 },
            Enumerable.Range(1, 3).Select(LinkedInJob).ToList(),
            [],
            []);
        var pages = new FakeLinkedInPages([], LinkedInPageStatus.RateLimited);
        var options = new JobSpyOptions
        {
            SearchDelayMilliseconds = 0,
            DetailDelayMilliseconds = 0,
            LinkedInPageDelayMilliseconds = 0,
            LinkedInPageBudgetSeconds = 0,
            RateLimitRetryCount = 0,
        };

        await CreateService(provider, options, pages).ExecuteRunAsync(workspaceId, runId);

        // The first 429 ends the page reading step instead of losing the listings found.
        Assert.Single(pages.Requested);
        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Equal("completed", run!.Status);
        Assert.Contains("LinkedIn stopped answering listing pages", run.IssuesJson);
        Assert.Equal(3, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId));
    }

    [Fact]
    public async Task ExecuteRun_records_a_cancelled_run_when_the_scan_is_stopped()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync(resultsPerTerm: 100);
        using var cancellation = new CancellationTokenSource();
        var provider = new FakeProvider
        {
            SearchHandler = request =>
            {
                var jobs = Enumerable.Range(1, 25).Select(n => LinkedInJob(n)).ToList();
                // Stop the scan while the first page is in flight.
                cancellation.Cancel();
                return new JobSpySearchResponse(
                    $"search-{request.SearchTerm}-{request.Offset}",
                    new Dictionary<string, int> { ["linkedin"] = jobs.Count },
                    jobs,
                    [],
                    []);
            },
        };

        await CreateService(provider).ExecuteRunAsync(workspaceId, runId, cancellation.Token);

        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Equal("cancelled", run!.Status);
        Assert.Equal("stopped", run.Stage);
        Assert.Null(run.Error);
        Assert.NotNull(run.FinishedAt);
        // The listings already found are kept.
        Assert.Equal(25, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId));
    }

    [Fact]
    public void CancelScan_reports_false_when_no_scan_is_running()
    {
        var service = CreateService(new FakeProvider());
        Assert.False(service.CancelScan(Guid.NewGuid()));
    }

    [Fact]
    public async Task ExecuteRun_pages_through_results_and_reads_details_from_each_page()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync(maxDetails: 2, resultsPerTerm: 50);
        var provider = new FakeProvider
        {
            SearchHandler = request =>
            {
                var jobs = Enumerable.Range(request.Offset + 1, request.ResultsWanted)
                    .Select(n => new JobSpyJob
                    {
                        Id = $"li-{n}",
                        Site = "linkedin",
                        Title = $"C# Developer {n}",
                        Company = $"ACME {n}",
                        Location = "Berlin, Germany",
                    })
                    .ToList();
                return new JobSpySearchResponse(
                    $"search-{request.Offset}",
                    new Dictionary<string, int> { ["linkedin"] = jobs.Count },
                    jobs,
                    [],
                    []);
            },
        };
        provider.Details["li-1"] = "Description 1";
        provider.Details["li-2"] = "Description 2";

        await CreateService(provider).ExecuteRunAsync(workspaceId, runId);

        var csharpRequests = provider.SearchRequests.Where(request => request.SearchTerm == "C#").ToList();
        Assert.Equal([0, 25], csharpRequests.Select(request => request.Offset).ToList());
        Assert.All(provider.SearchRequests, request => Assert.Equal(25, request.ResultsWanted));
        // Full records are read from the cached search of each page, five job ids per call.
        Assert.Equal(["search-0", "search-25"], provider.DetailCalls.Select(call => call.SearchId).Distinct().ToList());
        Assert.Equal(10, provider.DetailCalls.Count);

        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Equal("completed", run!.Status);
        Assert.Equal(50, run.FoundCount);
        Assert.Equal(50, run.NewCount);
        Assert.Equal(provider.SearchRequests.Count + provider.DetailCalls.Count, run.RequestsCount);
        Assert.Equal(50, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId));
        Assert.Equal(2, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId && l.Description != null && l.Description != ""));
    }

    [Fact]
    public async Task ExecuteRun_stops_paging_a_term_when_pages_stop_adding_new_listings()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync(resultsPerTerm: 200);
        JobSpyJob Job(int n) => new()
        {
            Id = $"li-{n}",
            Site = "linkedin",
            Title = $"C# Developer {n}",
            Company = $"ACME {n}",
            Location = "Berlin, Germany",
        };
        var provider = new FakeProvider
        {
            SearchHandler = request =>
            {
                if (request.SearchTerm != "C#")
                    return new JobSpySearchResponse($"search-{request.SearchTerm}", new(), [], [], []);
                var jobs = new List<JobSpyJob>();
                if (request.Offset == 0)
                {
                    jobs.AddRange(Enumerable.Range(1, 25).Select(Job));
                }
                else
                {
                    jobs.AddRange(Enumerable.Range(1, 23).Select(Job));
                    jobs.AddRange(Enumerable.Range(request.Offset + 1, 2).Select(Job));
                }
                return new JobSpySearchResponse(
                    $"search-{request.Offset}",
                    new Dictionary<string, int> { ["linkedin"] = jobs.Count },
                    jobs,
                    [],
                    []);
            },
        };

        await CreateService(provider).ExecuteRunAsync(workspaceId, runId);

        // Two low-yield pages in a row end this term; a single one is tolerated while the next
        // page can still add new listings.
        var csharpRequests = provider.SearchRequests.Where(request => request.SearchTerm == "C#").ToList();
        Assert.Equal([0, 25, 50], csharpRequests.Select(request => request.Offset).ToList());
        await using var db = await Factory().CreateDbContextAsync();
        Assert.Equal(29, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId));
    }

    [Fact]
    public async Task ExecuteRun_records_term_performance_stats()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        var provider = new FakeProvider();
        provider.SearchResults["C#"] = new JobSpySearchResponse(
            "search-1",
            new Dictionary<string, int> { ["linkedin"] = 2 },
            [
                new JobSpyJob { Id = "li-1", Site = "linkedin", Title = "C# .NET Developer", Company = "ACME", Location = "Berlin, Germany" },
                new JobSpyJob { Id = "li-2", Site = "linkedin", Title = "PHP Developer", Company = "Beta", Location = "Berlin, Germany" },
            ],
            [],
            []);
        provider.Details["li-1"] = "We work with C#, .NET and SQL every day.";

        await CreateService(provider).ExecuteRunAsync(workspaceId, runId);

        await using var db = await Factory().CreateDbContextAsync();
        var stat = await db.ScanTermStats.SingleAsync(row => row.WorkspaceId == workspaceId && row.TermKey == "c#");
        Assert.Equal("C#", stat.Term);
        Assert.Equal(1, stat.Runs);
        Assert.Equal(2, stat.Found);
        Assert.Equal(2, stat.NewCount);
        Assert.Equal(1, stat.Strong);
        Assert.Equal(2, stat.Scored);
        Assert.True(stat.ScoreSum > 0);
        Assert.Equal(2, stat.LastFound);
        Assert.Equal(1, stat.LastStrong);
    }

    [Fact]
    public async Task ExecuteRun_reuses_proven_terms_and_skips_terms_that_never_matched()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        await using (var db = await Factory().CreateDbContextAsync())
        {
            db.ScanTermStats.Add(new ScanTermStat
            {
                WorkspaceId = workspaceId,
                Term = "AI Engineer",
                TermKey = "ai engineer",
                Runs = 2,
                Strong = 4,
                Scored = 6,
                ScoreSum = 480,
                LastRunAt = _time.GetUtcNow(),
            });
            db.ScanTermStats.Add(new ScanTermStat
            {
                WorkspaceId = workspaceId,
                Term = "Softwareentwickler",
                TermKey = "softwareentwickler",
                Runs = 3,
                Strong = 0,
                LastRunAt = _time.GetUtcNow(),
            });
            await db.SaveChangesAsync();
        }
        var provider = new FakeProvider();
        provider.SearchResults["C#"] = new JobSpySearchResponse(
            "search-1",
            new Dictionary<string, int> { ["linkedin"] = 1 },
            [new JobSpyJob { Id = "li-1", Site = "linkedin", Title = "C# Developer", Company = "ACME", Location = "Berlin, Germany" }],
            [],
            []);

        await CreateService(provider).ExecuteRunAsync(workspaceId, runId);

        var searched = provider.SearchRequests.Select(request => request.SearchTerm).ToList();
        Assert.Equal("C#", searched[0]);
        Assert.Equal("AI Engineer", searched[1]);
        Assert.DoesNotContain(searched, term => string.Equals(term, "Softwareentwickler", StringComparison.OrdinalIgnoreCase));

        await using var check = await Factory().CreateDbContextAsync();
        var proven = await check.ScanTermStats.SingleAsync(row => row.WorkspaceId == workspaceId && row.TermKey == "ai engineer");
        Assert.Equal(3, proven.Runs);
        Assert.Equal(4, proven.Strong);
        Assert.Equal(0, proven.LastFound);
    }

    [Fact]
    public async Task ExecuteRun_retries_a_board_after_a_transient_failure_on_the_next_term()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync(terms: ["C#", ".NET"], boards: ["linkedin", "indeed"]);
        var provider = new FakeProvider
        {
            SearchHandler = request =>
            {
                if (request.SearchTerm == "C#")
                {
                    Assert.Contains("linkedin", request.Sites);
                    Assert.Contains("indeed", request.Sites);
                    return new JobSpySearchResponse(
                        "search-csharp",
                        new Dictionary<string, int> { ["linkedin"] = 1 },
                        [new JobSpyJob { Id = "li-1", Site = "linkedin", Title = "C# Developer", Company = "ACME", Location = "Berlin, Germany" }],
                        new Dictionary<string, string> { ["indeed"] = "read operation timed out" },
                        []);
                }
                if (request.SearchTerm == ".NET")
                {
                    // One transient board error must not drop Indeed for the rest of the scan.
                    Assert.Contains("indeed", request.Sites);
                    return new JobSpySearchResponse(
                        "search-dotnet",
                        new Dictionary<string, int> { ["indeed"] = 1 },
                        [new JobSpyJob { Id = "in-1", Site = "indeed", Title = ".NET Developer", Company = "Beta", Location = "Berlin, Germany" }],
                        new Dictionary<string, string>(),
                        new Dictionary<string, List<string>>());
                }
                return new JobSpySearchResponse(
                    $"search-{request.SearchTerm}",
                    new Dictionary<string, int>(),
                    [],
                    new Dictionary<string, string>(),
                    new Dictionary<string, List<string>>());
            },
        };

        await CreateService(provider).ExecuteRunAsync(workspaceId, runId);

        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.NotNull(run);
        Assert.Equal("partial", run!.Status);
        Assert.Equal(2, run.FoundCount);
        var sites = await db.Listings.Where(l => l.WorkspaceId == workspaceId).Select(l => l.Source).ToListAsync();
        Assert.Contains("linkedin", sites);
        Assert.Contains("indeed", sites);
        Assert.Contains(provider.SearchRequests, request => request.SearchTerm == ".NET" && request.Sites.Contains("indeed"));
    }

    private static JobSpyJob LinkedInJob(int n) => new()
    {
        Id = $"li-{1000000 + n}",
        Site = "linkedin",
        Title = $"C# Developer {n}",
        Company = $"ACME {n}",
        Location = "Berlin, Germany",
        JobUrl = $"https://www.linkedin.com/jobs/view/{1000000 + n}",
    };

    private sealed record DetailCall(string SearchId, List<string> Ids);

    private sealed class FakeLinkedInPages(
        Dictionary<string, LinkedInPageData> pages,
        LinkedInPageStatus status = LinkedInPageStatus.Ok)
        : LinkedInJobPageClient(NullLogger<LinkedInJobPageClient>.Instance)
    {
        public List<string> Requested { get; } = [];

        public override Task<LinkedInPageResult> FetchAsync(string jobId, CancellationToken cancellationToken = default)
        {
            Requested.Add(jobId);
            if (status != LinkedInPageStatus.Ok)
                return Task.FromResult(new LinkedInPageResult(status, null, "HTTP 429"));
            return Task.FromResult(pages.TryGetValue(jobId, out var data)
                ? new LinkedInPageResult(LinkedInPageStatus.Ok, data)
                : new LinkedInPageResult(LinkedInPageStatus.NotFound, null, "HTTP 404"));
        }
    }

    private sealed class FakeProvider : IJobSpySearchProvider
    {
        public Dictionary<string, JobSpySearchResponse> SearchResults { get; } = [];
        public Dictionary<string, string> Details { get; } = [];
        public List<string> DetailRequests { get; } = [];
        public List<JobSpySearchRequest> SearchRequests { get; } = [];
        public List<DetailCall> DetailCalls { get; } = [];
        public Func<JobSpySearchRequest, JobSpySearchResponse>? SearchHandler { get; set; }

        public Task<McpServerInfo> PingAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new McpServerInfo("jobspy", "1.5.0"));

        public Task<JobSpySearchResponse> SearchAsync(JobSpySearchRequest request, CancellationToken cancellationToken = default)
        {
            SearchRequests.Add(request);
            if (SearchHandler is not null) return Task.FromResult(SearchHandler(request));
            if (SearchResults.TryGetValue(request.SearchTerm, out var result)) return Task.FromResult(result);
            // The planner adds expansion terms next to the keywords; only seeded ones have results.
            return Task.FromResult(new JobSpySearchResponse(
                $"search-{request.SearchTerm}",
                new Dictionary<string, int>(),
                [],
                [],
                []));
        }

        public Task<JobSpyDetailsResponse> GetDetailsAsync(
            string searchId,
            IReadOnlyList<string> jobIds,
            CancellationToken cancellationToken = default)
        {
            DetailRequests.AddRange(jobIds);
            DetailCalls.Add(new DetailCall(searchId, jobIds.ToList()));
            var jobs = jobIds
                .Where(Details.ContainsKey)
                .Select(id => new JobSpyJob { Id = id, Description = Details[id] })
                .ToList();
            var missing = jobIds.Where(id => !Details.ContainsKey(id)).ToList();
            return Task.FromResult(new JobSpyDetailsResponse(jobs, missing));
        }
    }
}
