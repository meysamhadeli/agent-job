using AgentJob.Api.Data;
using AgentJob.Api.Features.Listings;
using AgentJob.Api.Features.Workspaces;
using AgentJob.Api.Features.Scans;
using AgentJob.Api.Features.Scoring;
using AgentJob.Api.Features.Crawler;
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
        List<string>? boards = null,
        int jobsPerBatch = CrawlerOptions.DefaultBatchSize)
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
            JobsPerBatch = jobsPerBatch,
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

    private ScanService CreateService(ICrawlerSearchProvider provider, CrawlerOptions? options = null, LinkedInJobPageClient? pages = null) =>
        new(Factory(), provider, new ScoreEngine(), _time, NullLogger<ScanService>.Instance,
            crawlerOptions: options is null ? null : Microsoft.Extensions.Options.Options.Create(options),
            linkedInPages: pages);

    [Fact]
    public async Task DraftDescription_falls_back_to_the_profile_when_the_assistant_is_missing()
    {
        var (workspaceId, _) = await SeedWorkspaceAsync();
        var service = CreateService(new FakeProvider());

        var want = await service.DraftDescriptionAsync(workspaceId, new AgentJob.Api.Features.Dtos.DraftDescriptionRequest());
        var exclude = await service.DraftDescriptionAsync(workspaceId, new AgentJob.Api.Features.Dtos.DraftDescriptionRequest(Exclude: true));

        Assert.False(want.AiUsed);
        Assert.Contains("C# Developer or .NET Developer", want.Description);
        Assert.Contains("C#", want.Description);
        Assert.False(exclude.AiUsed);
        Assert.Contains("No roles outside C# Developer or .NET Developer", exclude.Description);
    }

    [Fact]
    public async Task ExecuteRun_waits_out_a_cooldown_saved_by_an_earlier_scan()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        var provider = new FakeProvider();
        var calls = 0;
        provider.SearchHandler = _ => ++calls == 1
            ? new CrawlerSearchResponse(
                "search-failed",
                new Dictionary<string, int>(),
                [],
                new Dictionary<string, string> { ["linkedin"] = "response status code 429 (blocked: use a proxy)" },
                [])
            : new CrawlerSearchResponse(
                "search-ok",
                new Dictionary<string, int> { ["linkedin"] = 1 },
                [new CrawlerJob { Id = "li-1", Site = "linkedin", Title = "C# Developer", Company = "ACME", Location = "Berlin, Germany" }],
                [],
                []);
        var options = new CrawlerOptions {  RateLimitCooldownMinutes = 15, RateLimitRetryCount = 0 };

        await CreateService(provider, options).ExecuteRunAsync(workspaceId, runId);

        // A fresh service instance (like the app after a restart) still knows about the cooldown,
        // and the board is not dropped for the whole scan: its first batch waits the countdown out
        // (the desk can cut it short with Retry now or Skip it), so the scan never comes back empty
        // just because the previous run ended on a 429.
        var service = CreateService(provider, options);
        var started = await service.StartScanAsync(workspaceId, "manual");
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            service.RetryNow(workspaceId);
            await using var check = await Factory().CreateDbContextAsync();
            var current = check.ScanRuns.AsNoTracking().FirstOrDefault(r => r.Id == started.Id);
            if (current is not null && current.Status != "running") break;
            await Task.Delay(25);
        }

        Assert.Equal(2, calls);
        await using var db = await Factory().CreateDbContextAsync();
        var second = await db.ScanRuns.FindAsync(started.Id);
        Assert.Equal("completed", second!.Status);
        Assert.Contains("BoardCooldowns", db.AppSettings.Select(setting => setting.Key).ToList());
        Assert.Equal(1, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId));
    }

    [Fact]
    public async Task ExecuteRun_waits_and_retries_a_board_that_rate_limited()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        var provider = new FakeProvider();
        var linkedinCalls = 0;
        provider.SearchHandler = request =>
        {
            if (request.SearchTerm != "C#") return new CrawlerSearchResponse($"search-{request.SearchTerm}", new(), [], [], []);
            linkedinCalls++;
            return linkedinCalls == 1
                ? new CrawlerSearchResponse(
                    "search-failed",
                    new Dictionary<string, int>(),
                    [],
                    new Dictionary<string, string> { ["linkedin"] = "response status code 429 (blocked: use a proxy)" },
                    [])
                : new CrawlerSearchResponse(
                    "search-ok",
                    new Dictionary<string, int> { ["linkedin"] = 1 },
                    [new CrawlerJob { Id = "li-1", Site = "linkedin", Title = "C# Developer", Company = "ACME", Location = "Berlin, Germany" }],
                    [],
                    []);
        };
        var options = new CrawlerOptions
        {
            RateLimitRetryCount = 2,
            RateLimitRetryDelaySeconds = 0,
            RateLimitCooldownMinutes = 15,
        };

        await CreateService(provider, options).ExecuteRunAsync(workspaceId, runId);

        Assert.Equal(2, linkedinCalls);
        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Equal("completed", run!.Status);
        // The retried batch ends up as a returned batch, never as a failure.
        Assert.Contains("\"severity\":\"success\"", run.IssuesJson);
        Assert.DoesNotContain("\"severity\":\"error\"", run.IssuesJson);
        var listing = Assert.Single(await db.Listings.Where(l => l.WorkspaceId == workspaceId).ToListAsync());
        Assert.Equal("li-1", listing.ExternalId);
    }

    [Fact]
    public async Task ExecuteRun_caps_the_desk_at_the_results_limit_across_all_keywords()
    {
        // Keywords are alternatives, so two of them can carry the feed past what was asked for.
        // The desk keeps exactly the number from the settings and the report says how many were
        // not kept.
        var (workspaceId, runId) = await SeedWorkspaceAsync(terms: ["C#", ".NET"], resultsPerTerm: 5, maxDetails: 0);
        var provider = new FakeProvider();
        static CrawlerJob Job(string id, string title) => new()
        {
            Id = id,
            Site = "linkedin",
            Title = title,
            Company = "ACME",
            Location = "Berlin, Germany",
            JobUrl = $"https://www.linkedin.com/jobs/view/{id}",
        };
        provider.SearchResults["C#"] = new CrawlerSearchResponse(
            "search-cs",
            new Dictionary<string, int> { ["linkedin"] = 4 },
            [Job("li-1", "C# Developer 1"), Job("li-2", "C# Developer 2"), Job("li-3", "C# Developer 3"), Job("li-4", "C# Developer 4")],
            [],
            []);
        provider.SearchResults[".NET"] = new CrawlerSearchResponse(
            "search-net",
            new Dictionary<string, int> { ["linkedin"] = 4 },
            [Job("li-5", ".NET Developer 5"), Job("li-6", ".NET Developer 6"), Job("li-7", ".NET Developer 7"), Job("li-8", ".NET Developer 8")],
            [],
            []);

        await CreateService(provider).ExecuteRunAsync(workspaceId, runId);

        await using var db = await Factory().CreateDbContextAsync();
        var count = await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId);
        Assert.Equal(5, count);
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Equal(8, run!.FoundCount);
        Assert.Equal(5, run.NewCount);
        Assert.Equal(3, run.DroppedCount);
        Assert.Contains("reached the limit of 5 results", run.IssuesJson);
    }

    [Fact]
    public async Task ExecuteRun_trims_the_desk_only_after_merging_duplicates()
    {
        // Duplicates are folded first, so the result limit counts distinct roles: trimming before
        // the merge left the desk two listings short of the configured cap.
        var (workspaceId, runId) = await SeedWorkspaceAsync(terms: ["C#", ".NET"], resultsPerTerm: 5, maxDetails: 0);
        var provider = new FakeProvider();
        static CrawlerJob Job(string id, string title) => new()
        {
            Id = id,
            Site = "linkedin",
            Title = title,
            Company = "ACME",
            Location = "Berlin, Germany",
            JobUrl = $"https://www.linkedin.com/jobs/view/{id}",
        };
        provider.SearchResults["C#"] = new CrawlerSearchResponse(
            "search-cs",
            new Dictionary<string, int> { ["linkedin"] = 4 },
            [Job("li-1", "C# Developer 1"), Job("li-2", "C# Developer 2"), Job("li-3", "C# Developer 3"), Job("li-4", "C# Developer 4")],
            [],
            []);
        provider.SearchResults[".NET"] = new CrawlerSearchResponse(
            "search-net",
            new Dictionary<string, int> { ["linkedin"] = 4 },
            [
                Job("li-5", ".NET Developer 5"),
                Job("li-6", ".NET Developer 6"),
                Job("li-7", ".NET Developer 7"),
                // Same company, same role as li-1: folded into it by the dedupe pass.
                Job("li-8", "C# Developer 1"),
            ],
            [],
            []);

        await CreateService(provider).ExecuteRunAsync(workspaceId, runId);

        await using var db = await Factory().CreateDbContextAsync();
        var count = await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId);
        Assert.Equal(5, count);
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Equal(8, run!.FoundCount);
        Assert.Equal(5, run.NewCount);
        Assert.Equal(1, run.MergedCount);
        Assert.Equal(2, run.DroppedCount);
        Assert.Contains("reached the limit of 5 results", run.IssuesJson);
        Assert.Contains("merged into the best match", run.IssuesJson);
    }

    [Fact]
    public async Task ExecuteRun_saves_scores_and_fetches_details()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        var provider = new FakeProvider();
        provider.SearchResults["C#"] = new CrawlerSearchResponse(
            "search-1",
            new Dictionary<string, int> { ["linkedin"] = 2 },
            [
                new CrawlerJob
                {
                    Id = "li-1",
                    Site = "linkedin",
                    Title = "C# .NET Developer",
                    Company = "ACME",
                    Location = "Berlin, Germany",
                    JobUrl = "https://www.linkedin.com/jobs/view/1",
                    DatePosted = new DateOnly(2026, 12, 21),
                },
                new CrawlerJob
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
    public async Task ExecuteRun_replaces_old_listings_with_the_new_scan()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        var provider = new FakeProvider();
        provider.SearchResults["C#"] = new CrawlerSearchResponse(
            "search-1",
            new Dictionary<string, int> { ["linkedin"] = 2 },
            [
                new CrawlerJob { Id = "li-1", Site = "linkedin", Title = "C# Developer", Company = "ACME", Location = "Berlin, Germany" },
                new CrawlerJob { Id = "li-gone", Site = "linkedin", Title = "PHP Developer", Company = "Old Corp", Location = "Berlin, Germany" },
            ],
            [],
            []);

        await CreateService(provider).ExecuteRunAsync(workspaceId, runId);
        await using (var first = await Factory().CreateDbContextAsync())
        {
            Assert.Equal(2, await first.Listings.CountAsync(l => l.WorkspaceId == workspaceId));
        }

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
        provider.SearchResults["C#"] = new CrawlerSearchResponse(
            "search-2",
            new Dictionary<string, int> { ["linkedin"] = 1 },
            [new CrawlerJob { Id = "li-1", Site = "linkedin", Title = "C# Developer (updated)", Company = "ACME", Location = "Berlin, Germany" }],
            [],
            []);
        await CreateService(provider).ExecuteRunAsync(workspaceId, secondRunId);

        await using var check = await Factory().CreateDbContextAsync();
        var listings = await check.Listings.Where(l => l.WorkspaceId == workspaceId).ToListAsync();
        var listing = Assert.Single(listings);
        Assert.Equal("li-1", listing.ExternalId);
        Assert.Equal("C# Developer (updated)", listing.Title);
        var second = await check.ScanRuns.FindAsync(secondRunId);
        Assert.Equal(1, second!.FoundCount);
        Assert.Equal(1, second.NewCount);
        // The feed replacement is silent: the desk only reports batch outcomes, no clean-feed note.
        Assert.DoesNotContain("removed", second.IssuesJson);
    }

    [Fact]
    public async Task ExecuteRun_reports_partial_status_when_a_board_fails()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync(boards: ["linkedin", "indeed"]);
        var provider = new FakeProvider
        {
            SearchHandler = request => request.Sites.Contains("indeed")
                ? new CrawlerSearchResponse(
                    "search-indeed",
                    new Dictionary<string, int>(),
                    [],
                    new Dictionary<string, string> { ["indeed"] = "429 rate limited" },
                    [])
                : new CrawlerSearchResponse(
                    "search-linkedin",
                    new Dictionary<string, int> { ["linkedin"] = 1 },
                    [new CrawlerJob { Id = "li-1", Site = "linkedin", Title = "C# Developer", Company = "ACME", Location = "Berlin, Germany" }],
                    [],
                    []),
        };

        await CreateService(provider).ExecuteRunAsync(workspaceId, runId);

        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Equal("partial", run!.Status);
        Assert.Contains("HTTP 429", run.IssuesJson);
        // Every board is asked on its own call, so one board's failure never hides the other's result.
        Assert.Contains(provider.SearchRequests, request => request.Sites.SequenceEqual(["linkedin"]));
        Assert.Contains(provider.SearchRequests, request => request.Sites.SequenceEqual(["indeed"]));
    }

    [Fact]
    public async Task ExecuteRun_resumes_a_failed_board_task_and_keeps_every_job()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        var options = new CrawlerOptions { RateLimitRetryCount = 0, RateLimitCooldownMinutes = 0 };
        var failing = new FakeProvider
        {
            SearchHandler = _ => new CrawlerSearchResponse(
                "search-failed",
                new Dictionary<string, int>(),
                [],
                new Dictionary<string, string> { ["linkedin"] = "Unexpected board response" },
                []),
        };

        await CreateService(failing, options).ExecuteRunAsync(workspaceId, runId);

        var resumeRunId = Guid.NewGuid();
        await using (var db = Factory().CreateDbContext())
        {
            var failedTask = await db.ScanTasks.SingleAsync(t => t.RunId == runId);
            Assert.Equal("failed", failedTask.Status);
            Assert.Equal(1, failedTask.Attempts);
            Assert.Equal("Unexpected board response", failedTask.LastError);

            db.ScanRuns.Add(new ScanRun
            {
                Id = resumeRunId,
                WorkspaceId = workspaceId,
                Trigger = "resume",
                Status = "running",
                Stage = "starting",
                StartedAt = _time.GetUtcNow(),
            });
            await db.SaveChangesAsync();
        }

        var recovered = new FakeProvider
        {
            SearchHandler = request => new CrawlerSearchResponse(
                $"search-{request.SearchTerm}",
                new Dictionary<string, int> { ["linkedin"] = 1 },
                [new CrawlerJob { Id = "li-1", Site = "linkedin", Title = "C# Developer", Company = "ACME", Location = "Berlin, Germany" }],
                [],
                []),
        };

        await CreateService(recovered, options).ExecuteRunAsync(workspaceId, resumeRunId, default, runId);

        await using var check = await Factory().CreateDbContextAsync();
        var resumed = await check.ScanRuns.FindAsync(resumeRunId);
        Assert.Equal("completed", resumed!.Status);
        Assert.Equal(1, resumed.FoundCount);
        Assert.Single(recovered.SearchRequests);
        Assert.Equal("done", (await check.ScanTasks.SingleAsync(t => t.RunId == resumeRunId)).Status);
        // The failed row of the first run stays as history.
        Assert.Equal("failed", (await check.ScanTasks.SingleAsync(t => t.RunId == runId)).Status);
        Assert.Equal(1, await check.Listings.CountAsync(l => l.WorkspaceId == workspaceId && l.Source == "linkedin"));
    }

    [Fact]
    public async Task Failed_search_stays_in_the_queue_after_three_automatic_tries()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        await using (var db = Factory().CreateDbContext())
        {
            db.ScanTasks.Add(new ScanTask
            {
                Id = Guid.NewGuid(),
                RunId = runId,
                WorkspaceId = workspaceId,
                Term = "C#",
                Board = "linkedin",
                Status = "failed",
                Attempts = ScanService.MaxSearchTries,
                LastError = "HTTP 429",
                UpdatedAt = _time.GetUtcNow(),
            });
            await db.SaveChangesAsync();
        }

        await CreateService(new FakeProvider()).ResumeDueSearchesAsync();

        await using var check = Factory().CreateDbContext();
        var task = await check.ScanTasks.SingleAsync(t => t.RunId == runId);
        Assert.Equal("failed", task.Status);
        Assert.Equal("HTTP 429", task.LastError);
        Assert.Single(ScanService.LatestFailed(await check.ScanTasks.ToListAsync()));
    }

    [Fact]
    public async Task Recover_interrupted_run_puts_its_open_searches_in_the_queue()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        await using (var db = Factory().CreateDbContext())
        {
            db.ScanTasks.Add(new ScanTask
            {
                Id = Guid.NewGuid(),
                RunId = runId,
                WorkspaceId = workspaceId,
                Term = "C#",
                Board = "linkedin",
                Status = "pending",
                UpdatedAt = _time.GetUtcNow(),
            });
            await db.SaveChangesAsync();
        }

        await CreateService(new FakeProvider()).RecoverInterruptedAsync();

        await using var check = Factory().CreateDbContext();
        var task = await check.ScanTasks.SingleAsync(t => t.RunId == runId);
        Assert.Equal("pending", task.Status);
        Assert.Equal(0, task.Attempts);
        Assert.Equal("interrupted", (await check.ScanRuns.FindAsync(runId))!.Stage);
    }

    [Fact]
    public async Task Restart_keeps_unfinished_searches_resumable_without_using_up_tries()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        await using (var db = Factory().CreateDbContext())
        {
            db.ScanTasks.Add(new ScanTask
            {
                Id = Guid.NewGuid(), RunId = runId, WorkspaceId = workspaceId, Term = "C#", Board = "linkedin",
                Status = "pending", NextOffset = 40, Attempts = 2, UpdatedAt = _time.GetUtcNow(),
            });
            await db.SaveChangesAsync();
        }

        // Three app restarts in a row must not exhaust the queue's tries.
        for (var restart = 0; restart < 3; restart++)
            await CreateService(new FakeProvider()).RecoverInterruptedAsync();

        await using var check = Factory().CreateDbContext();
        var task = await check.ScanTasks.SingleAsync(t => t.RunId == runId);
        Assert.Equal("pending", task.Status);
        Assert.Equal(40, task.NextOffset);
        Assert.Equal(2, task.Attempts);
    }

    [Fact]
    public async Task Interrupted_run_with_pending_searches_resumes_without_a_click()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        await using (var db = Factory().CreateDbContext())
        {
            var run = await db.ScanRuns.FindAsync(runId);
            run!.Stage = "interrupted";
            run.Status = "failed";
            db.ScanTasks.Add(new ScanTask
            {
                Id = Guid.NewGuid(), RunId = runId, WorkspaceId = workspaceId, Term = "C#", Board = "linkedin",
                Status = "pending", NextOffset = 20, UpdatedAt = _time.GetUtcNow(),
            });
            await db.SaveChangesAsync();
        }

        await CreateService(new FakeProvider()).ResumeDueSearchesAsync();

        await using var check = Factory().CreateDbContext();
        Assert.Contains(await check.ScanRuns.ToListAsync(), r => r.Trigger == "resume" && r.WorkspaceId == workspaceId);
    }

    [Fact]
    public async Task Manual_retry_resets_the_tries_of_failed_searches_and_auto_resume_keeps_them()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        await using (var db = Factory().CreateDbContext())
        {
            db.ScanTasks.Add(new ScanTask
            {
                Id = Guid.NewGuid(), RunId = runId, WorkspaceId = workspaceId, Term = "C#", Board = "indeed",
                Status = "failed", Attempts = ScanService.MaxSearchTries, LastError = "429", UpdatedAt = _time.GetUtcNow(),
            });
            await db.SaveChangesAsync();
        }

        await CreateService(new FakeProvider()).ResumeScanAsync(runId);
        await using (var check = Factory().CreateDbContext())
        {
            Assert.Equal(ScanService.MaxSearchTries, (await check.ScanTasks.FirstAsync(t => t.RunId == runId)).Attempts);
        }

        await CreateService(new FakeProvider()).ResumeScanAsync(runId, resetTries: true);
        await using var after = Factory().CreateDbContext();
        Assert.Equal(0, (await after.ScanTasks.FirstAsync(t => t.RunId == runId)).Attempts);
    }

    [Fact]
    public async Task Fresh_rescan_drops_the_previous_search_tracks_of_the_workspace()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        var oldRunId = Guid.NewGuid();
        await using (var db = Factory().CreateDbContext())
        {
            db.ScanRuns.Add(new ScanRun
            {
                Id = oldRunId, WorkspaceId = workspaceId, Trigger = "manual", Status = "failed",
                Stage = "interrupted", StartedAt = _time.GetUtcNow(),
            });
            db.ScanTasks.Add(new ScanTask
            {
                Id = Guid.NewGuid(), RunId = oldRunId, WorkspaceId = workspaceId, Term = "Old term", Board = "linkedin",
                Status = "failed", Attempts = 1, LastError = "old", UpdatedAt = _time.GetUtcNow(),
            });
            await db.SaveChangesAsync();
        }
        var provider = new FakeProvider
        {
            SearchHandler = _ => new CrawlerSearchResponse("ok", new Dictionary<string, int>(), [], [], []),
        };

        await CreateService(provider).ExecuteRunAsync(workspaceId, runId);

        await using var check = Factory().CreateDbContext();
        Assert.False(await check.ScanTasks.AnyAsync(t => t.RunId == oldRunId));
        Assert.False(await check.ScanTasks.AnyAsync(t => t.Term == "Old term"));
    }

    [Fact]
    public async Task ExecuteRun_does_not_wait_on_a_board_without_a_rate_limit()
    {
        // Indeed has no rate limit: its failure is reported at once instead of burning the retry
        // pauses (30 s + 60 s) the LinkedIn strategy sleeps through.
        var (workspaceId, runId) = await SeedWorkspaceAsync(boards: ["indeed"], jobsPerBatch: 50);
        var provider = new FakeProvider
        {
            SearchHandler = _ => new CrawlerSearchResponse(
                "search-indeed",
                new Dictionary<string, int>(),
                [],
                new Dictionary<string, string> { ["indeed"] = "response status code 429 (blocked: use a proxy)" },
                []),
        };
        // One batch covers the whole term, so the run is a single board call.
        var options = new CrawlerOptions { RateLimitRetryCount = 2, RateLimitRetryDelaySeconds = 30 };

        await CreateService(provider, options).ExecuteRunAsync(workspaceId, runId);

        Assert.Single(provider.SearchRequests);
        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Equal("failed", run!.Status);
        Assert.Contains("HTTP 429", run.IssuesJson);
        Assert.DoesNotContain("slow down", run.IssuesJson);
        // No retry countdown and no cooldown row: Indeed has no rate limit to wait out.
        Assert.Contains("\"retrySeconds\":null", run.IssuesJson);
        Assert.DoesNotContain("BoardCooldowns", db.AppSettings.Select(setting => setting.Key).ToList());
    }

    [Fact]
    public async Task ExecuteRun_keeps_a_rate_limited_batch_queued_until_it_succeeds()
    {
        // A batch the board refused is not lost: the board rests for its cooldown, the batch keeps
        // its offset and the same batch is asked again until it comes back.
        var (workspaceId, _) = await SeedWorkspaceAsync(resultsPerTerm: 5, maxDetails: 0);
        var calls = 0;
        var provider = new FakeProvider
        {
            SearchHandler = _ => ++calls <= 2
                ? new CrawlerSearchResponse(
                    "search-failed",
                    new Dictionary<string, int>(),
                    [],
                    new Dictionary<string, string> { ["linkedin"] = "response status code 429 (blocked: use a proxy)" },
                    [])
                : new CrawlerSearchResponse(
                    "search-ok",
                    new Dictionary<string, int> { ["linkedin"] = 1 },
                    [new CrawlerJob { Id = "li-1", Site = "linkedin", Title = "C# Developer", Company = "ACME", Location = "Berlin, Germany" }],
                    [],
                    []),
        };
        var options = new CrawlerOptions
        {
            RateLimitRetryCount = 1,
            RateLimitRetryDelaySeconds = 0,
            RateLimitCooldownMinutes = 5,
            LinkedInPageDelayMilliseconds = 0,
            SearchBudgetMinutes = 0,
        };
        var service = CreateService(provider, options);
        var started = await service.StartScanAsync(workspaceId, "manual");

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            // Cut every wait short: the fake clock does not move, so the cooldown would sleep minutes.
            service.RetryNow(workspaceId);
            await using var check = await Factory().CreateDbContextAsync();
            var current = await check.ScanRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == started.Id);
            if (current is not null && current.Status != "running") break;
            await Task.Delay(25);
        }

        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(started.Id);
        Assert.NotEqual("running", run!.Status);
        Assert.NotEqual("failed", run.Status);
        // The refused batch stayed queued (no board drop) and came back with its listing.
        Assert.DoesNotContain("leaving it alone", run.IssuesJson);
        Assert.Equal(1, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId));
        Assert.True(calls >= 3);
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
        provider.SearchResults["C#"] = new CrawlerSearchResponse(
            "search-1",
            new Dictionary<string, int> { ["linkedin"] = 4 },
            Enumerable.Range(1, 4).Select(n => LinkedInJob(n)).ToList(),
            [],
            []);
        var pages = new FakeLinkedInPages(Enumerable.Range(1, 4).ToDictionary(
            n => (1000000 + n).ToString(),
            n => new LinkedInPageData($"Page description {n}", $"https://media.licdn.com/company-logo-{n}.png", null, null, null, null)));
        var options = new CrawlerOptions {  LinkedInPageDelayMilliseconds = 0, LinkedInPageBudgetSeconds = 0 };

        await CreateService(provider, options, pages).ExecuteRunAsync(workspaceId, runId);

        // The allowance is 2 pages, so the first two listings got theirs read.
        Assert.Equal(2, pages.Requested.Count);
        Assert.Equal(2, pages.Requested.Distinct().Count());
        await using var db = await Factory().CreateDbContextAsync();
        Assert.Equal(2, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId && l.CompanyLogo != null && l.CompanyLogo != ""));
        Assert.Equal(2, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId && l.Description != null && l.Description != ""));
    }

    [Fact]
    public async Task ExecuteRun_completes_and_scores_each_batch_as_it_arrives()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync(maxDetails: 25, resultsPerTerm: 50, jobsPerBatch: 25);
        var provider = new FakeProvider
        {
            SearchHandler = request =>
            {
                var jobs = Enumerable.Range(request.Offset + 1, request.ResultsWanted)
                    .Select(LinkedInJob)
                    .ToList();
                return new CrawlerSearchResponse(
                    $"search-{request.Offset}",
                    new Dictionary<string, int> { ["linkedin"] = jobs.Count },
                    jobs,
                    [],
                    []);
            },
        };
        var pages = new FakeLinkedInPages(new Dictionary<string, LinkedInPageData>
        {
            ["1000001"] = new LinkedInPageData("Page description 1", "https://media.licdn.com/company-logo-1.png", null, null, null, null),
            ["1000026"] = new LinkedInPageData("Page description 26", "https://media.licdn.com/company-logo-26.png", null, null, null, null),
        });
        var options = new CrawlerOptions
        {
            LinkedInPageDelayMilliseconds = 0,
            LinkedInPageBudgetSeconds = 0,
            RateLimitRetryCount = 0,
            SearchBudgetMinutes = 0,
        };

        await CreateService(provider, options, pages).ExecuteRunAsync(workspaceId, runId);

        // Both LinkedIn batches of 25 jobs were asked, and each batch read its own 25 job pages:
        // the page allowance starts over per batch instead of running out after the first one.
        Assert.Equal([0, 25], provider.SearchRequests.Select(request => request.Offset).ToList());
        Assert.Equal(50, pages.Requested.Count);
        Assert.Contains("1000001", pages.Requested);
        Assert.Contains("1000026", pages.Requested);
        await using var db = await Factory().CreateDbContextAsync();
        var listings = await db.Listings.Where(l => l.WorkspaceId == workspaceId).ToListAsync();
        Assert.Equal(50, listings.Count);
        // Every listing of every batch was scored as soon as its batch arrived.
        Assert.All(listings, listing => Assert.NotEqual("[]", listing.ScoreJson));
        var first = listings.Single(l => l.ExternalId == "li-1000001");
        Assert.Equal("Page description 1", first.Description);
        Assert.Equal("https://media.licdn.com/company-logo-1.png", first.CompanyLogo);
        var last = listings.Single(l => l.ExternalId == "li-1000026");
        Assert.Equal("Page description 26", last.Description);
    }

    [Fact]
    public async Task Polish_pauses_through_a_rate_limit_and_reads_the_listing_page_anyway()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync(maxDetails: 10);
        await using (var seed = await Factory().CreateDbContextAsync())
        {
            seed.Listings.Add(new Listing
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspaceId,
                Source = "linkedin",
                ExternalId = "li-1000002",
                Title = "C# .NET Developer",
                Company = "ACME",
                JobUrl = "https://www.linkedin.com/jobs/view/1000002",
                Status = "new",
                ScoreJson = "[]",
                FirstSeenAt = _time.GetUtcNow(),
                LastSeenAt = _time.GetUtcNow(),
                FirstRunId = runId,
            });
            await seed.SaveChangesAsync();
        }
        var pages = new FakeLinkedInPages(new Dictionary<string, LinkedInPageData>
            {
                ["1000002"] = new LinkedInPageData(
                    "Full description from the LinkedIn page.", "https://media.licdn.com/company-logo-2.png", null, null, null, null),
            })
        {
            // The board blocks the first read: the background polish waits it out and asks again
            // instead of dropping the listing.
            RateLimitedCalls = 1,
        };
        var options = new CrawlerOptions
        {
            LinkedInPageDelayMilliseconds = 0,
            LinkedInPageBudgetSeconds = 0,
            RateLimitCooldownMinutes = 0,
            DescriptionPageRequestsPerRun = 0,
        };

        await CreateService(new FakeProvider(), options, pages).PolishWorkspaceAsync(workspaceId);

        await using var db = await Factory().CreateDbContextAsync();
        var listing = await db.Listings.SingleAsync(l => l.WorkspaceId == workspaceId);
        Assert.Equal(["1000002", "1000002"], pages.Requested);
        Assert.Equal("Full description from the LinkedIn page.", listing.Description);
        Assert.Equal("https://media.licdn.com/company-logo-2.png", listing.CompanyLogo);
        Assert.NotEqual("[]", listing.ScoreJson);
    }

    [Fact]
    public async Task RecoverInterrupted_finishes_the_listings_a_stopped_scan_left_behind()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync(maxDetails: 10);
        await using (var seed = await Factory().CreateDbContextAsync())
        {
            seed.Listings.Add(new Listing
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspaceId,
                Source = "linkedin",
                ExternalId = "li-1000001",
                Title = "C# .NET Developer",
                Company = "ACME",
                JobUrl = "https://www.linkedin.com/jobs/view/1000001",
                Status = "new",
                ScoreJson = "[]",
                FirstSeenAt = _time.GetUtcNow(),
                LastSeenAt = _time.GetUtcNow(),
                FirstRunId = runId,
            });
            await seed.SaveChangesAsync();
        }
        var pages = new FakeLinkedInPages(new Dictionary<string, LinkedInPageData>
        {
            ["1000001"] = new LinkedInPageData(
                "Full description from the LinkedIn page.", "https://media.licdn.com/company-logo-1.png", null, null, null, null),
        });
        var options = new CrawlerOptions
        {
            LinkedInPageDelayMilliseconds = 0,
            LinkedInPageBudgetSeconds = 0,
            DescriptionPageRequestsPerRun = 0,
        };

        await CreateService(new FakeProvider(), options, pages).RecoverInterruptedAsync();

        Listing? listing = null;
        for (var attempt = 0; attempt < 200; attempt++)
        {
            await using var poll = await Factory().CreateDbContextAsync();
            listing = await poll.Listings.SingleAsync(l => l.WorkspaceId == workspaceId);
            if (listing.ScoreJson != "[]" && !string.IsNullOrWhiteSpace(listing.Description)) break;
            await Task.Delay(50);
        }
        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Equal("failed", run!.Status);
        Assert.Equal("interrupted", run.Stage);
        Assert.Contains("1000001", pages.Requested);
        Assert.Equal("Full description from the LinkedIn page.", listing!.Description);
        Assert.Equal("https://media.licdn.com/company-logo-1.png", listing.CompanyLogo);
        Assert.NotEqual("[]", listing.ScoreJson);
        Assert.True(listing.Score > 0);
    }

    [Fact]
    public async Task ExecuteRun_reads_linkedin_job_pages_for_logos_and_descriptions()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync(maxDetails: 10);
        var provider = new FakeProvider();
        provider.SearchResults["C#"] = new CrawlerSearchResponse(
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
        var options = new CrawlerOptions {  LinkedInPageDelayMilliseconds = 0, LinkedInPageBudgetSeconds = 0 };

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
        provider.SearchResults["C#"] = new CrawlerSearchResponse(
            "search-1",
            new Dictionary<string, int> { ["linkedin"] = 6 },
            Enumerable.Range(1, 6).Select(LinkedInJob).ToList(),
            [],
            []);
        var pages = new FakeLinkedInPages([], LinkedInPageStatus.RateLimited);
        var options = new CrawlerOptions
        {
            LinkedInPageDelayMilliseconds = 0,
            LinkedInPageBudgetSeconds = 0,
            RateLimitRetryCount = 0,
        };

        await CreateService(provider, options, pages).ExecuteRunAsync(workspaceId, runId);

        // One refusal ends the live step (the pacer's pause for it is 30 s or more) and the batch
        // goes on instead of losing the listings found: the rest is left for the background polish,
        // and the next batch does not start a read while the refusal is still in force.
        Assert.Single(pages.Requested);
        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Equal("completed", run!.Status);
        Assert.Contains("LinkedIn answered HTTP 429", run.IssuesJson);
        Assert.Equal(6, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId));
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
                return new CrawlerSearchResponse(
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
        // The listings already found are kept and carry their match score: a stopped scan never
        // leaves raw previews behind.
        var listings = await db.Listings.Where(l => l.WorkspaceId == workspaceId).ToListAsync();
        Assert.Equal(25, listings.Count);
        Assert.All(listings, listing => Assert.NotEqual("[]", listing.ScoreJson));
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
        var (workspaceId, runId) = await SeedWorkspaceAsync(maxDetails: 2, resultsPerTerm: 50, jobsPerBatch: 100);
        var provider = new FakeProvider
        {
            SearchHandler = request =>
            {
                var jobs = Enumerable.Range(request.Offset + 1, request.ResultsWanted)
                    .Select(n => new CrawlerJob
                    {
                        Id = $"li-{n}",
                        Site = "linkedin",
                        Title = $"C# Developer {n}",
                        Company = $"ACME {n}",
                        Location = "Berlin, Germany",
                    })
                    .ToList();
                return new CrawlerSearchResponse(
                    $"search-{request.Offset}",
                    new Dictionary<string, int> { ["linkedin"] = jobs.Count },
                    jobs,
                    [],
                    []);
            },
        };
        provider.Details["li-1"] = "Description 1";
        provider.Details["li-2"] = "Description 2";

        // Without proxies LinkedIn stops at one small batch, so the paging path is exercised with
        // a bigger batch limit.
        var options = new CrawlerOptions { SearchBudgetMinutes = 0 };
        await CreateService(provider, options).ExecuteRunAsync(workspaceId, runId);

        var csharpRequests = provider.SearchRequests.Where(request => request.SearchTerm == "C#").ToList();
        // One call asks for the term's whole LinkedIn batch (up to the proxy-free cap); the crawler
        // pages the board itself and the provider reads the collected records back.
        Assert.Equal([0], csharpRequests.Select(request => request.Offset).ToList());
        Assert.Equal(50, csharpRequests[0].ResultsWanted);
        // Full records are read from the cached search, five job ids per call.
        Assert.Equal(["search-0"], provider.DetailCalls.Select(call => call.SearchId).Distinct().ToList());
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
    public async Task ExecuteRun_asks_a_term_once_per_board_even_when_the_batch_repeats_listings()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync(resultsPerTerm: 200, jobsPerBatch: 200);
        CrawlerJob Job(int n) => new()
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
                    return new CrawlerSearchResponse($"search-{request.SearchTerm}", new(), [], [], []);
                // Overlapping terms and drifting board pages repeat the same postings.
                var jobs = Enumerable.Range(1, 25).Select(Job).ToList();
                return new CrawlerSearchResponse(
                    "search-csharp",
                    new Dictionary<string, int> { ["linkedin"] = jobs.Count },
                    jobs,
                    [],
                    []);
            },
        };

        await CreateService(provider, new CrawlerOptions { SearchBudgetMinutes = 0 })
            .ExecuteRunAsync(workspaceId, runId);

        // A batch that comes back short ends that term on the board instead of paging forever.
        Assert.Single(provider.SearchRequests, request => request.SearchTerm == "C#");
        await using var db = await Factory().CreateDbContextAsync();
        Assert.Equal(25, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId));
    }

    [Fact]
    public async Task ExecuteRun_pages_indeed_in_small_batches_without_detail_calls()
    {
        // Indeed is crawled like LinkedIn now: a 40-job term is two 20-job batches, each saved
        // right away, and complete records need no get_job_details round trips.
        var (workspaceId, runId) = await SeedWorkspaceAsync(resultsPerTerm: 40, boards: ["indeed"], jobsPerBatch: 20);
        var provider = new FakeProvider
        {
            SearchHandler = request =>
            {
                if (request.SearchTerm != "C#")
                    return new CrawlerSearchResponse($"search-{request.SearchTerm}", new(), [], [], []);
                var jobs = Enumerable.Range(request.Offset + 1, request.ResultsWanted)
                    .Select(n => new CrawlerJob
                    {
                        Id = $"ind-{n}",
                        Site = "indeed",
                        Title = $"C# Developer {n}",
                        Company = $"ACME {n}",
                        Location = "Berlin, Germany",
                        Description = "C# and .NET every day.",
                    }).ToList();
                return new CrawlerSearchResponse(
                    $"search-{request.Offset}",
                    new Dictionary<string, int> { ["indeed"] = jobs.Count },
                    jobs,
                    [],
                    []) { Complete = true };
            },
        };

        await CreateService(provider)
            .ExecuteRunAsync(workspaceId, runId);

        var requests = provider.SearchRequests.Where(r => r.SearchTerm == "C#").ToList();
        Assert.Equal(2, requests.Count);
        Assert.Equal([20, 20], requests.Select(r => r.ResultsWanted));
        Assert.Equal([0, 20], requests.Select(r => r.Offset));
        Assert.Empty(provider.DetailCalls);
        await using var db = await Factory().CreateDbContextAsync();
        Assert.Equal(40, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId));
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Contains("40 jobs returned in 2 batches", run!.IssuesJson);
    }

    [Fact]
    public async Task ExecuteRun_pages_xing_in_small_batches_and_retries_a_429()
    {
        // Xing follows the LinkedIn batch rules: two 20-job batches for a 40-job term, and a
        // 429 is waited out and the same batch asked again.
        var (workspaceId, runId) = await SeedWorkspaceAsync(resultsPerTerm: 40, boards: ["xing"], jobsPerBatch: 20);
        var xingCalls = 0;
        var provider = new FakeProvider
        {
            SearchHandler = request =>
            {
                if (request.SearchTerm != "C#")
                    return new CrawlerSearchResponse($"search-{request.SearchTerm}", new(), [], [], []);
                xingCalls++;
                if (xingCalls == 1)
                    return new CrawlerSearchResponse(
                        "search-429",
                        new(),
                        [],
                        new Dictionary<string, string> { ["xing"] = "response status code 429 (blocked: use a proxy)" },
                        []);
                var jobs = Enumerable.Range(request.Offset + 1, request.ResultsWanted)
                    .Select(n => new CrawlerJob
                    {
                        Id = $"xing-{n}",
                        Site = "xing",
                        Title = $"C# Developer {n}",
                        Company = $"ACME {n}",
                        Location = "Berlin, Germany",
                    }).ToList();
                return new CrawlerSearchResponse(
                    $"search-{request.Offset}",
                    new Dictionary<string, int> { ["xing"] = jobs.Count },
                    jobs,
                    [],
                    []) { Complete = true };
            },
        };
        var options = new CrawlerOptions
        {
            RateLimitRetryDelaySeconds = 0,
            RateLimitCooldownMinutes = 0,
        };

        await CreateService(provider, options).ExecuteRunAsync(workspaceId, runId);

        var requests = provider.SearchRequests.Where(r => r.SearchTerm == "C#").ToList();
        Assert.Equal(3, requests.Count);
        Assert.Equal([20, 20, 20], requests.Select(r => r.ResultsWanted));
        Assert.Equal([0, 0, 20], requests.Select(r => r.Offset));
        await using var db = await Factory().CreateDbContextAsync();
        Assert.Equal(40, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId));
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Contains("40 jobs returned in 2 batches", run!.IssuesJson);
    }

    [Fact]
    public async Task ExecuteRun_asks_one_batch_of_a_term_at_a_time()
    {
        // No board gets two search calls at once: an 80-result term in 20-job batches asks the
        // four batches one after another, so a board's per-address quota is never burned twice as
        // fast.
        var (workspaceId, runId) = await SeedWorkspaceAsync(resultsPerTerm: 80, boards: ["indeed"], jobsPerBatch: 20);
        var active = 0;
        var maxActive = 0;
        var provider = new FakeProvider
        {
            AsyncSearchHandler = async (request, cancellationToken) =>
            {
                var running = Interlocked.Increment(ref active);
                InterlockedMax(ref maxActive, running);
                await Task.Delay(20, cancellationToken);
                Interlocked.Decrement(ref active);
                if (request.SearchTerm != "C#") return new CrawlerSearchResponse($"search-{request.SearchTerm}", new(), [], [], []);
                var jobs = Enumerable.Range(request.Offset + 1, request.ResultsWanted)
                    .Select(n => new CrawlerJob
                    {
                        Id = $"ind-{n}",
                        Site = "indeed",
                        Title = $"C# Developer {n}",
                        Company = $"ACME {n}",
                        Location = "Berlin, Germany",
                        Description = "C# and .NET every day.",
                    }).ToList();
                return new CrawlerSearchResponse(
                    $"search-{request.Offset}",
                    new Dictionary<string, int> { ["indeed"] = jobs.Count },
                    jobs,
                    [],
                    []) { Complete = true };
            },
        };

        await CreateService(provider, new CrawlerOptions { SearchBudgetMinutes = 0 })
            .ExecuteRunAsync(workspaceId, runId);

        Assert.Equal(1, maxActive);
        var requests = provider.SearchRequests.Where(r => r.SearchTerm == "C#").ToList();
        Assert.Equal([0, 20, 40, 60], requests.Select(r => r.Offset).OrderBy(offset => offset).ToList());
        await using var db = await Factory().CreateDbContextAsync();
        Assert.Equal(80, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId));
    }

    [Fact]
    public async Task ExecuteRun_keeps_rate_limited_boards_sequential()
    {
        // LinkedIn answers HTTP 429 per IP address: its batches wait for each other when no
        // proxies give each batch its own exit address.
        var (workspaceId, runId) = await SeedWorkspaceAsync(resultsPerTerm: 80, boards: ["linkedin"], jobsPerBatch: 20);
        var active = 0;
        var maxActive = 0;
        var provider = new FakeProvider
        {
            AsyncSearchHandler = async (request, cancellationToken) =>
            {
                var running = Interlocked.Increment(ref active);
                InterlockedMax(ref maxActive, running);
                await Task.Delay(30, cancellationToken);
                Interlocked.Decrement(ref active);
                if (request.SearchTerm != "C#") return new CrawlerSearchResponse($"search-{request.SearchTerm}", new(), [], [], []);
                var jobs = Enumerable.Range(request.Offset + 1, request.ResultsWanted)
                    .Select(n => new CrawlerJob
                    {
                        Id = $"li-{n}",
                        Site = "linkedin",
                        Title = $"C# Developer {n}",
                        Company = $"ACME {n}",
                        Location = "Berlin, Germany",
                        Description = "C# and .NET every day.",
                    }).ToList();
                return new CrawlerSearchResponse(
                    $"search-{request.Offset}",
                    new Dictionary<string, int> { ["linkedin"] = jobs.Count },
                    jobs,
                    [],
                    []) { Complete = true };
            },
        };

        await CreateService(provider, new CrawlerOptions { SearchBudgetMinutes = 0 })
            .ExecuteRunAsync(workspaceId, runId);

        Assert.Equal(1, maxActive);
        await using var db = await Factory().CreateDbContextAsync();
        Assert.Equal(80, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        while (true)
        {
            var current = Volatile.Read(ref target);
            if (current >= value || Interlocked.CompareExchange(ref target, value, current) == current) return;
        }
    }

    [Fact]
    public async Task ExecuteRun_reads_linkedin_pages_one_at_a_time()
    {
        // The listing pages of one batch are read one after the other through the pacer: the learned
        // gap sets the pace, parallel readers only poke the board into 429.
        var (workspaceId, runId) = await SeedWorkspaceAsync(maxDetails: 10);
        var provider = new FakeProvider();
        provider.SearchResults["C#"] = new CrawlerSearchResponse(
            "search-1",
            new Dictionary<string, int> { ["linkedin"] = 10 },
            Enumerable.Range(1, 10).Select(LinkedInJob).ToList(),
            [],
            []);
        var pages = new FakeLinkedInPages(Enumerable.Range(1, 10).ToDictionary(
                n => (1000000 + n).ToString(),
                n => new LinkedInPageData($"Page description {n}", $"https://media.licdn.com/company-logo-{n}.png", null, null, null, null)))
        {
            DelayMilliseconds = 20,
        };

        await CreateService(provider, new CrawlerOptions
        {
            LinkedInPageDelayMilliseconds = 0,
            LinkedInPageBudgetSeconds = 0,
            RateLimitRetryCount = 0,
        }, pages).ExecuteRunAsync(workspaceId, runId);

        Assert.Equal(1, pages.MaxActive);
        Assert.Equal(Enumerable.Range(1, 10).Select(n => (1000000 + n).ToString()).ToList(), pages.Requested);
        await using var db = await Factory().CreateDbContextAsync();
        Assert.Equal(10, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId));
    }

    [Fact]
    public async Task ExecuteRun_records_term_performance_stats()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        var provider = new FakeProvider();
        provider.SearchResults["C#"] = new CrawlerSearchResponse(
            "search-1",
            new Dictionary<string, int> { ["linkedin"] = 2 },
            [
                new CrawlerJob { Id = "li-1", Site = "linkedin", Title = "C# .NET Developer", Company = "ACME", Location = "Berlin, Germany" },
                new CrawlerJob { Id = "li-2", Site = "linkedin", Title = "PHP Developer", Company = "Beta", Location = "Berlin, Germany" },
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
    public async Task ExecuteRun_searches_only_the_typed_terms_and_adds_no_proven_ones()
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
        provider.SearchResults["C#"] = new CrawlerSearchResponse(
            "search-1",
            new Dictionary<string, int> { ["linkedin"] = 1 },
            [new CrawlerJob { Id = "li-1", Site = "linkedin", Title = "C# Developer", Company = "ACME", Location = "Berlin, Germany" }],
            [],
            []);

        await CreateService(provider).ExecuteRunAsync(workspaceId, runId);

        var searched = provider.SearchRequests.Select(request => request.SearchTerm).ToList();
        // Only the typed keyword is asked for: a proven term from an earlier scan is never added
        // to the plan, and a term that never matched is not asked for either.
        Assert.Equal(["C#"], searched);

        await using var check = await Factory().CreateDbContextAsync();
        var proven = await check.ScanTermStats.SingleAsync(row => row.WorkspaceId == workspaceId && row.TermKey == "ai engineer");
        Assert.Equal(2, proven.Runs);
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
                // Each board is asked on its own call: LinkedIn answers with one job, Indeed
                // times out once and is retried on the next term.
                if (request.SearchTerm == "C#")
                {
                    if (request.Sites.Contains("indeed"))
                    {
                        return new CrawlerSearchResponse(
                            "search-csharp-indeed",
                            new Dictionary<string, int>(),
                            [],
                            new Dictionary<string, string> { ["indeed"] = "read operation timed out" },
                            []);
                    }
                    Assert.Contains("linkedin", request.Sites);
                    return new CrawlerSearchResponse(
                        "search-csharp",
                        new Dictionary<string, int> { ["linkedin"] = 1 },
                        [new CrawlerJob { Id = "li-1", Site = "linkedin", Title = "C# Developer", Company = "ACME", Location = "Berlin, Germany" }],
                        [],
                        []);
                }
                if (request.SearchTerm == ".NET")
                {
                    // One transient board error must not drop Indeed for the rest of the scan.
                    if (request.Sites.Contains("indeed"))
                    {
                        return new CrawlerSearchResponse(
                            "search-dotnet",
                            new Dictionary<string, int> { ["indeed"] = 1 },
                            [new CrawlerJob { Id = "in-1", Site = "indeed", Title = ".NET Developer", Company = "Beta", Location = "Berlin, Germany" }],
                            new Dictionary<string, string>(),
                            new Dictionary<string, List<string>>());
                    }
                    return new CrawlerSearchResponse(
                        "search-dotnet-linkedin",
                        new Dictionary<string, int>(),
                        [],
                        [],
                        []);
                }
                return new CrawlerSearchResponse(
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

    [Fact]
    public async Task ExecuteRun_caps_linkedin_batches_without_proxies_and_reports_each_batch()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync(resultsPerTerm: 1000, jobsPerBatch: 100);
        var provider = new FakeProvider
        {
            SearchHandler = request => request.SearchTerm == "C#"
                ? new CrawlerSearchResponse(
                    "search-linkedin",
                    new Dictionary<string, int> { ["linkedin"] = 2 },
                    [LinkedInJob(1), LinkedInJob(2)],
                    [],
                    [])
                : new CrawlerSearchResponse($"search-{request.SearchTerm}", new(), [], [], []),
        };
        var options = new CrawlerOptions { SearchBudgetMinutes = 0 };

        await CreateService(provider, options).ExecuteRunAsync(workspaceId, runId);

        var request = Assert.Single(provider.SearchRequests, r => r.SearchTerm == "C#");
        // LinkedIn's guest search answers 429 after a burst of page reads, so without proxies one
        // batch of the configured size is asked for instead of the whole 1000-job term.
        Assert.Equal(100, request.ResultsWanted);
        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Equal("completed", run!.Status);
        Assert.Contains("\"severity\":\"success\"", run.IssuesJson);
        Assert.Contains("2 jobs returned of 100 requested", run.IssuesJson);
    }

    [Fact]
    public async Task ExecuteRun_pages_a_linkedin_term_in_small_batches_up_to_results_per_term()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync(resultsPerTerm: 100, jobsPerBatch: 25);
        var provider = new FakeProvider
        {
            SearchHandler = request =>
            {
                var jobs = Enumerable.Range(request.Offset + 1, request.ResultsWanted)
                    .Select(LinkedInJob)
                    .ToList();
                return new CrawlerSearchResponse(
                    $"search-{request.SearchTerm}-{request.Offset}",
                    new Dictionary<string, int> { ["linkedin"] = jobs.Count },
                    jobs,
                    [],
                    []);
            },
        };
        var options = new CrawlerOptions { SearchBudgetMinutes = 0 };

        await CreateService(provider, options).ExecuteRunAsync(workspaceId, runId);

        // One call asks for one small batch and the scan keeps paging the term until the workspace's
        // results-per-term target is reached, so each batch lands in the feed while the scan runs.
        var requests = provider.SearchRequests.Where(r => r.SearchTerm == "C#").ToList();
        Assert.Equal(4, requests.Count);
        Assert.All(requests, request => Assert.Equal(25, request.ResultsWanted));
        Assert.Equal([0, 25, 50, 75], requests.Select(request => request.Offset).ToList());

        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Equal("completed", run!.Status);
        Assert.Equal(100, run.FoundCount);
        // The report keeps one running success row for the board and term, not one row per batch.
        Assert.Single(run.IssuesJson.Split("\"severity\":\"success\"").Skip(1));
        Assert.Contains("100 jobs returned in 4 batches.", run.IssuesJson);
    }

    [Fact]
    public async Task ExecuteRun_reports_a_linkedin_429_and_keeps_the_jobs_it_got()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync(resultsPerTerm: 1000, jobsPerBatch: 100);
        var provider = new FakeProvider
        {
            SearchHandler = request => request.SearchTerm == "C#"
                ? new CrawlerSearchResponse(
                    "search-linkedin",
                    new Dictionary<string, int> { ["linkedin"] = 28 },
                    Enumerable.Range(1, 28).Select(LinkedInJob).ToList(),
                    new Dictionary<string, string> { ["linkedin"] = "response status code 429 (blocked: use a proxy)" },
                    [])
                : new CrawlerSearchResponse($"search-{request.SearchTerm}", new(), [], [], []),
        };
        var options = new CrawlerOptions
        {
            SearchBudgetMinutes = 0,
            RateLimitRetryCount = 0,
        };

        await CreateService(provider, options).ExecuteRunAsync(workspaceId, runId);

        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(runId);
        // The 429 is in the reports with the number of jobs that survived, so a short feed is explained.
        Assert.Equal("partial", run!.Status);
        Assert.Contains("\"severity\":\"error\"", run.IssuesJson);
        Assert.Contains("429", run.IssuesJson);
        Assert.Contains("28 jobs from this batch were kept", run.IssuesJson);
        Assert.Equal(28, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId));
    }

    [Fact]
    public async Task ExecuteRun_drops_listings_whose_text_names_none_of_the_search_keywords()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        var provider = new FakeProvider();
        provider.SearchResults["C#"] = new CrawlerSearchResponse(
            "search-1",
            new Dictionary<string, int> { ["linkedin"] = 3 },
            [
                new CrawlerJob { Id = "li-1", Site = "linkedin", Title = "Backend Engineer", Company = "ACME", Location = "Berlin, Germany" },
                new CrawlerJob { Id = "li-2", Site = "linkedin", Title = "Sales Manager", Company = "Other", Location = "Berlin, Germany" },
                new CrawlerJob { Id = "li-3", Site = "linkedin", Title = "C# Developer", Company = "Third", Location = "Berlin, Germany" },
            ],
            [],
            []);
        provider.Details["li-1"] = "You build services with C# and .NET every day.";
        provider.Details["li-2"] = "You sell our products to new customers.";
        provider.Details["li-3"] = "You build desktop tools.";

        await CreateService(provider).ExecuteRunAsync(workspaceId, runId);

        await using var db = await Factory().CreateDbContextAsync();
        var ids = await db.Listings.Where(l => l.WorkspaceId == workspaceId).Select(l => l.ExternalId).ToListAsync();
        // li-1 names C# in its posting text, li-3 in its title; li-2 mentions neither.
        Assert.Equal(["li-1", "li-3"], ids.OrderBy(id => id, StringComparer.Ordinal).ToList());
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Contains("dropped because neither the title nor the posting text", run!.IssuesJson);
    }

    [Fact]
    public async Task RetryNow_cuts_the_pause_and_the_slow_down_note_carries_the_deadline()
    {
        var (workspaceId, _) = await SeedWorkspaceAsync();
        var provider = new FakeProvider();
        var calls = 0;
        provider.SearchHandler = request =>
        {
            calls++;
            return calls == 1
                ? new CrawlerSearchResponse(
                    "search-failed",
                    new Dictionary<string, int>(),
                    [],
                    new Dictionary<string, string> { ["linkedin"] = "response status code 429 (blocked: use a proxy)" },
                    [])
                : new CrawlerSearchResponse(
                    "search-ok",
                    new Dictionary<string, int> { ["linkedin"] = 1 },
                    [new CrawlerJob { Id = "li-1", Site = "linkedin", Title = "C# Developer", Company = "ACME", Location = "Berlin, Germany" }],
                    [],
                    []);
        };
        var options = new CrawlerOptions
        {
            RateLimitRetryCount = 1,
            RateLimitRetryDelaySeconds = 30,
            RateLimitCooldownMinutes = 0,
        };
        var service = CreateService(provider, options);
        var started = await service.StartScanAsync(workspaceId, "manual");

        string issues = "";
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            await using var check = await Factory().CreateDbContextAsync();
            var current = await check.ScanRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == started.Id);
            issues = current?.IssuesJson ?? "";
            // The pause shows the retry deadline so the desk can count down to it; Retry now ends it.
            if (issues.Contains("slow down", StringComparison.Ordinal) && service.RetryNow(workspaceId)) break;
            await Task.Delay(25);
        }

        Assert.Contains("\"retryAt\"", issues);
        Assert.Contains("\"retrySeconds\":30", issues);
        await WaitForRunAsync(started.Id);
        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(started.Id);
        Assert.Equal("completed", run!.Status);
        Assert.Contains("\"severity\":\"success\"", run.IssuesJson);
        Assert.DoesNotContain("\"severity\":\"error\"", run.IssuesJson);
    }

    [Fact]
    public async Task SkipBoard_drops_the_rate_limited_board_and_keeps_scanning_the_others()
    {
        var (workspaceId, _) = await SeedWorkspaceAsync(boards: ["linkedin", "indeed"]);
        var provider = new FakeProvider
        {
            SearchHandler = request => request.Sites.Contains("linkedin")
                ? new CrawlerSearchResponse(
                    "search-failed",
                    new Dictionary<string, int>(),
                    [],
                    new Dictionary<string, string> { ["linkedin"] = "response status code 429 (blocked: use a proxy)" },
                    [])
                : new CrawlerSearchResponse(
                    "search-indeed",
                    new Dictionary<string, int> { ["indeed"] = 1 },
                    [new CrawlerJob { Id = "in-1", Site = "indeed", Title = "C# Developer", Company = "ACME", Location = "Berlin, Germany" }],
                    [],
                    []),
        };
        var options = new CrawlerOptions
        {
            RateLimitRetryCount = 2,
            RateLimitRetryDelaySeconds = 30,
            RateLimitCooldownMinutes = 0,
        };
        var service = CreateService(provider, options);
        var started = await service.StartScanAsync(workspaceId, "manual");

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && !service.SkipBoard(workspaceId, "linkedin")) await Task.Delay(25);

        await WaitForRunAsync(started.Id);
        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(started.Id);
        // Linkedin never came back, so the run closes as partial, but Indeed was still searched.
        Assert.Equal("partial", run!.Status);
        Assert.Contains("Skipped for the rest of this scan", run.IssuesJson);
        Assert.Contains("\"severity\":\"success\",\"board\":\"indeed\"", run.IssuesJson);
        var listings = await db.Listings.Where(l => l.WorkspaceId == workspaceId).ToListAsync();
        Assert.All(listings, listing => Assert.Equal("indeed", listing.Source));
    }

    private async Task WaitForRunAsync(Guid runId)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            await using var db = await Factory().CreateDbContextAsync();
            var run = await db.ScanRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId);
            if (run is not null && run.Status != "running") return;
            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task ExecuteRun_reports_a_tool_failure_in_plain_words()
    {
        var (workspaceId, runId) = await SeedWorkspaceAsync();
        var provider = new ThrowingProvider(new CrawlerException(
            "Error executing tool search_jobs: linkedin: HTTPSConnectionPool(host='www.linkedin.com', port=443): " +
            "Max retries exceeded with url: /jobs-guest/jobs/api/seeMoreJobPostings/search (Caused by " +
            "ProxyError('Unable to connect to proxy', OSError('Tunnel connection failed: 500')))"));

        await CreateService(provider).ExecuteRunAsync(workspaceId, runId);

        await using var db = await Factory().CreateDbContextAsync();
        var run = await db.ScanRuns.FindAsync(runId);
        Assert.Contains("The proxy did not answer", run!.IssuesJson);
        // The Python traceback stays out of the report the desk shows.
        Assert.DoesNotContain("HTTPSConnectionPool", run.IssuesJson);
    }

    private sealed class ThrowingProvider(CrawlerException error) : ICrawlerSearchProvider
    {
        public Task<CrawlerInfo> PingAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new CrawlerInfo("direct", "1.0.0"));

        public Task<CrawlerSearchResponse> SearchAsync(CrawlerSearchRequest request, CancellationToken cancellationToken = default) =>
            throw error;

        public Task<CrawlerDetailsResponse> GetDetailsAsync(
            string searchId,
            IReadOnlyList<string> jobIds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new CrawlerDetailsResponse([], []));
    }

    private static CrawlerJob LinkedInJob(int n) => new()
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
        private readonly Lock gate = new();
        private readonly List<string> requested = [];
        private int active;
        private int maxActive;

        /// <summary>The fake stands in for a working browser fallback, like a desktop install.</summary>
        public override bool CanUseBrowser => true;

        /// <summary>Job ids in read order. Several pages are read at once, so the list is guarded.</summary>
        public List<string> Requested
        {
            get
            {
                lock (gate) return [.. requested];
            }
        }

        /// <summary>How long one page read takes, so parallel reads can be told apart.</summary>
        public int DelayMilliseconds { get; set; }

        /// <summary>Most page reads that were in flight at the same time.</summary>
        public int MaxActive => Volatile.Read(ref maxActive);

        /// <summary>Answers the first <see cref="RateLimitedCalls"/> reads with HTTP 429.</summary>
        public int RateLimitedCalls { get; set; }

        public override async Task<LinkedInPageResult> FetchAsync(string jobId, CancellationToken cancellationToken = default)
        {
            InterlockedMax(ref maxActive, Interlocked.Increment(ref active));
            try
            {
                if (DelayMilliseconds > 0) await Task.Delay(DelayMilliseconds, cancellationToken);
                int count;
                lock (gate)
                {
                    requested.Add(jobId);
                    count = requested.Count;
                }
                if (status != LinkedInPageStatus.Ok || count <= RateLimitedCalls)
                    return new LinkedInPageResult(status == LinkedInPageStatus.Ok ? LinkedInPageStatus.RateLimited : status, null, "HTTP 429");
                return pages.TryGetValue(jobId, out var data)
                    ? new LinkedInPageResult(LinkedInPageStatus.Ok, data)
                    : new LinkedInPageResult(LinkedInPageStatus.NotFound, null, "HTTP 404");
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }
    }

    private sealed class FakeProvider : ICrawlerSearchProvider
    {
        public Dictionary<string, CrawlerSearchResponse> SearchResults { get; } = [];
        public Dictionary<string, string> Details { get; } = [];
        public List<string> DetailRequests { get; } = [];
        public List<CrawlerSearchRequest> SearchRequests { get; } = [];
        public List<DetailCall> DetailCalls { get; } = [];
        public Func<CrawlerSearchRequest, CrawlerSearchResponse>? SearchHandler { get; set; }
        public Func<CrawlerSearchRequest, CancellationToken, Task<CrawlerSearchResponse>>? AsyncSearchHandler { get; set; }

        public Task<CrawlerInfo> PingAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new CrawlerInfo("direct", "1.0.0"));

        public Task<CrawlerSearchResponse> SearchAsync(CrawlerSearchRequest request, CancellationToken cancellationToken = default)
        {
            SearchRequests.Add(request);
            if (AsyncSearchHandler is not null) return AsyncSearchHandler(request, cancellationToken);
            if (SearchHandler is not null) return Task.FromResult(SearchHandler(request));
            if (SearchResults.TryGetValue(request.SearchTerm, out var result)) return Task.FromResult(result);
            // The planner adds expansion terms next to the keywords; only seeded ones have results.
            return Task.FromResult(new CrawlerSearchResponse(
                $"search-{request.SearchTerm}",
                new Dictionary<string, int>(),
                [],
                [],
                []));
        }

        public Task<CrawlerDetailsResponse> GetDetailsAsync(
            string searchId,
            IReadOnlyList<string> jobIds,
            CancellationToken cancellationToken = default)
        {
            DetailRequests.AddRange(jobIds);
            DetailCalls.Add(new DetailCall(searchId, jobIds.ToList()));
            var jobs = jobIds
                .Where(Details.ContainsKey)
                .Select(id => new CrawlerJob { Id = id, Description = Details[id] })
                .ToList();
            var missing = jobIds.Where(id => !Details.ContainsKey(id)).ToList();
            return Task.FromResult(new CrawlerDetailsResponse(jobs, missing));
        }
    }
}
