using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Applications;
using AgentJob.Api.Features.Assistant;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.CoverLetters;
using AgentJob.Api.Features.Listings;
using AgentJob.Api.Features.Workspaces;
using AgentJob.Api.Features.Scoring;
using AgentJob.Api.Features.Settings;
using AgentJob.Api.Features.Crawler;
using AgentJob.Api.Features.Dtos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentJob.Api.Features.Scans;

public sealed class ScanSetupException(string message) : Exception(message);

public sealed class ScanService(
    IDbContextFactory<AgentJobDb> dbFactory,
    ICrawlerSearchProvider provider,
    ScoreEngine scorer,
    TimeProvider time,
    ILogger<ScanService> logger,
    SettingsService? settings = null,
    IOptions<CrawlerOptions>? crawlerOptions = null,
    AiAssistantService? assistant = null,
    LinkedInJobPageClient? linkedInPages = null,
    CompanyLogoService? companyLogos = null,
    DescriptionHealService? descriptions = null,
    ApplyUrlResolver? applyUrls = null,
    ProxyPool? proxyPool = null,
    LinkedInPagePacer? pagePacer = null)
{
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _active = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _rateLimitedUntil = new(StringComparer.OrdinalIgnoreCase);
    // One pacer for every LinkedIn listing-page read of the process: the search's batch reads and
    // the background polish share the learned gap, so neither of them pushes the board past it.
    private readonly LinkedInPagePacer pacer = pagePacer ?? new LinkedInPagePacer(time, crawlerOptions);
    // A paused scan wakes up when the user asks for the retry now; a skipped board is left alone
    // for the rest of the run instead of being asked again at the end of the pause.
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _retrySignals = new();
    private readonly ConcurrentDictionary<Guid, HashSet<string>> _skippedBoards = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _polishing = new();
    private readonly ConcurrentDictionary<Guid, int> _polishLeft = new();
    private readonly ConcurrentDictionary<Guid, bool> _polishStopped = new();

    public bool IsActive(Guid workspaceId) => _active.ContainsKey(workspaceId);

    /// <summary>True while the background polish is finishing this workspace's listings.</summary>
    public bool IsPolishing(Guid workspaceId) => _polishing.ContainsKey(workspaceId);

    /// <summary>True when the user stopped the finish step and it has not been resumed yet.</summary>
    public bool IsPolishStopped(Guid workspaceId) => _polishStopped.ContainsKey(workspaceId);

    /// <summary>Stops the running finish step; it stays stopped until <see cref="ResumePolishing"/>.</summary>
    public bool StopPolishing(Guid workspaceId)
    {
        if (!_polishing.ContainsKey(workspaceId)) return false;
        CancelPolishing(workspaceId);
        _polishStopped[workspaceId] = true;
        return true;
    }

    /// <summary>Continues the finish step of a workspace from its unfinished listings.</summary>
    public void ResumePolishing(Guid workspaceId)
    {
        _polishStopped.TryRemove(workspaceId, out _);
        _ = Task.Run(() => PolishWorkspaceAsync(workspaceId), CancellationToken.None);
    }

    /// <summary>Listings the background polish has not finished yet in its current pass.</summary>
    public int PolishRemaining(Guid workspaceId) => _polishLeft.TryGetValue(workspaceId, out var left) ? left : 0;

    /// <summary>Cuts the rate-limit pause short so the board is asked again right away.</summary>
    public bool RetryNow(Guid workspaceId)
    {
        if (!_active.ContainsKey(workspaceId)) return false;
        if (!_retrySignals.TryGetValue(workspaceId, out var signal)) return false;
        signal.TrySetResult();
        return true;
    }

    /// <summary>Drops one board for the rest of the running scan and wakes the pause it was waiting in.</summary>
    public bool SkipBoard(Guid workspaceId, string board)
    {
        if (!_active.ContainsKey(workspaceId)) return false;
        var skipped = _skippedBoards.GetOrAdd(workspaceId, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        lock (skipped) skipped.Add(board);
        if (_retrySignals.TryGetValue(workspaceId, out var signal)) signal.TrySetResult();
        return true;
    }

    private bool IsBoardSkipped(Guid workspaceId, string board)
    {
        if (!_skippedBoards.TryGetValue(workspaceId, out var skipped)) return false;
        lock (skipped) return skipped.Contains(board);
    }

    /// <summary>Stops the background finish step of a workspace: a scan rebuilds the feed anyway.</summary>
    private void CancelPolishing(Guid workspaceId)
    {
        _polishStopped.TryRemove(workspaceId, out _);
        if (!_polishing.TryRemove(workspaceId, out var cancel)) return;
        try { cancel.Cancel(); } catch (ObjectDisposedException) { /* already done */ }
    }

    /// <summary>
    /// Stops the scan that is running for a workspace. The scan unwinds at its next checkpoint and
    /// keeps the listings it already found; the run is recorded with status "cancelled".
    /// </summary>
    public bool CancelScan(Guid workspaceId)
    {
        if (!_active.TryGetValue(workspaceId, out var source)) return false;
        try
        {
            source.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            // The scan just finished on its own.
            return false;
        }
    }

    /// <summary>Starts a scan. A resume continues the unfinished tasks of an earlier run instead of starting over.</summary>
    public async Task<ScanRunDto> StartScanAsync(
        Guid workspaceId,
        string trigger,
        CancellationToken cancellationToken = default,
        Guid? resumeFromRunId = null)
    {
        var cancellation = new CancellationTokenSource();
        if (!_active.TryAdd(workspaceId, cancellation))
        {
            cancellation.Dispose();
            throw new ConflictException("A scan is already running for this workspace.");
        }
        CancelPolishing(workspaceId);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var workspace = await db.Workspaces.FindAsync([workspaceId], cancellationToken)
                ?? throw new NotFoundException("Workspace not found.");
            if (resumeFromRunId is { } previousRunId
                && !await db.ScanTasks.AnyAsync(t => t.RunId == previousRunId && t.Status != "done", cancellationToken))
                throw new ConflictException("Nothing is left to resume in this scan.");
            var run = new ScanRun
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspaceId,
                Trigger = trigger,
                Status = "running",
                Stage = "starting",
                StartedAt = time.GetUtcNow(),
            };
            db.ScanRuns.Add(run);
            await db.SaveChangesAsync(cancellationToken);
            var runId = run.Id;
            _ = Task.Run(async () =>
            {
                try
                {
                    await ExecuteRunAsync(workspaceId, runId, cancellation.Token, resumeFromRunId);
                }
                catch (Exception error)
                {
                    logger.LogError(error, "Scan run {RunId} stopped unexpectedly", runId);
                    try
                    {
                        if (error is OperationCanceledException)
                            await MarkRunFinalIfRunningAsync(workspaceId, runId, "cancelled", null);
                        else
                            await MarkRunFinalIfRunningAsync(workspaceId, runId, "failed", "The scan stopped unexpectedly: " + error.Message);
                    }
                    catch (Exception markError)
                    {
                        logger.LogError(markError, "Could not record the failed scan {RunId}", runId);
                    }
                }
                finally
                {
                    var stopped = cancellation.IsCancellationRequested;
                    if (_active.TryRemove(workspaceId, out var owned)) owned.Dispose();
                    _retrySignals.TryRemove(workspaceId, out _);
                    _skippedBoards.TryRemove(workspaceId, out _);
                    try
                    {
                        // A user stop is not an error: its unfinished searches stay pending, out of the failed queue.
                        if (stopped)
                            await PendOpenSearchesAsync(runId, CancellationToken.None);
                        else
                            await FailOpenSearchesAsync(runId, "Stopped before this search finished.", CancellationToken.None);
                        // A run must never be left marked as running once its task has ended.
                        await MarkRunFinalIfRunningAsync(workspaceId, runId, "failed", "The scan stopped unexpectedly before it could save its result.");
                    }
                    catch (Exception markError)
                    {
                        logger.LogError(markError, "Could not finalise scan {RunId}", runId);
                    }
                    try
                    {
                        // LinkedIn blocks its listing pages after a burst, so a finished scan can
                        // leave listings without a company picture or description. Fill them in the
                        // background instead of waiting for the next scan.
                        await ResumePolishAsync(workspaceId);
                    }
                    catch (Exception polishError)
                    {
                        logger.LogDebug(polishError, "Could not start finishing the listings of workspace {WorkspaceId}", workspaceId);
                    }
                }
            });
            return DtoMapper.MapRun(run);
        }
        catch
        {
            if (_active.TryRemove(workspaceId, out var owned)) owned.Dispose();
            throw;
        }
    }

    /// <summary>Marks the searches of a finished run that never completed as failed, so the queue keeps them.</summary>
    private async Task FailOpenSearchesAsync(Guid runId, string reason, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var open = await db.ScanTasks
            .Where(t => t.RunId == runId && t.Status != "done" && t.Status != "failed")
            .ToListAsync(cancellationToken);
        if (open.Count == 0) return;
        var now = time.GetUtcNow();
        foreach (var task in open)
        {
            task.Status = "failed";
            task.LastError = reason;
            task.Attempts = Math.Min(task.Attempts + 1, MaxSearchTries);
            task.UpdatedAt = now;
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Leaves the searches a user-stopped run never finished as pending, so a manual resume still picks them up.</summary>
    private async Task PendOpenSearchesAsync(Guid runId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var open = await db.ScanTasks
            .Where(t => t.RunId == runId && t.Status != "done" && t.Status != "failed")
            .ToListAsync(cancellationToken);
        if (open.Count == 0) return;
        var now = time.GetUtcNow();
        foreach (var task in open)
        {
            task.Status = "pending";
            task.UpdatedAt = now;
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task RecoverInterruptedAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();
        var running = await db.ScanRuns.Where(r => r.Status == "running").ToListAsync(cancellationToken);
        foreach (var run in running)
        {
            run.Status = "failed";
            run.Stage = "interrupted";
            run.Error = "The app stopped before this scan finished. Resume the remaining searches or rescan from scratch.";
            run.FinishedAt = now;
        }
        if (running.Count > 0) await db.SaveChangesAsync(cancellationToken);
        // An app restart or lost connection is not a failed try: the unfinished searches keep their
        // offset as pending, so the user can resume them without the queue's attempt limit counting it.
        foreach (var run in running)
            await PendOpenSearchesAsync(run.Id, cancellationToken);

        // A scan that stopped mid-run left the listings of an unfinished batch without score,
        // logo or details. Finish them in the background (the same way a finished batch is
        // finished) so the desk heals by itself instead of waiting for a new scan.
        var stranded = await db.Listings
            .Where(listing =>
                listing.ScoreJson == null || listing.ScoreJson == "" || listing.ScoreJson == "[]" ||
                listing.CompanyLogo == null || listing.CompanyLogo == "" ||
                (listing.DirectUrl == null && listing.ApplyUrlCheckedAt == null))
            .Select(listing => listing.WorkspaceId)
            .Distinct()
            .ToListAsync(cancellationToken);
        foreach (var workspaceId in stranded)
            _ = Task.Run(() => PolishWorkspaceAsync(workspaceId), CancellationToken.None);
    }

    /// <summary>
    /// Starts the background polish for a workspace when its listings still miss a score, a
    /// company picture or a readable description. Called after a scan ends so an interrupted page
    /// read heals without a new scan.
    /// </summary>
    private async Task ResumePolishAsync(Guid workspaceId)
    {
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        var unfinished = await db.Listings.AnyAsync(
            listing => listing.WorkspaceId == workspaceId &&
                (listing.ScoreJson == null || listing.ScoreJson == "" || listing.ScoreJson == "[]" ||
                 listing.CompanyLogo == null || listing.CompanyLogo == "" ||
                 (listing.DirectUrl == null && listing.ApplyUrlCheckedAt == null)));
        if (unfinished) _ = Task.Run(() => PolishWorkspaceAsync(workspaceId), CancellationToken.None);
    }

    /// <summary>Failed tries after which a queued search is dropped from the queue.</summary>
    public const int MaxSearchTries = 3;

    /// <summary>The newest row of each term and board, keeping only the failed ones.</summary>
    public static List<ScanTask> LatestFailed(IEnumerable<ScanTask> rowsNewestFirst) =>
        rowsNewestFirst
            .GroupBy(t => (Term: t.Term.ToLowerInvariant(), Board: t.Board.ToLowerInvariant()))
            .Select(group => group.First())
            .Where(t => t.Status == "failed")
            .ToList();

    /// <summary>Resumes the queued searches that are due and drops those that used up their tries.</summary>
    public async Task ResumeDueSearchesAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();
        var workspaceIds = await db.ScanTasks.AsNoTracking()
            .Where(t => t.Status == "failed")
            .Select(t => t.WorkspaceId)
            .Distinct()
            .ToListAsync(cancellationToken);
        foreach (var workspaceId in workspaceIds)
        {
            if (IsActive(workspaceId)) continue;
            var rows = await db.ScanTasks
                .Where(t => t.WorkspaceId == workspaceId)
                .OrderByDescending(t => t.UpdatedAt)
                .Take(5000)
                .ToListAsync(cancellationToken);
            var failed = LatestFailed(rows);
            // Searches that used up their automatic tries stay in the queue as failed (Retry or Skip by hand).
            var due = failed
                .Where(t => t.Attempts < MaxSearchTries &&
                    (t.NextAttemptAt ?? t.UpdatedAt + TimeSpan.FromMinutes(2 * t.Attempts)) <= now)
                .OrderByDescending(t => t.UpdatedAt)
                .FirstOrDefault();
            if (due is null) continue;
            try
            {
                await ResumeScanAsync(due.RunId, cancellationToken);
            }
            catch (ConflictException)
            {
                // Nothing left to resume in that run.
            }
        }
        await ResumeInterruptedRunsAsync(cancellationToken);
    }

    /// <summary>Continues the searches an app restart left pending. A user stop is not resumed.</summary>
    private async Task ResumeInterruptedRunsAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var interrupted = await db.ScanRuns.AsNoTracking()
            .Where(r => r.Stage == "interrupted")
            .ToListAsync(cancellationToken);
        foreach (var run in interrupted)
        {
            if (IsActive(run.WorkspaceId)) continue;
            var newest = await db.ScanRuns.AsNoTracking()
                .Where(r => r.WorkspaceId == run.WorkspaceId)
                .OrderByDescending(r => r.StartedAt)
                .Select(r => r.Id)
                .FirstOrDefaultAsync(cancellationToken);
            if (newest != run.Id) continue;
            if (!await db.ScanTasks.AnyAsync(t => t.RunId == run.Id && t.Status == "pending", cancellationToken)) continue;
            try
            {
                await ResumeScanAsync(run.Id, cancellationToken);
            }
            catch (ConflictException)
            {
                // Nothing left to resume in that run.
            }
        }
    }

    /// <summary>Opens a new run that continues the unfinished searches of an earlier run.</summary>
    public async Task<ScanRunDto> ResumeScanAsync(Guid runId, CancellationToken cancellationToken = default, bool resetTries = false)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var source = await db.ScanRuns.FirstOrDefaultAsync(r => r.Id == runId, cancellationToken)
            ?? throw new NotFoundException("Scan run not found.");
        if (resetTries)
        {
            // A manual retry starts the automatic attempt count over.
            var failed = await db.ScanTasks.Where(t => t.RunId == runId && t.Status == "failed").ToListAsync(cancellationToken);
            foreach (var task in failed) task.Attempts = 0;
            await db.SaveChangesAsync(cancellationToken);
        }
        return await StartScanAsync(source.WorkspaceId, "resume", cancellationToken, runId);
    }

    /// <summary>Runs one scan for an existing run row. StartScanAsync calls this in the background.</summary>
    public async Task ExecuteRunAsync(Guid workspaceId, Guid runId, CancellationToken cancellationToken = default, Guid? resumeFromRunId = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var workspace = await db.Workspaces.FindAsync([workspaceId], cancellationToken)
            ?? throw new NotFoundException("Workspace not found.");
        var run = await db.ScanRuns.FindAsync([runId], cancellationToken)
            ?? throw new NotFoundException("Scan run not found.");
        var profile = WorkspaceJson.ReadProfile(workspace.ProfileJson);
        var options = WorkspaceJson.ReadSourceOptions(workspace.SourceOptionsJson);
        var now = time.GetUtcNow();

        var stale = await db.ScanRuns
            .Where(r => r.WorkspaceId == workspaceId && r.Id != runId && r.Status == "running")
            .ToListAsync(cancellationToken);
        foreach (var old in stale)
        {
            old.Status = "failed";
            old.Stage = "interrupted";
            old.FinishedAt = now;
            old.Error = "A newer scan replaced this one.";
        }

        var issues = new List<ScanIssue>();
        var today = DateOnly.FromDateTime(time.GetLocalNow().Date);
        var location = options.ResolveLocation(profile);
        // Measured performance from earlier scans: proven terms are scheduled before guesses,
        // terms that never produced a strong match are kept out of AI and planner expansions.
        var priorStats = await db.ScanTermStats.Where(s => s.WorkspaceId == workspaceId).ToListAsync(cancellationToken);
        var provenTerms = SearchTermStats.TopTerms(priorStats, today);
        var avoidedTerms = SearchTermStats.AvoidTerms(priorStats, today);
        if (provenTerms.Count > 0 || avoidedTerms.Count > 0)
            logger.LogInformation("Search term stats for workspace {WorkspaceId}: proven [{Proven}], skipped [{Skipped}]",
                workspaceId, string.Join(" | ", provenTerms), string.Join(" | ", avoidedTerms));
        // The scan searches exactly the filled fields: the terms are the user's "Search keywords"
        // one by one — no AI suggestions, no combined/local-language/CV expansions, no proven-term
        // additions. The description is the ranking intent (ScoreContext keywords) and the
        // filters, not a second source of search terms; it only becomes the terms when the
        // keyword box itself is empty, and roles/goal are the last fallback.
        var description = options.Description;
        // Only the pasted text resume is analysis input; the uploaded CV extraction never leaves the server.
        var resumeText = WorkspaceResume.ForAi(workspace);
        var skillContext = SearchSkills.Resolve(options.Boards);
        logger.LogInformation("Search skills for workspace {WorkspaceId}: {Skills}", workspaceId, string.Join(", ", SearchSkills.ResolveNames(options.Boards)));
        var keywords = SearchQueryPlanner.IntentKeywords(workspace.Goal, options.Terms, profile.Roles, description);
        var searchTerms = SearchQueryPlanner.SplitKeywords(options.Terms.Take(SourceOptions.MaxTerms));
        if (searchTerms.Count == 0)
        {
            searchTerms = SearchQueryPlanner.KeywordsFromDescription(description);
            if (searchTerms.Count == 0)
                searchTerms = SearchQueryPlanner.ResolveKeywords(workspace.Goal, [], profile.Roles);
        }
        var terms = searchTerms.Take(SourceOptions.MaxTerms).ToList();
        run.TermsJson = WorkspaceJson.Write(terms);
        if (terms.Count > 0)
            logger.LogInformation("Search plan for workspace {WorkspaceId}: {Terms}", workspaceId, string.Join(" | ", terms));
        var sites = options.Boards;
        var started = time.GetUtcNow();
        // New listings of the batch that is being completed: they reach the database only once
        // the batch is read and scored, so the desk never shows a half-finished card. A stopped
        // or failed scan hands them over in the end instead of losing what it found.
        var unsavedBatch = new List<Listing>();

        try
        {
            if (terms.Count == 0)
                throw new ScanSetupException("Describe the job you want or add search terms before scanning.");

            // A scan replaces the workspace feed: every listing from earlier runs is dropped so
            // the desk shows only what this run's keywords found. The dependents of those listings
            // go with them, otherwise attempts and contacts would point at jobs that no longer exist.
            // A resumed run keeps the feed it already has and loads it, so a posting found again is
            // merged instead of inserted twice (the unique index would reject it).
            List<Listing> existing;
            if (resumeFromRunId is null)
            {
                await UpdateStageAsync(db, run, "Clearing old listings", cancellationToken);
                var cleared = await ClearListingsAsync(db, workspaceId, cancellationToken);
                if (cleared > 0)
                    logger.LogInformation("Scan {RunId} cleared {Count} old listing(s) for workspace {WorkspaceId}", runId, cleared, workspaceId);
                // A fresh rescan starts without previous tracks: old search rows (failed, pending or
                // unfinished) must not reappear in the queue or be resumed by the scheduler.
                await db.ScanTasks.Where(t => t.WorkspaceId == workspaceId && t.RunId != runId).ExecuteDeleteAsync(cancellationToken);
                existing = new List<Listing>();
            }
            else
            {
                await UpdateStageAsync(db, run, "Resuming unfinished searches", cancellationToken);
                existing = await db.Listings.Where(l => l.WorkspaceId == workspaceId).ToListAsync(cancellationToken);
            }
            var byKey = new Dictionary<string, Listing>(StringComparer.OrdinalIgnoreCase);
            foreach (var known in existing)
                byKey.TryAdd(ListingMapping.Key(known.Source, known.ExternalId), known);
            var newListings = new List<NewListing>();
            var scoreContext = new ScoreContext(ResumeText: resumeText, Keywords: keywords);
            var detailKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var termCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var termSearched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var found = 0;
            var activeSites = sites.ToList();
            var stopSearching = false;
            // The desk keeps at most this many listings. Every keyword is searched up to the same
            // number (an alternative, so two keywords can carry the feed past what was asked
            // for); the batch that crosses the limit is trimmed so the desk ends up with exactly
            // the count in the settings.
            var resultsLimit = options.ResultsPerTerm;
            var droppedOverLimit = 0;
            // A board that fails once (timeout, DNS hiccup) is retried on the next term; only
            // several failures in a row, or a rate limit, drops it for the rest of the run.
            var boardFailures = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            const int MaxBoardFailures = 3;
            var maxRateLimitRetries = Math.Max(0, crawlerOptions?.Value.RateLimitRetryCount ?? 0);
            var retryDelay = TimeSpan.FromSeconds(Math.Max(0, crawlerOptions?.Value.RateLimitRetryDelaySeconds ?? 0));
            var searchBudget = TimeSpan.FromMinutes(Math.Max(0, crawlerOptions?.Value.SearchBudgetMinutes ?? 0));
            var budgetReported = false;
            // Every batch is completed right after it arrives (logos, full descriptions, match
            // score) instead of after the whole search, so the desk fills with finished cards while
            // the scan runs and a stopped or interrupted scan leaves no raw preview behind. The
            // lookup allowances of one scan are shared by all its batch steps.
            var enrichment = CreateEnrichment();
            var scoreRun = new ScoreRun(
                db,
                workspace,
                profile,
                scoreContext,
                today,
                (settings is null ? null : await settings.GetAsync(cancellationToken))?.AutoCoverLetter ?? true,
                ScoreKeywords(terms, description));
            var settleStarted = time.GetUtcNow();

            // Skip boards that recently rate limited us instead of immediately hitting them again.
            // The cooldown is also saved in the database, so a scan started right after an app
            // restart still knows the board is resting instead of walking into another 429. A
            // board that is still cooling down is not dropped from the run: its first batch waits
            // the countdown out in the ordinary cooldown wait (Retry now / Skip), so a scan never
            // finds nothing just because the previous one ended on a 429.
            await RestoreLinkedInPageGapAsync(db, cancellationToken);
            var nowForCooldown = time.GetUtcNow();
            foreach (var (savedBoard, savedUntil) in await ReadBoardCooldownsAsync(db, cancellationToken))
            {
                if (savedUntil <= nowForCooldown) continue;
                if (!_rateLimitedUntil.TryGetValue(savedBoard, out var known) || savedUntil > known)
                    _rateLimitedUntil[savedBoard] = savedUntil;
            }

            // Boards differ: Indeed has no rate limit and returns a large batch quickly, while
            // LinkedIn's scraper reads 10 jobs a page with a 3-7 s pause and the guest endpoint
            // answers HTTP 429 after a burst of pages. Each board is therefore asked on its own
            // call: LinkedIn takes a capped batch per term, Indeed asks for the whole
            // ResultsPerTerm batch. One call per board and term also gives every batch one clear
            // result to report. Batches are read breadth first: every term gets its first batch
            // per board before any term asks for another.
            // Configured proxies are checked once here: only the ones that answer the LinkedIn
            // guest search are used, and only a working list lifts the LinkedIn batch cap.
            var configuredProxies = crawlerOptions?.Value.Proxies ?? [];
            if (configuredProxies.Count > 0)
                await UpdateStageAsync(db, run, $"Checking {configuredProxies.Count} proxies", cancellationToken);
            var healthyProxies = proxyPool is null || configuredProxies.Count == 0
                ? configuredProxies
                : await proxyPool.EnsureHealthyAsync(configuredProxies, cancellationToken);
            var hasProxies = healthyProxies.Count > 0;
            // Jobs one board call asks for. Every batch is written to the feed as soon as it
            // arrives (the desk polls while a scan runs), so a large term shows up in batch-sized
            // steps instead of one long wait, and a board failure only cuts off the tail of one
            // batch. The target a term is paged up to stays Results per term.
            var boardBatch = Math.Clamp(
                options.JobsPerBatch,
                CrawlerOptions.MinBatchSize,
                CrawlerOptions.MaxBatchSize);
            // Batches of one term always run one after another: every board rate-limits per exit
            // address, so parallel calls only burn the quota faster and answer HTTP 429 sooner.
            if (configuredProxies.Count > 0)
            {
                var skipped = configuredProxies.Count - healthyProxies.Count;
                AddIssue(issues, healthyProxies.Count == 0
                    ? new ScanIssue(
                        "warning",
                        null,
                        null,
                        $"None of the {configuredProxies.Count} proxies answered, so this scan runs without them in {boardBatch}-job batches.")
                    : skipped > 0
                        ? new ScanIssue(
                            "info",
                            null,
                            null,
                            $"{skipped} of {configuredProxies.Count} proxies did not answer and were skipped; {healthyProxies.Count} are in use.")
                        : new ScanIssue(
                            "info",
                            null,
                            null,
                            $"Proxies in use: {healthyProxies.Count}."));
                run.IssuesJson = WorkspaceJson.Write(issues);
                await db.SaveChangesAsync(cancellationToken);
            }
            var target = options.ResultsPerTerm;
            var boardOffsets = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            // Running totals of the batches a board delivered for a term, so the report keeps one
            // success row per board and term while the scan pages through it in small batches.
            var boardBatchJobs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var boardBatches = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var termSkippedBoards = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var termFound = terms.ToDictionary(term => term, _ => 0, StringComparer.OrdinalIgnoreCase);
            var termLowYield = terms.ToDictionary(term => term, _ => 0, StringComparer.OrdinalIgnoreCase);
            var termsDone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rateLimitStreak = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            const int LowYieldPagesBeforeStop = 2;
            string OffsetKey(string term, string site) => $"{term}\u001f{site}";
            // One row per board and term of this run: the resume point and the failure state. A resumed
            // run starts from the offsets the earlier run left behind and skips the terms it finished.
            var taskRows = new Dictionary<string, ScanTask>(StringComparer.OrdinalIgnoreCase);
            var carriedAttempts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            // A search counts one failed try per run, however many of its batches the board refused.
            var failedThisRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (resumeFromRunId is { } previousRunId)
            {
                var previousTasks = await db.ScanTasks.Where(t => t.RunId == previousRunId).ToListAsync(cancellationToken);
                foreach (var task in previousTasks) carriedAttempts[OffsetKey(task.Term, task.Board)] = task.Attempts;
                foreach (var task in previousTasks.Where(t => t.Status != "done"))
                    boardOffsets[OffsetKey(task.Term, task.Board)] = task.NextOffset;
                foreach (var term in terms)
                {
                    var termTasks = previousTasks.Where(t => t.Term.Equals(term, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (termTasks.Count > 0 && termTasks.All(t => t.Status == "done")) termsDone.Add(term);
                }
            }
            ScanTask TaskFor(string term, string site)
            {
                var key = OffsetKey(term, site);
                if (taskRows.TryGetValue(key, out var existingTask)) return existingTask;
                var created = new ScanTask
                {
                    Id = Guid.NewGuid(),
                    RunId = runId,
                    WorkspaceId = workspaceId,
                    Term = term,
                    Board = site,
                    Status = "pending",
                    Attempts = carriedAttempts.GetValueOrDefault(key),
                    NextOffset = boardOffsets.GetValueOrDefault(key),
                    UpdatedAt = time.GetUtcNow(),
                };
                taskRows[key] = created;
                db.ScanTasks.Add(created);
                return created;
            }
            // Shows the search in the failed searches grid while its rate-limit retry waits.
            async Task MarkSearchFailedAsync(string term, string site, string reason)
            {
                var row = TaskFor(term, site);
                row.Status = "failed";
                row.LastError = reason;
                row.UpdatedAt = time.GetUtcNow();
                await db.SaveChangesAsync(cancellationToken);
            }
            // Every search gets its row before the first request, so a run stopped before a batch
            // ends still leaves its unfinished searches in the queue.
            foreach (var term in terms)
                foreach (var site in activeSites)
                {
                    var queued = TaskFor(term, site);
                    if (termsDone.Contains(term)) queued.Status = "done";
                }
            await db.SaveChangesAsync(cancellationToken);
            while (!stopSearching && termsDone.Count < terms.Count)
            {
                foreach (var term in terms)
                {
                    if (stopSearching) break;
                    if (termsDone.Contains(term)) continue;
                    var index = terms.IndexOf(term);
                    cancellationToken.ThrowIfCancellationRequested();
                    // Searching is the slow part of a scan; once the budget is used up the
                    // remaining results are not worth making the user wait, and rate-limited
                    // boards stay quiet. The listings found so far are still scored and saved.
                    if (searchBudget > TimeSpan.Zero && time.GetUtcNow() - started >= searchBudget)
                    {
                        if (!budgetReported)
                        {
                            budgetReported = true;
                            AddIssue(issues, new ScanIssue(
                                "info",
                                null,
                                null,
                                $"Search stopped after {searchBudget.TotalMinutes:0.#} minute budget; {found} listings kept."));
                        }
                        stopSearching = true;
                        break;
                    }
                    if (!termSkippedBoards.TryGetValue(term, out var skippedBoards))
                        termSkippedBoards[term] = skippedBoards = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var jobsThisTerm = 0;
                    var newThisTerm = 0;
                    foreach (var site in activeSites.ToList())
                    {
                        if (stopSearching) break;
                        if (!activeSites.Contains(site, StringComparer.OrdinalIgnoreCase)) continue;
                        if (skippedBoards.Contains(site)) continue;
                        if (IsBoardSkipped(workspaceId, site))
                        {
                            // The desk dropped this board while it was rate limited: leave it alone
                            // for the rest of the scan so no term asks it again.
                            activeSites.RemoveAll(candidate => string.Equals(candidate, site, StringComparison.OrdinalIgnoreCase));
                            skippedBoards.Add(site);
                            AddIssue(issues, new ScanIssue(
                                "error",
                                site,
                                term,
                                "Skipped for the rest of this scan because the board is rate limiting."));
                            continue;
                        }
                        var offset = boardOffsets.GetValueOrDefault(OffsetKey(term, site));
                        if (offset >= target) continue;

                        // A board that answered HTTP 429 rests for the cooldown and is then asked
                        // again from the same offset: the scan keeps collecting what the board will
                        // give instead of ending its run with a handful of jobs.
                        if (_rateLimitedUntil.TryGetValue(site, out var cooldownUntil) && cooldownUntil > time.GetUtcNow())
                        {
                            // The search waits in the failed searches grid while the board cools down,
                            // so the user sees the 429 there too. A stop during the wait is not a failure.
                            var waitTask = TaskFor(term, site);
                            waitTask.Status = "failed";
                            waitTask.LastError = $"{site} answered HTTP 429; the search resumes after the cooldown.";
                            waitTask.NextAttemptAt = cooldownUntil;
                            waitTask.UpdatedAt = time.GetUtcNow();
                            await db.SaveChangesAsync(cancellationToken);
                            try
                            {
                                await WaitForBoardCooldownAsync(db, run, term, site, cooldownUntil, issues, cancellationToken);
                            }
                            catch (OperationCanceledException)
                            {
                                waitTask.Status = "pending";
                                waitTask.LastError = null;
                                waitTask.NextAttemptAt = null;
                                waitTask.UpdatedAt = time.GetUtcNow();
                                await db.SaveChangesAsync(CancellationToken.None);
                                throw;
                            }
                            if (IsBoardSkipped(workspaceId, site))
                            {
                                waitTask.Status = "done";
                                waitTask.LastError = "Skipped for the rest of this scan.";
                                waitTask.NextAttemptAt = null;
                                waitTask.UpdatedAt = time.GetUtcNow();
                                activeSites.RemoveAll(candidate => string.Equals(candidate, site, StringComparison.OrdinalIgnoreCase));
                                skippedBoards.Add(site);
                                AddIssue(issues, new ScanIssue(
                                    "error",
                                    site,
                                    term,
                                    "Skipped for the rest of this scan because the board is rate limiting."));
                                continue;
                            }
                            if (searchBudget > TimeSpan.Zero && time.GetUtcNow() - started >= searchBudget)
                            {
                                if (!budgetReported)
                                {
                                    budgetReported = true;
                                    AddIssue(issues, new ScanIssue(
                                        "info",
                                        null,
                                        null,
                                        $"Search stopped after {searchBudget.TotalMinutes:0.#} minute budget; {found} listings kept."));
                                }
                                stopSearching = true;
                                break;
                            }
                        }

                        // One call asks for one batch, sized by the board's own strategy: every
                        // board takes the small batch the desk can show right away (each batch is
                        // saved and polled into the feed), so a 40-job term arrives as two 20-job
                        // batches on LinkedIn, Indeed and Glassdoor alike.
                        var strategy = BoardStrategy.For(site);
                        var pageSize = Math.Min(
                            strategy.SmallBatches ? boardBatch : CrawlerOptions.MaxResultsPerRequest,
                            target - offset);
                        // A term up to Results per term is split into batches, asked one at a time:
                        // no board gets two search calls at once, whatever the board or proxy count.
                        const int parallel = 1;
                        int SubSize(int index) =>
                            Math.Min(pageSize, Math.Max(0, target - (offset + index * pageSize)));
                        var asked = SubSize(0);
                        var stage = offset == 0
                            ? $"Searching {term} on {site} ({index + 1} of {terms.Count})"
                            : $"Searching {term} on {site} ({index + 1} of {terms.Count}) — {found} found";
                        await UpdateStageAsync(db, run, stage, cancellationToken);

                        var at = time.GetUtcNow();
                        var newOnPage = 0;
                        var pageDetails = new List<(string Key, Listing Listing, string SearchId)>();
                        var batchNew = new List<Listing>();
                        var attempts = new List<CrawlerSearchResponse>();
                        var boardMessage = "";
                        var boardExhausted = false;
                        var retriesUsed = 0;
                        var boardSkipped = false;

                        while (true)
                        {
                            var searchRequest = new CrawlerSearchRequest
                            {
                                SearchTerm = term,
                                Location = location,
                                Sites = [site],
                                ResultsWanted = pageSize,
                                Offset = offset,
                                // What the term still wants: a board whose one request answers more
                                // than one batch (LinkedIn's 60-card search page) may keep it all.
                                MaxResults = Math.Max(pageSize, target - offset),
                                HoursOld = options.HoursOld,
                                RemoteOnly = options.RemoteOnly,
                                EasyApplyOnly = options.EasyApplyOnly,
                                JobType = string.IsNullOrEmpty(options.JobType) ? null : options.JobType,
                                IndeedCountry = options.IndeedCountry,
                                // Fetching descriptions reads one page per job for LinkedIn, which
                                // triggers HTTP 429 quickly. Full records come from the batch itself (the direct
                                // scrapers return complete records), and Indeed supplies descriptions free.
                                FetchDescriptions = false,
                            };

                            try
                            {
                                var pages = await SearchBatchAsync(provider, searchRequest, cancellationToken);
                                run.RequestsCount += pages.Count;
                                termSearched.Add(term);
                                attempts.AddRange(pages);
                                // A board hands back the jobs it delivered before it blocked the
                                // request and reports the board failure next to them. Any batch of
                                // the group that reported a problem reports it for the whole group.
                                boardMessage = pages
                                    .Select(batch => batch.Errors.TryGetValue(site, out var reported) ? reported : "")
                                    .FirstOrDefault(message => !string.IsNullOrEmpty(message)) ?? "";
                                // A batch that came back short means the board has no more results for
                                // the term; the batches asked at the same time then end it too.
                                boardExhausted = pages
                                    .Select((batch, batchIndex) => (batch, batchIndex))
                                    .Any(item => BoardJobCount(item.batch, site) < SubSize(item.batchIndex));
                                if (!string.IsNullOrEmpty(boardMessage) && strategy.WaitsOutRateLimits &&
                                    IsThrottleMessage(boardMessage) && !pacer.IsBlocked() && retriesUsed < maxRateLimitRetries)
                                {
                                    // A short throttle is waited out and the batch asked again. When the
                                    // paced scraper already recorded refusals (the exit address is blocked),
                                    // retrying here would stack another wait on top of the pacer's pause:
                                    // the batch goes to the board's cooldown instead and is asked again from
                                    // the same offset once the cooldown is over.
                                    retriesUsed++;
                                    await MarkSearchFailedAsync(term, site, $"{site} answered HTTP 429; retry {retriesUsed} of {maxRateLimitRetries} is queued.");
                                    if (await PauseForRateLimitAsync(db, run, term, site, retriesUsed, maxRateLimitRetries, retryDelay, issues, KeptJobs(attempts, site), cancellationToken))
                                    {
                                        boardSkipped = true;
                                        break;
                                    }
                                    continue;
                                }
                                break;
                            }
                            catch (CrawlerException error)
                            {
                                // A crawler call that throws names the board and its reason
                                // ("linkedin: response status code 429"). One board is asked per
                                // call, so the reason belongs to it.
                                var failures = ParseBoardErrors(error.Message, [site]);
                                boardMessage = failures.Count > 0 ? failures[0].Message : error.Message;
                                if (strategy.WaitsOutRateLimits && IsRateLimitMessage(boardMessage) &&
                                    !pacer.IsBlocked() && retriesUsed < maxRateLimitRetries)
                                {
                                    retriesUsed++;
                                    await MarkSearchFailedAsync(term, site, $"{site} answered HTTP 429; retry {retriesUsed} of {maxRateLimitRetries} is queued.");
                                    if (await PauseForRateLimitAsync(db, run, term, site, retriesUsed, maxRateLimitRetries, retryDelay, issues, KeptJobs(attempts, site), cancellationToken))
                                    {
                                        boardSkipped = true;
                                        break;
                                    }
                                    continue;
                                }
                                break;
                            }
                        }

                        var pageJobs = attempts
                            .SelectMany(attempt => attempt.Jobs.Select(job => (attempt.SearchId, Job: job, Complete: attempt.Complete)))
                            .ToList();
                        // A retried throttle makes two attempts over the same offset, so the same
                        // job can come back twice and must count once for the batch size.
                        var returned = pageJobs
                            .Where(item => string.Equals(string.IsNullOrWhiteSpace(item.Job.Site) ? site : item.Job.Site, site, StringComparison.OrdinalIgnoreCase))
                            .Select(item => string.IsNullOrWhiteSpace(item.Job.Id)
                                ? $"{item.Job.Title}|{item.Job.Company}|{item.Job.JobUrl}"
                                : item.Job.Id)
                            .Distinct(StringComparer.Ordinal)
                            .Count();
                        var completeBatch = attempts.Any(attempt => attempt.Complete);
                        foreach (var attempt in attempts)
                        {
                            foreach (var (board, messages) in attempt.Warnings)
                                foreach (var message in messages)
                                    AddIssue(issues, new ScanIssue("warning", board, term, message));
                        }
                        foreach (var (searchId, job, complete) in pageJobs)
                        {
                            var source = string.IsNullOrWhiteSpace(job.Site) ? site : job.Site.ToLowerInvariant();
                            var externalId = ListingMapping.ExternalId(job, source);
                            var key = ListingMapping.Key(source, externalId);
                            if (!seen.Add(key)) continue;
                            newOnPage++;
                            found++;
                            Listing listing;
                            if (byKey.TryGetValue(key, out var known))
                            {
                                listing = known;
                                ListingMapping.Apply(listing, job);
                                listing.LastSeenAt = at;
                            }
                            else
                            {
                                listing = new Listing
                                {
                                    Id = Guid.NewGuid(),
                                    WorkspaceId = workspaceId,
                                    Source = source,
                                    ExternalId = externalId,
                                    Status = "new",
                                    FirstSeenAt = at,
                                    LastSeenAt = at,
                                    FirstRunId = runId,
                                };
                                ListingMapping.Apply(listing, job);
                                byKey[key] = listing;
                                existing.Add(listing);
                                // Held out of the context until the batch is finished (pages read,
                                // scored): the desk must not show a raw card that is still being
                                // completed. The batch is added right after scoring.
                                newListings.Add(new NewListing(listing, term, searchId));
                                batchNew.Add(listing);
                                unsavedBatch.Add(listing);
                                scoreRun.NewSet.Add(listing);
                                scoreRun.TermByListing[listing] = term;
                            }
                            // Complete records (read back from the saved search file) already carry
                            // the description and the company logo, so only previews are read in
                            // full. Details are read from this page's search id against the provider's
                            // recent search cache, so reading the full record costs no board request.
                            // Indeed, Glassdoor and the other boards put the company logo, rating
                            // and description only in that full record, so every listing that still
                            // lacks them is read. LinkedIn records carry no logo there; their job
                            // pages are read separately in EnrichLinkedInAsync.
                            if (!complete &&
                                (string.IsNullOrWhiteSpace(listing.Description) || string.IsNullOrWhiteSpace(listing.CompanyLogo)) &&
                                !string.IsNullOrEmpty(searchId) && !detailKeys.Contains(key))
                            {
                                pageDetails.Add((key, listing, searchId));
                            }
                        }
                        if (pageDetails.Count > 0)
                        {
                            while (pageDetails.Count > 0)
                            {
                                var detailSearchId = pageDetails[0].SearchId;
                                var batch = pageDetails
                                    .Where(item => string.Equals(item.SearchId, detailSearchId, StringComparison.Ordinal))
                                    .Take(CrawlerOptions.MaxDetailBatchSize)
                                    .ToList();
                                if (batch.Count == 0)
                                {
                                    pageDetails.RemoveAt(0);
                                    continue;
                                }
                                pageDetails.RemoveAll(item => batch.Contains(item));
                                foreach (var item in batch) detailKeys.Add(item.Key);
                                await UpdateStageAsync(
                                    db,
                                    run,
                                    $"Reading {batch.Count} listing{(batch.Count == 1 ? "" : "s")} in full",
                                    cancellationToken);
                                try
                                {
                                    var ids = batch.Select(item => item.Listing.ExternalId).Distinct().ToList();
                                    var details = await provider.GetDetailsAsync(detailSearchId, ids, cancellationToken);
                                    run.RequestsCount += (ids.Count + CrawlerOptions.MaxDetailBatchSize - 1) / CrawlerOptions.MaxDetailBatchSize;
                                    var byId = details.Jobs.ToDictionary(job => job.Id, StringComparer.OrdinalIgnoreCase);
                                    foreach (var item in batch)
                                        if (byId.TryGetValue(item.Listing.ExternalId, out var detail))
                                            ListingMapping.Apply(item.Listing, detail);
                                }
                                catch (CrawlerException error)
                                {
                                    AddIssue(issues, new ScanIssue(
                                        "warning",
                                        site,
                                        term,
                                        "Full listing text could not be read: " + error.Message));
                                    if (IsRateLimitMessage(error.Message))
                                    {
                                        MarkRateLimited(site);
                                        activeSites.RemoveAll(candidate => string.Equals(candidate, site, StringComparison.OrdinalIgnoreCase));
                                        pageDetails.Clear();
                                        break;
                                    }
                                }
                            }
                        }
                        // The direct scrapers put the card's own text preview on the listing, so a card
                        // whose title and preview name neither the search keywords nor the description
                        // is dropped before its posting page is read: the page read is the slow part.
                        DropNonMatchingPreviews(batchNew, scoreRun, existing, newListings, byKey);
                        // The batch is saved as fetched; scores, company logos and full descriptions come
                        // after the last batch, so every search page is read before any posting page.
                        if (batchNew.Count > 0)
                        {
                            await UpdateStageAsync(
                                db,
                                run,
                                $"Saving {batchNew.Count} new listing{(batchNew.Count == 1 ? "" : "s")}",
                                cancellationToken);
                            foreach (var listing in batchNew)
                            {
                                if (existing.Contains(listing)) db.Listings.Add(listing);
                            }
                        }
                        // Enough listings: end the search here and trim the feed once the duplicates
                        // are merged, so a merged copy does not eat a slot the user asked for.
                        if (resultsLimit > 0 && newListings.Count >= resultsLimit) stopSearching = true;
                        unsavedBatch.Clear();
                        var retryAfterCooldown = false;
                        string? taskError = null;
                        if (boardSkipped || !string.IsNullOrEmpty(boardMessage))
                        {
                            // The batch stopped early: say what the board answered and keep the jobs it
                            // delivered before it stopped, so the desk explains why the count is low.
                            var kept = newOnPage > 0
                                ? $" {newOnPage} job{(newOnPage == 1 ? "" : "s")} from this batch {(newOnPage == 1 ? "was" : "were")} kept."
                                : "";
                            var reason = ReadableBoardError(boardMessage) + kept + (boardSkipped ? " Skipped for the rest of this scan." : "");
                            taskError = reason;
                            ClearBoardWaitIssues(issues, site);
                            var rateLimited = RecordBoardFailure(issues, site, term, reason, skippedBoards, activeSites, boardFailures, MaxBoardFailures);
                            if (rateLimited)
                            {
                                // A refused batch is never dropped: it keeps its offset and is queued
                                // for the next pass. The board rests for its cooldown (and the pacer
                                // has already widened the gap), then the same offset is asked again
                                // until the batch comes back or the scan's search budget ends — that
                                // is what lets a large term (up to 2000 results) finish on a board
                                // that throttles instead of ending with the first 429.
                                var streak = newOnPage == 0 ? rateLimitStreak.GetValueOrDefault(site) + 1 : 0;
                                rateLimitStreak[site] = streak;
                                if (maxRateLimitRetries <= 0)
                                {
                                    // No retries configured: the cooldown is only written down for the
                                    // next scan, this run leaves the board alone instead of waiting.
                                    activeSites.RemoveAll(candidate => string.Equals(candidate, site, StringComparison.OrdinalIgnoreCase));
                                    skippedBoards.Add(site);
                                    AddIssue(issues, new ScanIssue(
                                        "error",
                                        site,
                                        term,
                                        $"{site} answered HTTP 429 and retries are switched off; leaving it alone for the rest of this scan."));
                                }
                                else if (streak >= MaxEmptyBoardPasses)
                                {
                                    // Several cooldown waits in a row brought nothing back: the exit
                                    // address is blocked beyond a normal window (measured: minutes to
                                    // hours), so the board is left alone for this run instead of
                                    // keeping the scan waiting on a queue that cannot clear. The
                                    // cooldown is saved for the next scan and the report says what
                                    // helps right now.
                                    activeSites.RemoveAll(candidate => string.Equals(candidate, site, StringComparison.OrdinalIgnoreCase));
                                    skippedBoards.Add(site);
                                    var nextWait = BackOffBoardCooldown(site, streak);
                                    ClearBoardWaitIssues(issues, site);
                                    AddIssue(issues, new ScanIssue(
                                        "error",
                                        site,
                                        term,
                                        $"{site} still answers HTTP 429 after {streak} cooldown waits, so its {term} batch stays queued for the next scan (back in {Math.Ceiling(nextWait / 60.0):0} min; pass {streak} at a {pacer.GapFor(null).TotalSeconds:0.#} s gap). A proxy in Settings → Proxy uses another exit address."));
                                }
                                else
                                {
                                    retryAfterCooldown = true;
                                    // A block that outlasts one cooldown is a real penalty on the
                                    // exit address (measured: minutes to hours), so every further
                                    // pass waits twice as long instead of poking it every minute.
                                    var wait = BackOffBoardCooldown(site, streak);
                                    var proxyHint = wait > 120 ? " A proxy in Settings → Proxy keeps large searches fast." : "";
                                    if (wait > 0)
                                        AddIssue(issues, new ScanIssue(
                                            "warning",
                                            site,
                                            term,
                                            $"{site} answered HTTP 429 (rate limited); {term} stays queued and is asked again in {Math.Ceiling(wait / 60.0):0} minute(s).{proxyHint}",
                                            RetryAt: time.GetUtcNow().AddSeconds(wait),
                                            RetrySeconds: wait));
                                    logger.LogInformation(
                                        "Scan {RunId} queued {Term} on {Board} after HTTP 429 (pass {Streak}); next try in {Wait} s at a {Gap:0.#} s gap",
                                        runId, term, site, streak, wait, pacer.GapFor(null).TotalSeconds);
                                }
                            }
                        }
                        else
                        {
                            // The board answered: its failure streak is over and the batch is reported.
                            // The slow-down notes of the retries that led here are dropped so only
                            // the final outcome of the batch stays in the report.
                            boardFailures[site] = 0;
                            rateLimitStreak[site] = 0;
                            ClearBoardWaitIssues(issues, site);
                            var batchKey = OffsetKey(term, site);
                            boardBatchJobs[batchKey] = boardBatchJobs.GetValueOrDefault(batchKey) + returned;
                            boardBatches[batchKey] = boardBatches.GetValueOrDefault(batchKey) + parallel;
                            AddBatchIssue(
                                issues,
                                site,
                                term,
                                returned,
                                asked,
                                boardBatchJobs[batchKey],
                                boardBatches[batchKey]);
                        }

                        // Where this board continues for the term. A batch that came back short while
                        // the board reported no problem means the board has no more results: the term
                        // is done. A batch that stopped early (a board error, a throttle that
                        // outlasted its retries) continues right after the records it delivered
                        // instead of jumping to the end of the term, and a rate-limited batch keeps
                        // its offset because it is asked again after the cooldown (duplicates are
                        // dropped, so nothing is collected twice).
                        int nextOffset;
                        if (retryAfterCooldown)
                            nextOffset = offset;
                        else if ((returned < asked || boardExhausted) && string.IsNullOrEmpty(boardMessage))
                            nextOffset = target;
                        else if (returned <= 0)
                            nextOffset = offset;
                        else if (completeBatch || pageSize <= CrawlerOptions.MaxPageSize)
                            // A direct scrape delivers every record it read, so what it returned is
                            // how far it got; previews are capped at 25, so only that much was read.
                            nextOffset = offset + returned;
                        else
                            nextOffset = offset + Math.Min(pageSize, Math.Max(CrawlerOptions.MaxPageSize, returned));
                        boardOffsets[OffsetKey(term, site)] = nextOffset;
                        var boardTask = TaskFor(term, site);
                        boardTask.NextOffset = nextOffset;
                        boardTask.Status = taskError is not null ? "failed" : nextOffset >= target ? "done" : "pending";
                        boardTask.LastError = taskError;
                        var countsAsTry = taskError is not null && failedThisRun.Add(OffsetKey(term, site));
                        boardTask.Attempts = taskError is null ? 0 : countsAsTry ? Math.Min(boardTask.Attempts + 1, MaxSearchTries) : boardTask.Attempts;
                        DateTimeOffset? nextAttempt = null;
                        if (taskError is not null && _rateLimitedUntil.TryGetValue(site, out var retryUntil)) nextAttempt = retryUntil;
                        boardTask.NextAttemptAt = nextAttempt;
                        boardTask.UpdatedAt = time.GetUtcNow();
                        jobsThisTerm += returned;
                        newThisTerm += newOnPage;
                        termFound[term] += newOnPage;
                        run.FoundCount = found;
                        run.NewCount = newListings.Count;
                        run.DroppedCount = scoreRun.NotMatching + scoreRun.BelowSaveScore + droppedOverLimit;
                        run.IssuesJson = WorkspaceJson.Write(issues);
                        await db.SaveChangesAsync(cancellationToken);
                    }

                    // A board still has pages for this term while its batch filled the page it
                    // asked for; the term is done once no board is left to ask.
                    var boardsLeft = activeSites.Any(candidate =>
                        !skippedBoards.Contains(candidate) &&
                        boardOffsets.GetValueOrDefault(OffsetKey(term, candidate)) < target);
                    // Overlapping terms ("C#", "C# .NET", "C# Developer") and drifting board pages
                    // repeat the same postings. After two passes in a row that add less than two
                    // fifths new listings, stop paging this term so the budget goes to fresh terms.
                    // A pass that only stopped for a 429 is not a low-yield pass: the batch is
                    // asked again after the cooldown.
                    if (jobsThisTerm > 0 && newThisTerm * 5 < jobsThisTerm * 2 && activeSites.Any(site => !IsRateLimited(site))) termLowYield[term]++;
                    else if (newThisTerm * 5 >= jobsThisTerm * 2) termLowYield[term] = 0;
                    var waitingForBoard = activeSites.Any(IsRateLimited);
                    if (!boardsLeft || (newThisTerm == 0 && !waitingForBoard) || termLowYield[term] >= LowYieldPagesBeforeStop)
                        termsDone.Add(term);
                    if (termsDone.Contains(term))
                    {
                        // The term is finished: its boards are done, except those that failed or were
                        // skipped for the rest of the scan, which a resume picks up.
                        foreach (var openTask in taskRows.Values.Where(t =>
                                     t.Term.Equals(term, StringComparison.OrdinalIgnoreCase) && t.Status != "failed"))
                        {
                            var isSkipped = skippedBoards.Contains(openTask.Board);
                            openTask.Status = isSkipped ? "failed" : "done";
                            openTask.LastError = isSkipped ? "Skipped for the rest of this scan." : null;
                            openTask.UpdatedAt = time.GetUtcNow();
                        }
                        await db.SaveChangesAsync(cancellationToken);
                    }
                    // No board is left to ask (all rate limited or repeatedly failing): end this scan.
                    if (activeSites.Count == 0) stopSearching = true;
                }
            }
            // Every search batch is fetched first. Then the listings are scored on their card text,
            // and only the survivors get their posting page and logo, in batches of the detail size.
            var fetched = newListings.Select(item => item.Listing).ToList();
            if (fetched.Count > 0)
            {
                await ScoreBatchAsync(db, run, scoreRun, fetched, existing, newListings, byKey, cancellationToken);
                var survivors = newListings.Select(item => item.Listing).ToList();
                for (var start = 0; start < survivors.Count; start += CrawlerOptions.MaxDetailBatchSize)
                {
                    var chunk = survivors.Skip(start).Take(CrawlerOptions.MaxDetailBatchSize).ToList();
                    await EnrichBatchAsync(db, run, chunk, existing, options, issues, enrichment, cancellationToken);
                    // A read that failed or ran out of allowance is not asked again inside this phase:
                    // the background polish picks those listings up after the scan.
                    enrichment.LinkedInPending.Clear();
                    foreach (var listing in chunk)
                        ListingMapping.StoreScore(listing, scorer.Score(ListingMapping.ToText(listing), scoreRun.Profile, scoreRun.Today, scoreRun.Context));
                    await db.SaveChangesAsync(cancellationToken);
                }
            }

            foreach (var term in terms) termCounts[term] = termFound.GetValueOrDefault(term);
            // The desk is full: nothing is left to resume, so the open tasks are closed.
            if (resultsLimit > 0 && newListings.Count >= resultsLimit)
            {
                foreach (var capped in taskRows.Values.Where(t => t.Status != "done"))
                {
                    capped.Status = "done";
                    capped.UpdatedAt = time.GetUtcNow();
                }
                await db.SaveChangesAsync(cancellationToken);
            }

            logger.LogInformation(
                "Scan {RunId} search finished in {Elapsed:0.#} s: {Found} found, {New} new, {Requests} requests",
                runId, (time.GetUtcNow() - started).TotalSeconds, found, newListings.Count, run.RequestsCount);

            if (scoreRun.BelowSaveScore > 0)
                AddIssue(issues, new ScanIssue(
                    "info",
                    null,
                    null,
                    $"{scoreRun.BelowSaveScore} listing{(scoreRun.BelowSaveScore == 1 ? " was" : "s were")} below the minimum save score and not saved."));
            if (scoreRun.NotMatching > 0)
                AddIssue(issues, new ScanIssue(
                    "info",
                    null,
                    null,
                    $"{scoreRun.NotMatching} listing{(scoreRun.NotMatching == 1 ? " was" : "s were")} dropped because neither the title nor the posting text mentions the search keywords or the description."));
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation(
                "Scan {RunId} scored {Count} listings in {Elapsed:0.#} s while searching",
                runId, scoreRun.Scored, (time.GetUtcNow() - settleStarted).TotalSeconds);

            // Collapse the same role posted in several cities or on several boards into the best match.
            await UpdateStageAsync(db, run, "Merging duplicate listings", cancellationToken);
            var dedupeStarted = time.GetUtcNow();
            var mergedDuplicates = await ListingMapping.DeduplicateAsync(db, workspaceId, cancellationToken);
            logger.LogInformation(
                "Scan {RunId} merged {Count} duplicate listings in {Elapsed:0.#} s",
                runId, mergedDuplicates.Count, (time.GetUtcNow() - dedupeStarted).TotalSeconds);
            if (mergedDuplicates.Count > 0)
            {
                await db.SaveChangesAsync(cancellationToken);
                foreach (var duplicate in mergedDuplicates)
                {
                    newListings.RemoveAll(item => ReferenceEquals(item.Listing, duplicate));
                    scoreRun.NewSet.Remove(duplicate);
                    scoreRun.StrongNewListings.RemoveAll(candidate => ReferenceEquals(candidate, duplicate));
                    if (!scoreRun.TermByListing.TryGetValue(duplicate, out var duplicateTerm)) continue;
                    var duplicateTermKey = SearchTermStats.Key(duplicateTerm);
                    if (duplicateTermKey.Length == 0) continue;
                    scoreRun.ScoredByTerm[duplicateTermKey] = Math.Max(0, scoreRun.ScoredByTerm.GetValueOrDefault(duplicateTermKey) - 1);
                    scoreRun.ScoreSumByTerm[duplicateTermKey] = Math.Max(0, scoreRun.ScoreSumByTerm.GetValueOrDefault(duplicateTermKey) - duplicate.Score);
                    if (scoreRun.StrongByTerm.ContainsKey(duplicateTermKey) && !duplicate.Excluded && duplicate.Eligibility != "mismatch" && duplicate.Score >= profile.MinScore)
                        scoreRun.StrongByTerm[duplicateTermKey] = Math.Max(0, scoreRun.StrongByTerm[duplicateTermKey] - 1);
                }
                AddIssue(issues, new ScanIssue(
                    "info",
                    null,
                    null,
                    $"{mergedDuplicates.Count} duplicate listing{(mergedDuplicates.Count == 1 ? " was" : "s were")} merged into the best match for the same role."));
            }

            // The desk keeps at most the number from the settings: keywords are alternatives, so two
            // of them can carry the feed past it. Trimming after the merge means a merged duplicate
            // does not take a slot away, so the desk ends up with exactly what was asked for.
            if (resultsLimit > 0 && newListings.Count > resultsLimit)
            {
                foreach (var over in newListings.Skip(resultsLimit).ToList())
                {
                    var wasStrong = scoreRun.StrongNewListings.RemoveAll(candidate => ReferenceEquals(candidate, over.Listing)) > 0;
                    if (wasStrong && scoreRun.TermByListing.TryGetValue(over.Listing, out var overTerm))
                    {
                        var overKey = SearchTermStats.Key(overTerm);
                        if (overKey.Length > 0 && scoreRun.StrongByTerm.ContainsKey(overKey))
                            scoreRun.StrongByTerm[overKey] = Math.Max(0, scoreRun.StrongByTerm[overKey] - 1);
                    }
                    DropListing(db, over.Listing, existing, newListings, byKey, scoreRun.NewSet);
                    droppedOverLimit++;
                }
            }
            if (droppedOverLimit > 0)
                AddIssue(issues, new ScanIssue(
                    "info",
                    null,
                    null,
                    $"{droppedOverLimit} listing{(droppedOverLimit == 1 ? " was" : "s were")} not kept: the scan reached the limit of {resultsLimit} results."));

            var finished = time.GetUtcNow();
            var hadErrors = issues.Any(issue => issue.Severity == "error");
            run.Status = hadErrors ? (found > 0 ? "partial" : "failed") : "completed";
            run.Error = run.Status == "failed"
                ? issues.FirstOrDefault(issue => issue.Severity == "error")?.Message ?? "The scan returned no listings."
                : null;
            run.FoundCount = found;
            run.NewCount = newListings.Count;
            run.StrongMatchCount = scoreRun.StrongNewListings.Count;
            run.DroppedCount = scoreRun.NotMatching + scoreRun.BelowSaveScore + droppedOverLimit;
            run.MergedCount = mergedDuplicates.Count;
            run.IssuesJson = WorkspaceJson.Write(issues);
            run.Stage = "done";
            run.FinishedAt = finished;
            workspace.LastScanAt = finished;
            workspace.NextScanAt = null;
            // Fold this run into the per-term performance table so the next scan reuses proven
            // terms and drops terms that keep finding nothing strong.
            var newByTerm = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in newListings)
            {
                var key = SearchTermStats.Key(item.Term);
                if (key.Length > 0) newByTerm[key] = newByTerm.GetValueOrDefault(key) + 1;
            }
            var termOutcomes = new Dictionary<string, ScanTermOutcome>(StringComparer.OrdinalIgnoreCase);
            foreach (var term in terms)
            {
                if (!termSearched.Contains(term)) continue;
                var key = SearchTermStats.Key(term);
                var outcome = new ScanTermOutcome(
                    termCounts.GetValueOrDefault(term),
                    newByTerm.GetValueOrDefault(key),
                    scoreRun.StrongByTerm.GetValueOrDefault(key),
                    scoreRun.ScoredByTerm.GetValueOrDefault(key),
                    scoreRun.ScoreSumByTerm.GetValueOrDefault(key));
                termOutcomes[key] = outcome;
                var stat = priorStats.FirstOrDefault(row => string.Equals(row.TermKey, key, StringComparison.Ordinal));
                if (stat is null)
                {
                    stat = new ScanTermStat { WorkspaceId = workspaceId, Term = term, TermKey = key };
                    db.ScanTermStats.Add(stat);
                    priorStats.Add(stat);
                }
                SearchTermStats.Apply(stat, term, outcome, finished);
            }
            if (termOutcomes.Count > 0)
                logger.LogInformation("Search term outcomes for workspace {WorkspaceId}: {Outcomes}", workspaceId,
                    string.Join(" | ", terms.Where(termSearched.Contains).Select(term =>
                    {
                        var outcome = termOutcomes[SearchTermStats.Key(term)];
                        return $"{term}: {outcome.Found} found, {outcome.Strong} strong";
                    })));
            // Auto apply is retired: scans only collect and score listings. Applications are filled in the
            // user's own browser through the AgentJob Autofill extension and submitted by the user.
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation(
                "Scan {RunId} finished as {Status} in {Elapsed:0.#} s: {Found} found, {New} new, {Strong} strong, {Requests} requests",
                runId, run.Status, (time.GetUtcNow() - started).TotalSeconds, found, newListings.Count, scoreRun.StrongNewListings.Count, run.RequestsCount);
            _ = LearnSearchSkillAsync(workspace, profile, options, keywords, terms, termOutcomes, issues, scoreRun.StrongNewListings.Count, found, skillContext);
        }
        catch (OperationCanceledException)
        {
            // The counts saved with the last page stay; FinishCancelledAsync records the stop.
            KeepUnsavedBatch(db, unsavedBatch);
            try { await ScorePendingListingsAsync(db, workspace, run); }
            catch (Exception scoreError) { logger.LogDebug(scoreError, "Could not score the listings of the stopped scan {RunId}", runId); }
            await FinishCancelledAsync(db, workspace, run, issues, started);
        }
        catch (Exception error)
        {
            if (error is not ScanSetupException) logger.LogWarning(error, "Scan {RunId} failed", runId);
            var message = error is ScanSetupException ? error.Message : "The scan failed: " + error.Message;
            KeepUnsavedBatch(db, unsavedBatch);
            try { await ScorePendingListingsAsync(db, workspace, run); }
            catch (Exception scoreError) { logger.LogDebug(scoreError, "Could not score the listings of the failed scan {RunId}", runId); }
            await FinishFailedAsync(db, workspace, run, issues, started, message);
        }
        finally
        {
            await PersistBoardCooldownsAsync();
            await PersistLinkedInPageGapAsync();
        }
    }

    /// <summary>
    /// Hands the batch a stopped or failed scan was completing to the context, so the listings it
    /// already found are saved instead of being lost with the run.
    /// </summary>
    private static void KeepUnsavedBatch(AgentJobDb db, List<Listing> unsavedBatch)
    {
        foreach (var listing in unsavedBatch)
        {
            if (db.Entry(listing).State != EntityState.Detached) continue;
            db.Listings.Add(listing);
        }
        unsavedBatch.Clear();
    }

    /// <summary>
    /// The words a searched listing has to mention in its title or posting text to count as a
    /// match for what the user asked for: every typed search keyword plus the role phrases and
    /// skill names out of the "describe the job you want" box.
    /// </summary>
    private static List<string> ScoreKeywords(IReadOnlyList<string> terms, string? description)
    {
        var result = new List<string>();
        foreach (var term in terms)
        {
            var cleaned = term?.Trim() ?? "";
            if (cleaned.Length > 0 && !result.Contains(cleaned, StringComparer.OrdinalIgnoreCase)) result.Add(cleaned);
        }
        foreach (var keyword in SearchQueryPlanner.KeywordsFromDescription(description))
            if (keyword.Length > 0 && !result.Contains(keyword, StringComparer.OrdinalIgnoreCase)) result.Add(keyword);
        return result;
    }

    /// <summary>
    /// The search terms of a workspace: the typed keywords one by one, with the description
    /// keywords as fallback when the keyword box is empty and roles/goal as the last resort.
    /// Nothing is planned, translated or AI-expanded on top.
    /// </summary>
    public static List<string> ResolveTerms(Workspace workspace, SearchProfile profile, SourceOptions options)
    {
        var terms = SearchQueryPlanner.SplitKeywords(options.Terms.Take(SourceOptions.MaxTerms));
        if (terms.Count == 0) terms = SearchQueryPlanner.KeywordsFromDescription(options.Description);
        if (terms.Count == 0) terms = SearchQueryPlanner.ResolveKeywords(workspace.Goal, [], profile.Roles);
        return terms.Take(SourceOptions.MaxTerms).ToList();
    }

    /// <summary>
    /// Preview of the search terms a scan would use, so the workspace dialog can turn a free-text
    /// "describe the job you want" paragraph into keywords and AI-suggested queries before saving.
    /// With <see cref="SuggestSearchTermsRequest.Exclude"/> set the same input is read as
    /// "describe what you don't want" and the response lists exclusion keywords instead.
    /// </summary>
    public async Task<SuggestSearchTermsResponseDto> PreviewSearchTermsAsync(
        Guid? workspaceId,
        SuggestSearchTermsRequest request,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        Workspace? workspace = null;
        if (workspaceId is { } id)
        {
            workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, cancellationToken)
                ?? throw new NotFoundException("Workspace not found.");
        }
        var profile = WorkspaceJson.ReadProfile(workspace?.ProfileJson);
        var options = WorkspaceJson.ReadSourceOptions(workspace?.SourceOptionsJson);
        var country = !string.IsNullOrWhiteSpace(request.Country) ? request.Country!.Trim() : profile.Country;
        var location = !string.IsNullOrWhiteSpace(request.Location)
            ? request.Location!.Trim()
            : options.ResolveLocation(profile);
        var skillContext = SearchSkills.Resolve(options.Boards);
        var cvText = !string.IsNullOrWhiteSpace(request.ResumeText)
            ? WorkspaceResume.Clean(request.ResumeText)
            : WorkspaceResume.ForAi(workspace);

        if (request.Exclude)
        {
            var excludeText = (request.Description ?? profile.ExcludeDescription ?? "").Trim();
            var deterministic = SearchQueryPlanner.ExcludeKeywordsFromDescription(excludeText);
            IReadOnlyList<string> suggested = deterministic;
            var aiUsed = false;
            if (assistant is not null && excludeText.Length > 0)
            {
                var extra = await assistant.SuggestExcludeKeywordsAsync(excludeText, location ?? "", country, cancellationToken);
                var merged = deterministic.Concat(extra).Distinct(StringComparer.OrdinalIgnoreCase).Take(SourceOptions.MaxTerms).ToList();
                aiUsed = merged.Count > deterministic.Count;
                suggested = merged;
            }
            return new SuggestSearchTermsResponseDto(deterministic, suggested, aiUsed);
        }

        var description = (request.Description ?? options.Description ?? "").Trim();
        var plan = SearchQueryPlanner.Build(
            workspace?.Goal,
            options.Terms,
            profile.Roles,
            location,
            country,
            cvText,
            description);
        var aiTerms = await SuggestSearchTermsAsync(
            assistant, cvText, profile, plan.Keywords, options.Boards, location, country, skillContext, [], [], cancellationToken, description);
        var terms = SearchQueryPlanner.Compose(plan.Primary, aiTerms, plan.Expansions, SourceOptions.MaxTerms).ToList();
        return new SuggestSearchTermsResponseDto(plan.Keywords, terms, aiTerms.Count > 0);
    }

    /// <summary>
    /// Drafts the free-text search brief from the workspace CV and profile for the settings dialog:
    /// "describe the job you want", or "describe what you don't want" when the request asks for the
    /// exclusion box. The AI assistant writes it when enabled; otherwise (or when the reply is
    /// unusable) a deterministic paragraph is assembled from the profile and CV skills.
    /// </summary>
    public async Task<DraftDescriptionResponseDto> DraftDescriptionAsync(
        Guid? workspaceId,
        DraftDescriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        Workspace? workspace = null;
        if (workspaceId is { } id)
        {
            workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, cancellationToken)
                ?? throw new NotFoundException("Workspace not found.");
        }
        var profile = WorkspaceJson.ReadProfile(workspace?.ProfileJson);
        var options = WorkspaceJson.ReadSourceOptions(workspace?.SourceOptionsJson);
        var country = !string.IsNullOrWhiteSpace(request.Country) ? request.Country!.Trim() : profile.Country;
        var location = !string.IsNullOrWhiteSpace(request.Location)
            ? request.Location!.Trim()
            : options.ResolveLocation(profile) ?? "";
        var cvText = !string.IsNullOrWhiteSpace(request.ResumeText)
            ? WorkspaceResume.Clean(request.ResumeText)
            : WorkspaceResume.ForAi(workspace);
        var current = (request.Description ?? "").Trim();
        var want = (request.WantDescription ?? options.Description ?? "").Trim();
        // The dialog may send unsaved box values: draft from the live filters, not only what was saved.
        var liveTerms = request.Terms is { Count: > 0 } ? request.Terms : options.Terms;
        var liveBoards = request.Boards is { Count: > 0 } ? request.Boards : options.Boards;
        var liveExcludeDescription = request.ExcludeDescription ?? profile.ExcludeDescription;
        var liveSeniority = !string.IsNullOrWhiteSpace(request.Seniority) ? request.Seniority!.Trim() : profile.Seniority;
        var liveWorkModes = request.WorkModes is { Count: > 0 } ? request.WorkModes : profile.WorkModes;
        // Ground the brief in what the desk actually searches and scores so the "Match skills"
        // box (title match, job skills, search keywords) lines up with the drafted text.
        var keywords = SearchQueryPlanner.IntentKeywords(workspace?.Goal, liveTerms, profile.Roles, description: want);
        var exclusions = (request.ExcludeKeywords ?? profile.ExcludeKeywords)
            .Concat(SearchQueryPlanner.ExcludeKeywordsFromDescription(liveExcludeDescription))
            .Where(keyword => !string.IsNullOrWhiteSpace(keyword))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        IReadOnlyList<string> topTitles = [];
        if (workspace is not null)
        {
            var titles = await db.Listings.AsNoTracking()
                .Where(listing => listing.WorkspaceId == workspace.Id && !listing.Excluded && listing.Score > 0)
                .OrderByDescending(listing => listing.Score)
                .Take(40)
                .Select(listing => new { listing.Title, listing.Company })
                .ToListAsync(cancellationToken);
            topTitles = titles
                .Select(row => row.Title.Trim())
                .Where(title => title.Length is > 2 and <= 120)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(10)
                .ToList();
        }
        var search = new SearchBriefContext(
            keywords,
            SearchSkills.ResolveNames(liveBoards),
            location,
            request.HoursOld ?? options.HoursOld,
            request.RemoteOnly ?? options.RemoteOnly,
            request.JobType ?? options.JobType,
            exclusions,
            topTitles);

        string? drafted = null;
        if (assistant is not null && (cvText.Length > 0 || profile.Roles.Count > 0 || profile.Skills.Count > 0))
        {
            try
            {
                drafted = await assistant.DraftSearchDescriptionAsync(
                    cvText,
                    profile.Roles,
                    profile.Skills,
                    liveSeniority,
                    location,
                    country,
                    liveWorkModes,
                    profile.MinSalary is { } salary ? (int)Math.Round(salary) : null,
                    profile.Currency,
                    current,
                    request.Exclude ? want : "",
                    request.Exclude,
                    search,
                    cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                drafted = null;
            }
        }
        if (!string.IsNullOrWhiteSpace(drafted))
            return new DraftDescriptionResponseDto(drafted.Trim(), true);

        var fallback = request.Exclude
            ? SearchBriefDraft.Exclude(profile, options, cvText, location)
            : SearchBriefDraft.Want(profile, options, cvText, location);
        if (fallback.Length == 0)
            throw new ValidationProblemException("Paste your resume text in the workspace settings first so a description can be drafted.");
        return new DraftDescriptionResponseDto(fallback, false);
    }

    /// <summary>Asks the AI assistant for extra search terms; any failure leaves the deterministic plan untouched.</summary>
    private static async Task<IReadOnlyList<string>> SuggestSearchTermsAsync(
        AiAssistantService? assistant,
        string? cvText,
        SearchProfile profile,
        IReadOnlyList<string> keywords,
        IReadOnlyList<string> boards,
        string? location,
        string country,
        string skillContext,
        IReadOnlyList<string> provenTerms,
        IReadOnlyList<string> avoidedTerms,
        CancellationToken cancellationToken,
        string description = "")
    {
        if (assistant is null || (keywords.Count == 0 && string.IsNullOrWhiteSpace(description))) return [];
        try
        {
            return await assistant.SuggestSearchTermsAsync(
                keywords,
                profile.Roles,
                profile.Skills,
                cvText ?? "",
                location ?? "",
                country,
                boards,
                skillContext,
                provenTerms,
                avoidedTerms,
                cancellationToken,
                description);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return [];
        }
    }

    /// <summary>
    /// Feeds the finished scan back into the search skill library: the AI turns which query
    /// wording found results and which boards blocked us into lessons for the generic skill.
    /// Best effort only; a failure never affects the scan result.
    /// </summary>
    private async Task LearnSearchSkillAsync(
        Workspace workspace,
        SearchProfile profile,
        SourceOptions options,
        IReadOnlyList<string> keywords,
        IReadOnlyList<string> terms,
        IReadOnlyDictionary<string, ScanTermOutcome> termOutcomes,
        IReadOnlyList<ScanIssue> issues,
        int strongMatches,
        int found,
        string skillContext)
    {
        if (assistant is null || terms.Count == 0) return;
        // Only learn from runs that actually matched something good; a run that found nothing
        // strong (for example because descriptions were capped) would teach the wrong lesson.
        if (strongMatches == 0) return;
        try
        {
            var summary = new StringBuilder();
            summary.AppendLine($"Listings found: {found}; strong new matches: {strongMatches}");
            summary.AppendLine("Listings per query (found, strong matches):");
            foreach (var term in terms)
            {
                var outcome = termOutcomes.GetValueOrDefault(SearchTermStats.Key(term));
                if (outcome is null) continue;
                var average = outcome.Scored > 0 ? (double)outcome.ScoreSum / outcome.Scored : 0;
                summary.AppendLine($"- {term} = found {outcome.Found}, strong {outcome.Strong}, average score {average:0}");
            }
            if (issues.Count > 0)
            {
                summary.AppendLine("Issues:");
                foreach (var issue in issues.Take(15))
                    summary.AppendLine($"- {issue.Severity} {issue.Board}: {issue.Message}");
            }
            var lessons = await assistant.LearnSearchLessonsAsync(
                string.Join(", ", keywords),
                options.ResolveLocation(profile) ?? "",
                profile.Country,
                options.Boards,
                summary.ToString(),
                skillContext,
                CancellationToken.None);
            if (lessons.Count == 0) return;
            var appended = SearchSkills.AppendGenericLessons(lessons);
            if (appended > 0)
                logger.LogInformation("Search skill learned {Count} lesson(s) for workspace {WorkspaceId}", appended, workspace.Id);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning(error, "Search skill learning failed for workspace {WorkspaceId}", workspace.Id);
        }
    }

    /// <summary>
    /// Removes every listing of a workspace together with the rows that point at them
    /// (application attempts and their questions, batch items, contacts), so a new scan can
    /// rebuild the feed from scratch without leaving dangling references.
    /// </summary>
    private static async Task<int> ClearListingsAsync(AgentJobDb db, Guid workspaceId, CancellationToken cancellationToken)
    {
        var listingIds = db.Listings.Where(l => l.WorkspaceId == workspaceId).Select(l => l.Id);
        await db.ApplicationQuestions
            .Where(q => listingIds.Contains(q.ListingId) || db.ApplicationAttempts.Any(a => a.Id == q.AttemptId && a.WorkspaceId == workspaceId))
            .ExecuteDeleteAsync(cancellationToken);
        await db.ApplicationBatchItems
            .Where(i => listingIds.Contains(i.ListingId) || db.ApplicationBatches.Any(b => b.Id == i.BatchId && b.WorkspaceId == workspaceId))
            .ExecuteDeleteAsync(cancellationToken);
        await db.ApplicationBatches.Where(b => b.WorkspaceId == workspaceId).ExecuteDeleteAsync(cancellationToken);
        await db.ApplicationAttempts.Where(a => a.WorkspaceId == workspaceId || listingIds.Contains(a.ListingId))
            .ExecuteDeleteAsync(cancellationToken);
        await db.Contacts.Where(c => c.WorkspaceId == workspaceId || listingIds.Contains(c.ListingId))
            .ExecuteDeleteAsync(cancellationToken);
        return await db.Listings.Where(l => l.WorkspaceId == workspaceId).ExecuteDeleteAsync(cancellationToken);
    }

    private static void AddIssue(List<ScanIssue> issues, ScanIssue issue)
    {
        if (!issues.Contains(issue)) issues.Add(issue);
    }

    /// <summary>
    /// Drops the countdown rows of a board. A board has at most one wait row at a time: the retry
    /// pause of a batch, the cooldown between two batches and the "pausing, then continuing" note
    /// describe the same wait, and an older one would keep counting down after the board moved on.
    /// </summary>
    private static void ClearBoardWaitIssues(List<ScanIssue> issues, string board) =>
        issues.RemoveAll(issue =>
            issue.Severity == "warning" &&
            issue.RetryAt is not null &&
            string.Equals(issue.Board, board, StringComparison.OrdinalIgnoreCase));

    /// <summary>Copies the issues into the run row, so the desk can show batches while the scan runs.</summary>
    private static void PersistIssues(AgentJobDb db, ScanRun run, List<ScanIssue> issues) =>
        run.IssuesJson = WorkspaceJson.Write(issues);

    /// <summary>
    /// Fetches one batch of a term. Every board is asked one call at a time: a board rate-limits
    /// per exit address, so a second call in flight only burns the quota faster and gets the
    /// address refused sooner.
    /// </summary>
    private static async Task<List<CrawlerSearchResponse>> SearchBatchAsync(
        ICrawlerSearchProvider provider,
        CrawlerSearchRequest request,
        CancellationToken cancellationToken) =>
        [await provider.SearchAsync(request, cancellationToken)];

    /// <summary>Distinct jobs one board call delivered for the site (a page can repeat a posting).</summary>
    private static int BoardJobCount(CrawlerSearchResponse page, string site) =>
        page.Jobs
            .Where(job => string.Equals(string.IsNullOrWhiteSpace(job.Site) ? site : job.Site, site, StringComparison.OrdinalIgnoreCase))
            .Select(job => string.IsNullOrEmpty(job.Id) ? job.JobUrl : job.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

    /// <summary>
    /// Distinct jobs a board already delivered in this batch (across the attempts so far), so a
    /// rate-limit pause can say how much of the batch is safe.
    /// </summary>
    private static int KeptJobs(List<CrawlerSearchResponse> attempts, string site) =>
        attempts
            .SelectMany(attempt => attempt.Jobs)
            .Where(job => string.Equals(string.IsNullOrWhiteSpace(job.Site) ? site : job.Site, site, StringComparison.OrdinalIgnoreCase))
            .Select(job => string.IsNullOrEmpty(job.Id) ? job.JobUrl : job.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

    /// <summary>
    /// The green box of one finished board batch: what the provider delivered and, when it stayed
    /// below the request, the reason that applies (board limit or the LinkedIn batch cap).
    /// </summary>
    /// <summary>
    /// One success row per board and term. LinkedIn is read in small batches so the desk fills
    /// while the scan runs, so the row carries the running total instead of one row per batch.
    /// </summary>
    private static void AddBatchIssue(List<ScanIssue> issues, string board, string term, int returned, int asked, int total, int batches)
    {
        issues.RemoveAll(issue =>
            issue.Severity == "success" &&
            string.Equals(issue.Board, board, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(issue.Term, term, StringComparison.OrdinalIgnoreCase));
        var jobs = $"{returned} job{(returned == 1 ? "" : "s")}";
        var message = batches > 1
            ? $"{total} job{(total == 1 ? "" : "s")} returned in {batches} batches."
            : returned >= asked
                ? $"{jobs} returned."
                : $"{jobs} returned of {asked} requested.";
        AddIssue(issues, new ScanIssue("success", board, term, message));
    }

    private static bool IsRateLimitMessage(string? message) =>
        !string.IsNullOrWhiteSpace(message) &&
        (message.Contains("429", StringComparison.Ordinal) ||
         message.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("too many requests", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("blocked", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A throttled board does not always answer HTTP 429: it stalls the page read until the
    /// crawler times out. That is the same rate limit, so it takes the same cooldown and the same batch is
    /// asked again afterwards instead of the board being dropped for the rest of the scan.
    /// </summary>
    private static bool IsThrottleMessage(string? message) =>
        IsRateLimitMessage(message) ||
        (!string.IsNullOrWhiteSpace(message) &&
         (message.Contains("did not answer in time", StringComparison.OrdinalIgnoreCase) ||
          message.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
          message.Contains("timeout", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Crawler errors can carry a transport traceback line. Keep only what explains the
    /// failure to the user: a dead proxy, a rate limit, a timeout or a plain connection failure.
    /// </summary>
    private static string ReadableBoardError(string? message)
    {
        var text = (message ?? "").Trim();
        if (text.Length == 0) return "The board did not answer.";
        if (text.Contains("ProxyError", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Unable to connect to proxy", StringComparison.OrdinalIgnoreCase))
            return "The proxy did not answer, so the board could not be reached.";
        if (IsRateLimitMessage(text))
        {
            // A 403 carries a bot wall (Glassdoor's "Security" check) while a 429 is a rate limit:
            // the report keeps the code the board actually answered.
            var code = StatusCodeIn(text);
            if (code == 403) return "HTTP 403: the board refused the request (bot wall).";
            // LinkedIn's 999 is its block code for a flagged exit address or a replayed bot-check cookie.
            if (code == 999) return "HTTP 999: LinkedIn blocked this exit address (bot check — use a proxy).";
            return "HTTP 429: the board blocked the request (rate limit).";
        }
        if (text.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Timeout", StringComparison.OrdinalIgnoreCase))
            return "The board did not answer in time.";
        if (text.Contains("Max retries exceeded", StringComparison.OrdinalIgnoreCase))
            return "The board could not be reached (connection failed).";
        return text.Length <= 220 ? text : text[..220] + "…";
    }

    /// <summary>The HTTP status a crawler message names, if any ("response status code 403").</summary>
    private static int StatusCodeIn(string text)
    {
        var match = Regex.Match(
            text,
            @"(?:status code|HTTP)\s*(\d{3})",
            RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups[1].Value, out var code) ? code : 0;
    }

    /// <summary>
    /// Records one board error. A rate limit starts the cooldown and the board stays in the run:
    /// the scan pauses and asks the same batch again once the cooldown is over. Any other error
    /// drops the board for this term only, so the next term retries it until it fails
    /// <paramref name="maxFailures"/> times in a row. Returns true when the error was a rate limit.
    /// </summary>
    private bool RecordBoardFailure(
        List<ScanIssue> issues,
        string board,
        string term,
        string message,
        HashSet<string> skippedBoards,
        List<string> activeSites,
        Dictionary<string, int> boardFailures,
        int maxFailures)
    {
        // A batch that is asked again after a cooldown reports the same refusal every pass: keep
        // one row per board and term instead of stacking the identical errors of each pass.
        issues.RemoveAll(issue =>
            issue.Severity == "error" &&
            string.Equals(issue.Board, board, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(issue.Term, term, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(issue.Message, message, StringComparison.Ordinal));
        AddIssue(issues, new ScanIssue("error", board, term, message));
        // Only a board that actually rate limits is put on a cooldown. Indeed has no rate limit,
        // so a 429-shaped answer there (a region block, a dead proxy) is a plain board failure:
        // the board is skipped for the term and the next scan asks it again right away instead of
        // waiting out a cooldown that cannot fix the reason.
        if (IsThrottleMessage(message) && BoardStrategy.For(board).WaitsOutRateLimits)
        {
            MarkRateLimited(board);
            if (!IsRateLimited(board))
            {
                // No cooldown configured: a throttled or stalled read counts as a transient
                // failure, so the board is skipped for this term only and asked again on the
                // next one, like any other board error.
                skippedBoards.Add(board);
                var throttled = boardFailures.GetValueOrDefault(board) + 1;
                boardFailures[board] = throttled;
                if (throttled >= maxFailures)
                    activeSites.RemoveAll(site => string.Equals(site, board, StringComparison.OrdinalIgnoreCase));
                return false;
            }
            return true;
        }
        skippedBoards.Add(board);
        var failures = boardFailures.GetValueOrDefault(board) + 1;
        boardFailures[board] = failures;
        if (failures >= maxFailures)
            activeSites.RemoveAll(site => string.Equals(site, board, StringComparison.OrdinalIgnoreCase));
        return false;
    }

    /// <summary>
    /// Waits until a rate-limited board's cooldown is over. The desk shows the countdown, the
    /// user can cut the wait short ("retry now") or drop the board for the run (skip).
    /// </summary>
    private async Task WaitForBoardCooldownAsync(
        AgentJobDb db,
        ScanRun run,
        string term,
        string board,
        DateTimeOffset until,
        List<ScanIssue> issues,
        CancellationToken cancellationToken)
    {
        var wait = until - time.GetUtcNow();
        if (wait <= TimeSpan.Zero) return;
        var seconds = Math.Max(1, (int)Math.Round(wait.TotalSeconds));
        ClearBoardWaitIssues(issues, board);
        AddIssue(issues, new ScanIssue(
            "warning",
            board,
            term,
            $"{board} is cooling down after HTTP 429; continuing with {term} in {Math.Ceiling(wait.TotalMinutes):0} min.",
            RetryAt: until,
            RetrySeconds: seconds));
        run.IssuesJson = WorkspaceJson.Write(issues);
        await UpdateStageAsync(db, run, $"Waiting for {board} cooldown before {term}", cancellationToken);
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _retrySignals[run.WorkspaceId] = signal;
        try
        {
            // A skipped board does not wait: its countdown row leaves the ribbon right away.
            if (!IsBoardSkipped(run.WorkspaceId, board))
            {
                using var delaySource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                await Task.WhenAny(Task.Delay(wait, delaySource.Token), signal.Task);
                await delaySource.CancelAsync();
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            _retrySignals.TryRemove(new KeyValuePair<Guid, TaskCompletionSource>(run.WorkspaceId, signal));
        }
        // The wait is over: the countdown row leaves the ribbon so the desk does not keep counting
        // down for a board that is being searched again right now.
        ClearBoardWaitIssues(issues, board);
        run.IssuesJson = WorkspaceJson.Write(issues);
        try { await db.SaveChangesAsync(cancellationToken); } catch (OperationCanceledException) { /* stopping */ }
    }

    /// <summary>Splits a crawler error ("linkedin: reason; indeed: reason") into per-board reasons.</summary>
    private static List<(string Board, string Message)> ParseBoardErrors(string? message, IReadOnlyList<string> boards)
    {
        var result = new List<(string Board, string Message)>();
        if (string.IsNullOrWhiteSpace(message)) return result;
        foreach (var part in message.Split("; ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = part.IndexOf(':');
            if (colon <= 0) continue;
            var board = boards.FirstOrDefault(site => string.Equals(site, part[..colon].Trim(), StringComparison.OrdinalIgnoreCase));
            if (board is null) continue;
            result.Add((board, part[(colon + 1)..].Trim()));
        }
        if (result.Count > 0) return result;
        if (boards.Count == 0) result.Add(("crawler", message));
        else foreach (var board in boards) result.Add((board, message));
        return result;
    }

    private void MarkRateLimited(string board)
    {
        var minutes = crawlerOptions?.Value.RateLimitCooldownMinutes ?? 0;
        if (minutes > 0)
            _rateLimitedUntil[board] = time.GetUtcNow().AddMinutes(minutes);
    }

    /// <summary>
    /// Grows the board cooldown with every refused pass that delivered nothing: the configured
    /// cooldown (a minute for LinkedIn, the same number jobspy documents) doubles per pass up to
    /// 15 minutes, so a short block is waited out quickly while a real penalty on the exit address
    /// is not poked every minute. The cap keeps the wait bounded: the next probe after a long
    /// block is at most 15 minutes away. Returns the wait in seconds.
    /// </summary>
    private int BackOffBoardCooldown(string board, int streak)
    {
        var minutes = crawlerOptions?.Value.RateLimitCooldownMinutes ?? 0;
        if (minutes <= 0) return 0;
        var scaled = minutes * Math.Pow(2, Math.Clamp(streak - 1, 0, 6));
        var wait = TimeSpan.FromMinutes(Math.Min(MaxCooldownMinutes, scaled));
        var until = time.GetUtcNow() + wait;
        if (!_rateLimitedUntil.TryGetValue(board, out var known) || until > known) _rateLimitedUntil[board] = until;
        return (int)Math.Ceiling(wait.TotalSeconds);
    }

    private const string BoardCooldownKey = "BoardCooldowns";

    /// <summary>Longest a refused board rests before the queued batch asks it again.</summary>
    private const int MaxCooldownMinutes = 15;

    /// <summary>
    /// Cooldown waits a board gets in a row without delivering a batch: after this many the exit
    /// address is treated as blocked for the run and the queued batch waits for the next scan.
    /// </summary>
    private const int MaxEmptyBoardPasses = 3;

    /// <summary>Cooldowns an earlier scan (or the app run before this one) wrote down.</summary>
    private static async Task<Dictionary<string, DateTimeOffset>> ReadBoardCooldownsAsync(
        AgentJobDb db,
        CancellationToken cancellationToken)
    {
        var row = await db.AppSettings.AsNoTracking().FirstOrDefaultAsync(setting => setting.Key == BoardCooldownKey, cancellationToken);
        if (string.IsNullOrWhiteSpace(row?.Value)) return [];
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(row.Value, WorkspaceJson.Options) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Keeps the 429 cooldown across app restarts so the next scan does not hit a blocked board.</summary>
    private async Task PersistBoardCooldownsAsync()
    {
        try
        {
            var now = time.GetUtcNow();
            var active = _rateLimitedUntil.Where(pair => pair.Value > now).ToDictionary(pair => pair.Key, pair => pair.Value);
            await using var db = await dbFactory.CreateDbContextAsync();
            var row = await db.AppSettings.FirstOrDefaultAsync(setting => setting.Key == BoardCooldownKey);
            if (row is null)
            {
                if (active.Count == 0) return;
                db.AppSettings.Add(new AppSetting { Key = BoardCooldownKey, Value = WorkspaceJson.Write(active) });
            }
            else
            {
                row.Value = active.Count == 0 ? "" : WorkspaceJson.Write(active);
            }
            await db.SaveChangesAsync();
        }
        catch (Exception error)
        {
            logger.LogDebug(error, "Could not save the board cooldown");
        }
    }

    private const string LinkedInPageGapKey = "LinkedInPageGapMilliseconds";

    /// <summary>
    /// The gap the LinkedIn page pacer settled on in an earlier run: a scan started right after a
    /// block begins at that slower pace instead of walking into the wall at the configured one.
    /// </summary>
    private async Task RestoreLinkedInPageGapAsync(AgentJobDb db, CancellationToken cancellationToken)
    {
        var row = await db.AppSettings.AsNoTracking()
            .FirstOrDefaultAsync(setting => setting.Key == LinkedInPageGapKey, cancellationToken);
        if (!int.TryParse(row?.Value, out var milliseconds) || milliseconds <= 0) return;
        pacer.Restore(TimeSpan.FromMilliseconds(milliseconds));
    }

    /// <summary>Keeps the learned LinkedIn page gap across app restarts.</summary>
    private async Task PersistLinkedInPageGapAsync()
    {
        try
        {
            var gap = (int)pacer.Gap.TotalMilliseconds;
            await using var db = await dbFactory.CreateDbContextAsync();
            var row = await db.AppSettings.FirstOrDefaultAsync(setting => setting.Key == LinkedInPageGapKey);
            var value = gap.ToString();
            if (row is null)
            {
                if (gap <= 0) return;
                db.AppSettings.Add(new AppSetting { Key = LinkedInPageGapKey, Value = value });
            }
            else
            {
                row.Value = value;
            }
            await db.SaveChangesAsync();
        }
        catch (Exception error)
        {
            logger.LogDebug(error, "Could not save the LinkedIn page gap");
        }
    }

    /// <summary>True while a board that answered HTTP 429 is being left alone.</summary>
    private bool IsRateLimited(string board) =>
        _rateLimitedUntil.TryGetValue(board, out var until) && until > time.GetUtcNow();
    /// <summary>
    /// Pauses before asking a rate-limited board again. LinkedIn answers HTTP 429 for a burst of
    /// page reads and recovers within about a minute without a proxy, so the pause grows with
    /// every retry and the desk is told about the wait right away. Returns true when the user
    /// skipped the board instead of waiting, so the caller drops it for the rest of the run.
    /// </summary>
    private async Task<bool> PauseForRateLimitAsync(
        AgentJobDb db,
        ScanRun run,
        string term,
        string board,
        int attempt,
        int maxRetries,
        TimeSpan baseDelay,
        List<ScanIssue> issues,
        int keptJobs,
        CancellationToken cancellationToken)
    {
        // The pause grows with every retry (30 s, then 60 s, then 120 s), matching what the
        // jobspy project documents for LinkedIn's short rate limits.
        var wait = TimeSpan.FromTicks(baseDelay.Ticks * (1L << Math.Clamp(attempt - 1, 0, 6)));
        // The retry time travels with the issue so the desk can count down to it; the jobs the
        // board already delivered come along so the pause says how much of the batch survived.
        var kept = keptJobs > 0
            ? $" {keptJobs} job{(keptJobs == 1 ? "" : "s")} from the batch kept."
            : "";
        ClearBoardWaitIssues(issues, board);
        AddIssue(issues, new ScanIssue(
            "warning",
            board,
            term,
            $"{board} asked us to slow down (HTTP 429). Waiting {wait.TotalSeconds:0} s before retry {attempt} of {maxRetries}.{kept}",
            RetryAt: time.GetUtcNow() + wait,
            RetrySeconds: Math.Max(1, (int)Math.Round(wait.TotalSeconds))));
        run.IssuesJson = WorkspaceJson.Write(issues);
        await UpdateStageAsync(
            db,
            run,
            $"Waiting for {board} to slow down before retrying {term} (attempt {attempt + 1})",
            cancellationToken);
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _retrySignals[run.WorkspaceId] = signal;
        try
        {
            if (IsBoardSkipped(run.WorkspaceId, board)) return true;
            if (wait > TimeSpan.Zero)
            {
                using var delaySource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                await Task.WhenAny(Task.Delay(wait, delaySource.Token), signal.Task);
                await delaySource.CancelAsync();
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            _retrySignals.TryRemove(new KeyValuePair<Guid, TaskCompletionSource>(run.WorkspaceId, signal));
        }
        // The pause is over: the countdown row leaves the ribbon while the batch is asked again.
        ClearBoardWaitIssues(issues, board);
        run.IssuesJson = WorkspaceJson.Write(issues);
        try { await db.SaveChangesAsync(cancellationToken); } catch (OperationCanceledException) { /* stopping */ }
        return IsBoardSkipped(run.WorkspaceId, board);
    }

    /// <summary>
    /// Completes one batch as soon as it arrives: reads its LinkedIn job pages (company picture,
    /// full description, posting age, applicants), fills in the company logo, replaces run-on
    /// board descriptions with the posting's own structured text and scores it. So a card is
    /// finished while the scan is still searching instead of after the whole run.
    /// </summary>
    private async Task EnrichBatchAsync(
        AgentJobDb db,
        ScanRun? run,
        IReadOnlyList<Listing> batch,
        IReadOnlyList<Listing> existing,
        SourceOptions options,
        List<ScanIssue> issues,
        BatchEnrichment enrichment,
        CancellationToken cancellationToken,
        bool patient = false,
        TimeSpan? patientWindow = null)
    {
        if (batch.Count == 0) return;

        // The Apply button leaves the job board: for listings whose board record carries no apply
        // link, find the employer's own posting page. The lookup reads employer sites and careers
        // pages (not the boards), so it starts right away and runs alongside the LinkedIn page
        // reads of the batch: the two slow steps wait on different hosts instead of in turn, and
        // a listing arrives at the desk with its Apply link already stored. Any listing the shared
        // budget could not reach is picked up by the background polish.
        // The lookup of a live batch gets a short allowance: a web search and a few page reads per
        // listing would otherwise hold the search up for minutes. What it does not reach is filled
        // in by the background polish right after the scan.
        Task<int>? applyTask = null;
        if (applyUrls is not null)
        {
            var applyBudget = run is null || patient
                ? enrichment.ApplyPages
                : new LookupBudget(
                    Math.Min(enrichment.ApplyPages.Limit, ScanApplyRequests),
                    TimeSpan.FromSeconds(Math.Min(
                        ScanApplySeconds,
                        Math.Max(1, crawlerOptions?.Value.ApplyPageBudgetSeconds ?? ScanApplySeconds))),
                    time);
            applyTask = applyUrls.FillAsync(batch, applyBudget, cancellationToken);
        }

        try
        {
            // LinkedIn previews carry no company logo and no description: read the public job pages of
            // this batch (and of earlier batches the page allowance left over) before scoring so the
            // text improves the score.
            if (linkedInPages is not null &&
                (batch.Any(IsLinkedIn) || enrichment.LinkedInPending.Count > 0))
            {
                enrichment.LinkedInPending.RemoveAll(listing => !existing.Contains(listing));
                var pages = new LookupBudget(
                    Math.Max(0, options.MaxDetailsPerRun),
                    // The polish pauses through rate limits, so its page allowance has to outlast them.
                    patient
                        ? patientWindow ?? PolishWindow
                        : TimeSpan.FromSeconds(Math.Max(0, crawlerOptions?.Value.LinkedInPageBudgetSeconds ?? 0)),
                    time);
                await EnrichLinkedInAsync(db, run, batch, options, issues, enrichment, pages, patient, cancellationToken);
            }

            // Company pictures: share logos already known for a company across its listings (any
            // board), then read the public LinkedIn company page and the employer's own website for
            // the companies that still have none.
            if (companyLogos is not null)
            {
                await ReportStageAsync(db, run, "Filling company logos", cancellationToken);
                await companyLogos.FetchMissingLogosAsync(
                    db,
                    batch,
                    issues,
                    run is null ? null : stage => UpdateStageAsync(db, run, stage, cancellationToken),
                    cancellationToken,
                    companyBudget: enrichment.CompanyPages,
                    websiteBudget: enrichment.WebsiteLogos);
            }

            // Indeed and Glassdoor records arrive as one run-on line. Read the application page of
            // such a listing once: its JSON-LD carries the posting as HTML, so the reader can show
            // headings, paragraphs and bullets like it does for LinkedIn.
            if (descriptions is not null)
            {
                await ReportStageAsync(db, run, "Reading posting pages", cancellationToken);
                await descriptions.HealListingsAsync(
                    batch,
                    cancellationToken: cancellationToken,
                    pagesBudget: enrichment.DescriptionPages);
            }
        }
        catch
        {
            // The apply lookup started above would otherwise finish unnoticed when a step of the
            // batch fails or the scan is stopped.
            if (applyTask is not null) await ObserveAsync(applyTask);
            throw;
        }

        if (applyTask is not null)
        {
            await ReportStageAsync(db, run, "Finding employer job pages", cancellationToken);
            await applyTask;
        }
    }

    /// <summary>Awaits a background step whose outcome is already reported by the step that failed.</summary>
    private static async Task ObserveAsync(Task task)
    {
        try { await task; }
        catch (Exception) { /* the failure that left the batch is the one that is reported */ }
    }

    /// <summary>
    /// Scores the new listings of one batch as soon as it is enriched: the feed order and the
    /// match score are visible while the scan runs, and a listing that is about neither the typed
    /// keywords nor the description (or scores below the minimum save score) is dropped right
    /// away. The counters live on <see cref="ScoreRun"/> and are read when the scan ends.
    /// </summary>
    private async Task ScoreBatchAsync(
        AgentJobDb db,
        ScanRun run,
        ScoreRun scoreRun,
        IReadOnlyList<Listing> batch,
        List<Listing> existing,
        List<NewListing> newListings,
        Dictionary<string, Listing> byKey,
        CancellationToken cancellationToken)
    {
        if (batch.Count == 0) return;
        await UpdateStageAsync(db, run, $"Scoring {batch.Count} new listing{(batch.Count == 1 ? "" : "s")}", cancellationToken);
        foreach (var listing in batch)
        {
            scoreRun.Scored++;
            var text = ListingMapping.ToText(listing);
            // Only a posting that has its text can be judged: a preview without a description is
            // kept, because the board matched it and the title alone often says nothing (ads such
            // as "Backend Engineer (m/w/d)" name the stack only in the posting text).
            if (scoreRun.NewSet.Contains(listing) && !string.IsNullOrWhiteSpace(listing.Description) &&
                !ScoreEngine.MatchesTitleOrDescription(text, scoreRun.MatchKeywords))
            {
                scoreRun.NotMatching++;
                DropListing(db, listing, existing, newListings, byKey, scoreRun.NewSet);
                continue;
            }
            var result = scorer.Score(text, scoreRun.Profile, scoreRun.Today, scoreRun.Context);
            if (scoreRun.NewSet.Contains(listing) && scoreRun.Profile.SaveMinScore is > 0 &&
                result.Total < scoreRun.Profile.SaveMinScore.Value)
            {
                // Below the minimum save score: do not keep the new listing.
                scoreRun.BelowSaveScore++;
                DropListing(db, listing, existing, newListings, byKey, scoreRun.NewSet);
                continue;
            }
            ListingMapping.StoreScore(listing, result);
            if (scoreRun.WriteCoverLetters && string.IsNullOrWhiteSpace(listing.CoverLetter))
            {
                listing.CoverLetter = CoverLetterGenerator.Generate(
                    listing, scoreRun.Workspace, scoreRun.Profile, WorkspaceResume.ForAi(scoreRun.Workspace), scoreRun.Today);
                listing.CoverLetterUpdatedAt = time.GetUtcNow();
            }
            if (!scoreRun.NewSet.Contains(listing)) continue;
            var originTermKey = scoreRun.TermByListing.TryGetValue(listing, out var originTerm) ? SearchTermStats.Key(originTerm) : "";
            if (originTermKey.Length > 0)
            {
                scoreRun.ScoredByTerm[originTermKey] = scoreRun.ScoredByTerm.GetValueOrDefault(originTermKey) + 1;
                scoreRun.ScoreSumByTerm[originTermKey] = scoreRun.ScoreSumByTerm.GetValueOrDefault(originTermKey) + result.Total;
            }
            if (!result.Excluded && result.Eligibility != "mismatch" && result.Total >= scoreRun.Profile.MinScore)
            {
                scoreRun.StrongNewListings.Add(listing);
                if (originTermKey.Length > 0)
                    scoreRun.StrongByTerm[originTermKey] = scoreRun.StrongByTerm.GetValueOrDefault(originTermKey) + 1;
            }
        }
    }

    /// <summary>
    /// Drops the new listings of a batch whose card preview already shows that the posting is
    /// about neither the search keywords nor the description, so the posting page (the slow
    /// step of a batch) is only read for listings worth reading. A preview without text is kept,
    /// because the board matched it and the title alone often says nothing.
    /// </summary>
    private static void DropNonMatchingPreviews(
        List<Listing> batch,
        ScoreRun scoreRun,
        List<Listing> existing,
        List<NewListing> newListings,
        Dictionary<string, Listing> byKey)
    {
        if (batch.Count == 0 || scoreRun.MatchKeywords.Count == 0) return;
        foreach (var listing in batch.ToList())
        {
            if (!scoreRun.NewSet.Contains(listing)) continue;
            if (string.IsNullOrWhiteSpace(listing.Description)) continue;
            if (ScoreEngine.MatchesTitleOrDescription(ListingMapping.ToText(listing), scoreRun.MatchKeywords)) continue;
            scoreRun.NotMatching++;
            DropListing(scoreRun.Db, listing, existing, newListings, byKey, scoreRun.NewSet);
            batch.Remove(listing);
        }
    }

    /// <summary>Removes a dropped listing from the scan's collection and from the saved feed.</summary>
    private static void DropListing(
        AgentJobDb db,
        Listing listing,
        List<Listing> existing,
        List<NewListing> newListings,
        Dictionary<string, Listing> byKey,
        HashSet<Listing> newSet)
    {
        // A listing of the current batch is not in the context yet; only a stored one is removed.
        var entry = db.Entry(listing);
        if (entry.State != EntityState.Detached) db.Listings.Remove(listing);
        existing.Remove(listing);
        newListings.RemoveAll(item => ReferenceEquals(item.Listing, listing));
        newSet.Remove(listing);
        // The key stays in the seen set so a later page that repeats the same posting does not
        // bring it back; only the lookup loses the dropped object.
        foreach (var pair in byKey.Where(pair => ReferenceEquals(pair.Value, listing)).ToList())
            byKey.Remove(pair.Key);
    }

    private static async Task ReportStageAsync(
        AgentJobDb db,
        ScanRun? run,
        string stage,
        CancellationToken cancellationToken)
    {
        if (run is not null) await UpdateStageAsync(db, run, stage, cancellationToken);
    }

    private static bool IsLinkedIn(Listing listing) =>
        string.Equals(listing.Source, "linkedin", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the public LinkedIn job pages of the listings of one batch that have no company
    /// logo, no description or no applicant count yet. LinkedIn previews never contain them, so
    /// this is what puts the real company picture and the full posting text on the card. Pages
    /// are spaced out, an HTTP 429 ends the page reads for the run instead of losing the
    /// listings, and the pages one batch may read are capped so the search keeps moving; what is
    /// left over is read with the next batch.
    /// </summary>
    private async Task EnrichLinkedInAsync(
        AgentJobDb db,
        ScanRun? run,
        IReadOnlyList<Listing> batch,
        SourceOptions options,
        List<ScanIssue> issues,
        BatchEnrichment walk,
        LookupBudget budget,
        bool patient,
        CancellationToken cancellationToken)
    {
        if (linkedInPages is null || budget.Limit <= 0) return;
        var now = time.GetUtcNow();
        bool NeedsPage(Listing listing) =>
            LinkedInJobPageClient.JobIdFrom(listing) is not null &&
            ListingScope.IsTracked(listing.Source, listing.PostedDate, options, now) &&
            listing.Score >= (crawlerOptions?.Value.LinkedInDetailMinScore ?? 0) &&
            (string.IsNullOrWhiteSpace(listing.CompanyLogo) ||
             string.IsNullOrWhiteSpace(listing.ApplicantsText) ||
             !LinkedInPageMapping.LooksStructured(listing.Description));
        // Listings an earlier batch left over come first, so no listing waits forever, then this
        // batch's own previews.
        var candidates = walk.LinkedInPending
            .Where(IsLinkedIn)
            .Where(NeedsPage)
            .Concat(batch.Where(IsLinkedIn).Where(NeedsPage))
            .Distinct<Listing>(ReferenceEqualityComparer.Instance)
            .ToList();
        walk.LinkedInPending.Clear();
        if (candidates.Count == 0) return;

        if (patient)
        {
            await EnrichLinkedInPatientAsync(db, candidates, options, issues, walk, budget, cancellationToken);
            return;
        }

        if (IsRateLimited("linkedin"))
        {
            // The search endpoint just blocked this board: its listing pages answer the same way
            // until that cooldown is over, so the batch goes on without them instead of holding the
            // scan up for minutes. The background polish reads them after the run.
            walk.LinkedInPending.AddRange(candidates);
            return;
        }
        if (pacer.IsBlocked())
        {
            // A refusal is still in force: the pacer would pause the batch for half a minute or
            // more per page for nothing. The batch goes on with its search and the background
            // polish reads the pages once the board answers again.
            walk.LinkedInPending.AddRange(candidates);
            return;
        }

        var stepStarted = time.GetUtcNow();
        // The batch reads its pages while the scan is still searching: they share the pacer with
        // the search, so reading them here costs the same requests as reading them afterwards and
        // the card arrives with its description instead of the desk sitting on "Finishing" for
        // minutes. The step gives way as soon as the board refuses, or when the page budget or the
        // step window closes, and the rest is left to the background polish.
        var stepCap = stepStarted + TimeSpan.FromSeconds(LinkedInPageStepSeconds);
        var updated = 0;
        var read = 0;
        var blocked = 0;
        var stopped = "";
        var skipped = new List<Listing>();
        var requests = 0;
        for (var index = 0; index < candidates.Count; index++)
        {
            var listing = candidates[index];
            if (stopped.Length > 0 || budget.OutOfTime || budget.Used >= budget.Limit || time.GetUtcNow() > stepCap)
            {
                skipped.AddRange(candidates.Skip(index));
                break;
            }
            var jobId = LinkedInJobPageClient.JobIdFrom(listing);
            if (jobId is null)
            {
                skipped.Add(listing);
                continue;
            }
            // A read that would land after the step or the page budget closes is left to the polish:
            // the pacer hands out one read at a time, so the wait is known before the turn is taken.
            if (time.GetUtcNow() + pacer.Gap > stepCap ||
                (budget.Window > TimeSpan.Zero && budget.Remaining <= pacer.Gap))
            {
                skipped.AddRange(candidates.Skip(index));
                break;
            }
            if (!budget.TryUse())
            {
                skipped.AddRange(candidates.Skip(index));
                break;
            }
            await ReportStageAsync(db, run, "Reading listing pages", cancellationToken);
            LinkedInPageResult result;
            await using (var turn = await pacer.AcquireAsync(cancellationToken))
            {
                result = await linkedInPages.FetchAsync(jobId, cancellationToken);
                requests++;
                read++;
                if (result.Status == LinkedInPageStatus.Ok && result.Data is not null) turn.Succeeded();
                else if (result.Status == LinkedInPageStatus.RateLimited) turn.RateLimited(result.RetryAfter);
                else turn.Failed();
            }
            if (result.Status == LinkedInPageStatus.Ok && result.Data is not null)
            {
                LinkedInPageMapping.Apply(listing, result.Data, includeDescription: true);
                updated++;
                if (!string.IsNullOrWhiteSpace(result.Data.CompanyLogo) && companyLogos is not null)
                {
                    // The same employer posted other jobs (here or on other boards): give them
                    // the logo too and remember it for later scans.
                    await companyLogos.RememberAsync(
                        db, listing.Company, result.Data.CompanyLogo, "linkedin-job", batch, cancellationToken);
                }
                continue;
            }
            skipped.Add(listing);
            if (result.Status == LinkedInPageStatus.RateLimited)
            {
                // The pacer doubled the gap and paused the reads, so the next one lands after the
                // refusal window instead of walking into it.
                blocked++;
                if (blocked >= LinkedInPageBlocksPerBatch)
                    stopped = $"LinkedIn answered HTTP 429 (rate limited) on listing page reads; {updated} listing{(updated == 1 ? "" : "s")} updated, the rest is read in the background at a slower pace.";
                continue;
            }
            logger.LogDebug(
                "LinkedIn page read failed for {JobId}: {Error}",
                jobId,
                result.Error);
        }
        if (run is not null) run.RequestsCount += requests;
        if (budget.OutOfTime && !budget.Reported)
        {
            budget.Reported = true;
            AddIssue(issues, new ScanIssue(
                "info",
                "linkedin",
                null,
                $"Stopped reading LinkedIn pages after {budget.Window.TotalSeconds:0} s; {updated} listing{(updated == 1 ? "" : "s")} updated, the rest is read in the background."));
        }
        walk.LinkedInPending.AddRange(skipped);
        if (stopped.Length > 0) AddIssue(issues, new ScanIssue("warning", "linkedin", null, stopped));
        logger.LogInformation(
            "Scan {RunId} read {Read} LinkedIn job pages ({Updated} updated) in {Elapsed:0.#} s",
            run?.Id, read, updated, (time.GetUtcNow() - stepStarted).TotalSeconds);
    }

    /// <summary>
    /// Reads the LinkedIn job pages the scan left over. The reads go through the same pacer as the
    /// search, so the polish keeps the learned gap and never runs beside it: a listing the board
    /// refused goes back to the end of the queue and is asked again after the pacer's pause, until
    /// it comes back or the page budget of this chunk is used up. That is what lets a large run
    /// (up to 2000 results) fill in its descriptions in the background over hours instead of
    /// giving up at the first block; whatever this chunk does not reach stays unfinished and is
    /// picked up by the next chunk (the polish runs chunk after chunk) or the next scan.
    /// </summary>
    private async Task EnrichLinkedInPatientAsync(
        AgentJobDb db,
        List<Listing> candidates,
        SourceOptions options,
        List<ScanIssue> issues,
        BatchEnrichment walk,
        LookupBudget budget,
        CancellationToken cancellationToken)
    {
        if (linkedInPages is null) return;
        var stepStarted = time.GetUtcNow();
        var pending = new Queue<Listing>(candidates.Where(listing => LinkedInJobPageClient.JobIdFrom(listing) is not null));
        var updated = 0;
        var sinceSave = 0;
        var readTotal = 0;
        var blockedTotal = 0;
        var refusedInARow = 0;
        while (pending.Count > 0)
        {
            if (budget.OutOfTime || budget.Used >= budget.Limit || refusedInARow >= PatientBlockLimit) break;
            var listing = pending.Dequeue();
            var jobId = LinkedInJobPageClient.JobIdFrom(listing)!;
            if (!budget.TryUse()) break;
            LinkedInPageResult result;
            await using (var turn = await pacer.AcquireAsync(cancellationToken))
            {
                result = await linkedInPages.FetchAsync(jobId, cancellationToken);
                readTotal++;
                if (result.Status == LinkedInPageStatus.Ok && result.Data is not null) turn.Succeeded();
                else if (result.Status == LinkedInPageStatus.RateLimited) turn.RateLimited(result.RetryAfter);
                else turn.Failed();
            }
            if (result.Status == LinkedInPageStatus.Ok && result.Data is not null)
            {
                LinkedInPageMapping.Apply(listing, result.Data, includeDescription: true);
                updated++;
                refusedInARow = 0;
                if (!string.IsNullOrWhiteSpace(result.Data.CompanyLogo) && companyLogos is not null)
                {
                    // The same employer posted other jobs (here or on other boards): give them
                    // the logo too and remember it for later scans.
                    await companyLogos.RememberAsync(
                        db, listing.Company, result.Data.CompanyLogo, "linkedin-job", candidates, cancellationToken);
                }
                if (++sinceSave < PatientSaveEvery) continue;
                sinceSave = 0;
                await db.SaveChangesAsync(cancellationToken);
                continue;
            }
            if (result.Status == LinkedInPageStatus.RateLimited)
            {
                blockedTotal++;
                refusedInARow++;
                // The pacer already doubled the gap and paused for the refusal window: the listing
                // goes back to the end of the queue and is asked again after that pause. It is
                // never given up on here — only the page budget of this chunk, or a run of
                // refusals that shows the address is blocked, ends the wait and the next scan
                // takes it from the top again.
                pending.Enqueue(listing);
                logger.LogDebug(
                    "LinkedIn refused page {JobId}; asking again at a {Gap:0.#} s gap ({Pending} left)",
                    jobId, pacer.Gap.TotalSeconds, pending.Count);
                continue;
            }
            walk.LinkedInPending.Add(listing);
            logger.LogDebug(
                "LinkedIn page read for {JobId} gave nothing: {Error}",
                jobId,
                result.Error);
        }
        await db.SaveChangesAsync(cancellationToken);
        if (refusedInARow >= PatientBlockLimit)
        {
            AddIssue(issues, new ScanIssue(
                "error",
                "linkedin",
                null,
                $"LinkedIn answered HTTP 429 to {refusedInARow} listing page reads in a row — this exit address is blocked, so {pending.Count} unfinished listing{(pending.Count == 1 ? "" : "s")} wait for the next scan (a proxy in Settings → Proxy uses another address)."));
            logger.LogInformation(
                "LinkedIn refused {Blocked} listing page reads in a row; the {Pending} unfinished listing(s) of workspace are asked again by the next scan",
                refusedInARow, pending.Count);
        }
        else if (blockedTotal > 0)
        {
            AddIssue(issues, new ScanIssue(
                "error",
                "linkedin",
                null,
                $"LinkedIn answered HTTP 429 (rate limited) on {blockedTotal} of {readTotal} listing page reads; {updated} listing{(updated == 1 ? "" : "s")} updated, {pending.Count} still pending at a {pacer.Gap.TotalSeconds:0.#} s pace."));
        }
        logger.LogInformation(
            "Read {Read} LinkedIn job pages in the background ({Updated} updated, {Blocked} blocked, {Pending} still pending, {Gap:0.#} s gap) in {Elapsed:0.#} s",
            readTotal, updated, blockedTotal, pending.Count, pacer.Gap.TotalSeconds, (time.GetUtcNow() - stepStarted).TotalSeconds);
    }

    private async Task FinishFailedAsync(
        AgentJobDb db,
        Workspace workspace,
        ScanRun run,
        List<ScanIssue> issues,
        DateTimeOffset started,
        string message)
    {
        run.Status = "failed";
        run.Stage = "failed";
        run.Error = message.Length > 1000 ? message[..1000] : message;
        run.IssuesJson = WorkspaceJson.Write(issues);
        run.FinishedAt = time.GetUtcNow();
        workspace.LastScanAt = run.FinishedAt;
        workspace.NextScanAt = null;
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception error)
        {
            // The scan's own change tracker can be in a state the database refuses; record the
            // failure on a fresh context so the run does not stay "running" forever.
            logger.LogError(error, "Could not save failed scan {RunId}", run.Id);
            await MarkRunFinalIfRunningAsync(run.WorkspaceId, run.Id, "failed", run.Error);
        }
    }

    /// <summary>
    /// Records a scan the user stopped. The listings found so far stay saved; the run is marked
    /// "cancelled" so the desk stops showing the scan ribbon and the button can start a new scan.
    /// </summary>
    private async Task FinishCancelledAsync(
        AgentJobDb db,
        Workspace workspace,
        ScanRun run,
        List<ScanIssue> issues,
        DateTimeOffset started)
    {
        run.Status = "cancelled";
        run.Stage = "stopped";
        run.Error = null;
        run.IssuesJson = WorkspaceJson.Write(issues);
        run.FinishedAt = time.GetUtcNow();
        logger.LogInformation(
            "Scan {RunId} stopped by the user after {Elapsed:0.#} s ({Found} found, {New} new)",
            run.Id, (time.GetUtcNow() - started).TotalSeconds, run.FoundCount, run.NewCount);
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception error)
        {
            logger.LogError(error, "Could not save stopped scan {RunId}", run.Id);
            await MarkRunFinalIfRunningAsync(run.WorkspaceId, run.Id, "cancelled", null);
        }
    }

    /// <summary>
    /// Marks a scan run as finished on a fresh database context, but only while it is still
    /// recorded as running. This is the safety net for runs that end without saving their result.
    /// </summary>
    private async Task MarkRunFinalIfRunningAsync(Guid workspaceId, Guid runId, string status, string? message)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            var run = await db.ScanRuns.FirstOrDefaultAsync(r => r.Id == runId && r.WorkspaceId == workspaceId);
            if (run is not { Status: "running" }) return;
            run.Status = status;
            run.Stage = status == "cancelled" ? "stopped" : "failed";
            run.Error = string.IsNullOrWhiteSpace(message) ? null : (message.Length > 1000 ? message[..1000] : message);
            run.FinishedAt = time.GetUtcNow();
            await db.SaveChangesAsync();
            if (status != "cancelled")
                logger.LogError("Scan run {RunId} was still marked as running after its task ended; recorded as {Status}", runId, status);
        }
        catch (Exception error)
        {
            logger.LogError(error, "Could not mark scan run {RunId} as {Status}", runId, status);
        }
    }

    private static async Task UpdateStageAsync(
        AgentJobDb db,
        ScanRun run,
        string stage,
        CancellationToken cancellationToken)
    {
        run.Stage = stage;
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Finishes the listings a scan left behind when it did not reach its end (stopped, failed or
    /// interrupted): the same enrichment and scoring a finished batch gets, so the desk shows
    /// logos, full descriptions and match scores without a new scan. Stops as soon as the user
    /// starts a scan, because a scan replaces the feed anyway.
    /// </summary>
    public async Task PolishWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default)
    {
        if (IsActive(workspaceId)) return;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!_polishing.TryAdd(workspaceId, cancel)) return;
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancel.Token);
            var workspace = await db.Workspaces.FindAsync([workspaceId], cancel.Token);
            if (workspace is null) return;
            var profile = WorkspaceJson.ReadProfile(workspace.ProfileJson);
            var options = WorkspaceJson.ReadSourceOptions(workspace.SourceOptionsJson);
            await RestoreLinkedInPageGapAsync(db, cancel.Token);
            var listings = await db.Listings.Where(listing => listing.WorkspaceId == workspaceId).ToListAsync(cancel.Token);
            if (listings.Count == 0) return;
            var today = DateOnly.FromDateTime(time.GetLocalNow().Date);
            var keywords = SearchQueryPlanner.IntentKeywords(workspace.Goal, options.Terms, profile.Roles, options.Description);
            var context = new ScoreContext(ResumeText: WorkspaceResume.ForAi(workspace), Keywords: keywords);
            var writeCoverLetters = (settings is null ? null : await settings.GetAsync(cancel.Token))?.AutoCoverLetter ?? true;
            var issues = new List<ScanIssue>();
            var enrichment = CreateEnrichment();
            void ScoreListing(Listing listing)
            {
                var result = scorer.Score(ListingMapping.ToText(listing), profile, today, context);
                ListingMapping.StoreScore(listing, result);
                if (!writeCoverLetters || !string.IsNullOrWhiteSpace(listing.CoverLetter)) return;
                listing.CoverLetter = CoverLetterGenerator.Generate(
                    listing, workspace, profile, WorkspaceResume.ForAi(workspace), today);
                listing.CoverLetterUpdatedAt = time.GetUtcNow();
            }
            // Every card gets its score before any page is read: the desk sorts by it, and the
            // listings that rank at the top are then the ones read first.
            foreach (var listing in listings.Where(listing => !IsScored(listing))) ScoreListing(listing);
            await db.SaveChangesAsync(cancel.Token);
            // The best matches come first: LinkedIn limits its listing pages per IP, so the cards
            // the desk shows at the top are the ones that get their picture and full text first.
            var linkedInMinScore = crawlerOptions?.Value.LinkedInDetailMinScore ?? 0;
            var unfinished = listings
                .Where(NeedsPolish)
                .Where(listing => !IsLinkedIn(listing) || listing.Score >= linkedInMinScore)
                .OrderByDescending(listing => listing.Score)
                .ToList();
            logger.LogInformation(
                "Finishing {Count} listing(s) an earlier scan left behind in workspace {WorkspaceId}",
                unfinished.Count, workspaceId);
            var deadline = time.GetUtcNow() + PolishWindow;
            _polishLeft[workspaceId] = unfinished.Count;
            // One listing per step, so the "left" count on the desk drops after every finished row.
            foreach (var chunk in unfinished.Chunk(1))
            {
                if (IsActive(workspaceId) || cancel.IsCancellationRequested) return;
                var windowLeft = deadline - time.GetUtcNow();
                if (windowLeft <= TimeSpan.Zero) break;
                await EnrichBatchAsync(db, null, chunk, listings, options, issues, enrichment, cancel.Token, patient: true, patientWindow: windowLeft);
                _polishLeft[workspaceId] = Math.Max(0, PolishRemaining(workspaceId) - chunk.Length);
                // A listing this pass already asked once is not asked again; the next scan retries it.
                enrichment.LinkedInPending.Clear();
                // The page read may have replaced the preview text with the posting's own
                // description, so the score is taken again from what the desk now shows.
                foreach (var listing in chunk) ScoreListing(listing);
                await db.SaveChangesAsync(cancel.Token);
                // The board refused the pages without one coming back: the address is blocked
                // beyond a normal window, so the rest of the feed waits for the next scan instead
                // of the desk spinning on "Finishing" for hours.
                if (pacer.BlocksFor(null) >= PatientBlockLimit) break;
            }
            // Apply links last: the logos and descriptions above are what tell the employer's
            // website apart from a portal, and the budget keeps one pass short.
            if (applyUrls is not null && !IsActive(workspaceId) && !cancel.IsCancellationRequested)
            {
                var pendingLinks = listings.Where(listing => ApplyUrlResolver.NeedsLookup(listing))
                    .OrderByDescending(listing => listing.Score)
                    .ToList();
                if (pendingLinks.Count > 0)
                {
                    await applyUrls.FillAsync(pendingLinks, enrichment.ApplyPages, cancel.Token);
                    await db.SaveChangesAsync(cancel.Token);
                }
            }
            // The bell reads the report of the last run: the notes the finish pass collected are
            // added to it, so the desk says what it ran into (HTTP 429, lookup budgets) instead of
            // only the log carrying it.
            if (issues.Count > 0) await AppendRunIssuesAsync(db, workspaceId, issues, cancel.Token);
        }
        catch (OperationCanceledException)
        {
            // A scan took over the workspace; it rebuilds the feed from scratch.
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Could not finish the listings of workspace {WorkspaceId}", workspaceId);
        }
        finally
        {
            _polishing.TryRemove(new KeyValuePair<Guid, CancellationTokenSource>(workspaceId, cancel));
            _polishLeft.TryRemove(workspaceId, out _);
            await PersistLinkedInPageGapAsync();
        }
    }

    private static bool IsScored(Listing listing) =>
        !string.IsNullOrWhiteSpace(listing.ScoreJson) && listing.ScoreJson != "[]";

    /// <summary>
    /// Adds the notes of the background finish pass to the report of the workspace's last scan, so
    /// the notification bell shows what the finish pass ran into (HTTP 429 on listing page reads,
    /// lookup budgets) instead of only the log carrying it. The same note from an earlier pass is
    /// replaced, not repeated.
    /// </summary>
    private async Task AppendRunIssuesAsync(
        AgentJobDb db,
        Guid workspaceId,
        IReadOnlyList<ScanIssue> polishIssues,
        CancellationToken cancellationToken)
    {
        var run = await db.ScanRuns
            .Where(candidate => candidate.WorkspaceId == workspaceId)
            .OrderByDescending(candidate => candidate.StartedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (run is null) return;
        var existingIssues = WorkspaceJson.ReadList<ScanIssue>(run.IssuesJson);
        var changed = false;
        foreach (var issue in polishIssues)
        {
            existingIssues.RemoveAll(previous => previous.Message == issue.Message && previous.Severity == issue.Severity);
            existingIssues.Add(issue);
            changed = true;
        }
        if (!changed) return;
        run.IssuesJson = WorkspaceJson.Write(existingIssues);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception error)
        {
            logger.LogDebug(error, "Could not save the finish pass notes of workspace {WorkspaceId}", workspaceId);
        }
    }

    private static bool NeedsPolish(Listing listing) =>
        !IsScored(listing) ||
        string.IsNullOrWhiteSpace(listing.CompanyLogo) ||
        !LinkedInPageMapping.LooksStructured(listing.Description);

    /// <summary>
    /// Scores the listings of the scan that have no score yet without any network access, so a
    /// scan that stopped mid-batch does not save raw previews behind. Enrichment runs in the
    /// background once the app is running again.
    /// </summary>
    private async Task ScorePendingListingsAsync(AgentJobDb db, Workspace workspace, ScanRun run)
    {
        var pending = db.ChangeTracker.Entries<Listing>()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified)
            .Select(entry => entry.Entity)
            .Where(listing => listing.WorkspaceId == run.WorkspaceId && !IsScored(listing))
            .ToList();
        if (pending.Count == 0) return;
        var profile = WorkspaceJson.ReadProfile(workspace.ProfileJson);
        var options = WorkspaceJson.ReadSourceOptions(workspace.SourceOptionsJson);
        var today = DateOnly.FromDateTime(time.GetLocalNow().Date);
        var keywords = SearchQueryPlanner.IntentKeywords(workspace.Goal, options.Terms, profile.Roles, options.Description);
        var context = new ScoreContext(ResumeText: WorkspaceResume.ForAi(workspace), Keywords: keywords);
        var writeCoverLetters = (settings is null ? null : await settings.GetAsync(CancellationToken.None))?.AutoCoverLetter ?? true;
        foreach (var listing in pending)
        {
            var result = scorer.Score(ListingMapping.ToText(listing), profile, today, context);
            ListingMapping.StoreScore(listing, result);
            if (writeCoverLetters && string.IsNullOrWhiteSpace(listing.CoverLetter))
            {
                listing.CoverLetter = CoverLetterGenerator.Generate(
                    listing, workspace, profile, WorkspaceResume.ForAi(workspace), today);
                listing.CoverLetterUpdatedAt = time.GetUtcNow();
            }
        }
    }

    /// <summary>
    /// Seconds one batch of a live scan may spend on finding the employer posting page. The lookup
    /// reads employer sites and careers pages, and most board listings have no such page, so the
    /// live batch only gets a short try: the background polish has the full allowance and fills in
    /// the Apply links after the scan instead of holding the feed back.
    /// </summary>
    private const int ScanApplySeconds = 5;

    /// <summary>Requests one batch of a live scan may spend on finding the employer posting page.</summary>
    private const int ScanApplyRequests = 10;

    /// <summary>Seconds one live batch may spend reading LinkedIn listing pages.</summary>
    private const int LinkedInPageStepSeconds = 60;

    /// <summary>
    /// Refused LinkedIn page reads after which a live batch stops reading and leaves the rest to
    /// the polish: every refusal costs the pacer's pause (30 s or more), so one is enough.
    /// </summary>
    private const int LinkedInPageBlocksPerBatch = 1;

    /// <summary>
    /// Refused listing page reads in a row, without one page coming back, after which the polish
    /// chunk ends: the address is blocked beyond a normal window, so spinning for its whole hour
    /// keeps the desk on "Finishing" for nothing. The listings stay unfinished and are asked
    /// again by the next scan.
    /// </summary>
    private const int PatientBlockLimit = 3;

    /// <summary>Longest the background polish works through one pass before the rest waits for the next scan.</summary>
    private static readonly TimeSpan PolishWindow = TimeSpan.FromMinutes(20);

    private const int PatientSaveEvery = 1;

    /// <summary>
    /// Enrichment limits of one scan: the per-scan lookup allowances are shared by every batch
    /// step. The LinkedIn page pace lives in <see cref="LinkedInPagePacer"/> so it holds across
    /// batches, scans and the background polish.
    /// </summary>
    private sealed class BatchEnrichment
    {
        public required LookupBudget CompanyPages { get; init; }
        public required LookupBudget WebsiteLogos { get; init; }
        public required LookupBudget DescriptionPages { get; init; }
        public required LookupBudget ApplyPages { get; init; }
        public List<Listing> LinkedInPending { get; } = [];
    }

    private BatchEnrichment CreateEnrichment() => new()
    {
        CompanyPages = new LookupBudget(
            Math.Max(0, crawlerOptions?.Value.LinkedInLogoRequestsPerRun ?? 60),
            TimeSpan.FromSeconds(Math.Max(0, crawlerOptions?.Value.LinkedInLogoBudgetSeconds ?? 45)),
            time),
        WebsiteLogos = new LookupBudget(
            Math.Max(0, crawlerOptions?.Value.WebsiteLogoRequestsPerRun ?? 80),
            TimeSpan.FromSeconds(Math.Max(0, crawlerOptions?.Value.WebsiteLogoBudgetSeconds ?? 45)),
            time),
        DescriptionPages = new LookupBudget(
            Math.Max(0, crawlerOptions?.Value.DescriptionPageRequestsPerRun ?? 120),
            TimeSpan.FromSeconds(Math.Max(0, crawlerOptions?.Value.DescriptionPageBudgetSeconds ?? 45)),
            time),
        ApplyPages = new LookupBudget(
            Math.Max(0, crawlerOptions?.Value.ApplyPageRequestsPerRun ?? 90),
            TimeSpan.FromSeconds(Math.Max(0, crawlerOptions?.Value.ApplyPageBudgetSeconds ?? 60)),
            time),
    };

    /// <summary>
    /// Scoring state of one scan: every batch is scored as soon as it is enriched, so the
    /// counters and per-term numbers are collected across the batch steps and read when the scan
    /// ends.
    /// </summary>
    private sealed class ScoreRun(
        AgentJobDb db,
        Workspace workspace,
        SearchProfile profile,
        ScoreContext context,
        DateOnly today,
        bool writeCoverLetters,
        List<string> matchKeywords)
    {
        public AgentJobDb Db { get; } = db;
        public Workspace Workspace { get; } = workspace;
        public SearchProfile Profile { get; } = profile;
        public ScoreContext Context { get; } = context;
        public DateOnly Today { get; } = today;
        public bool WriteCoverLetters { get; } = writeCoverLetters;
        public List<string> MatchKeywords { get; } = matchKeywords;
        public HashSet<Listing> NewSet { get; } = new(ReferenceEqualityComparer.Instance);
        public Dictionary<Listing, string> TermByListing { get; } = new(ReferenceEqualityComparer.Instance);
        public List<Listing> StrongNewListings { get; } = [];
        public Dictionary<string, int> StrongByTerm { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> ScoredByTerm { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> ScoreSumByTerm { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int BelowSaveScore { get; set; }
        public int NotMatching { get; set; }
        public int Scored { get; set; }
    }

    private sealed record NewListing(Listing Listing, string Term, string SearchId);
}
