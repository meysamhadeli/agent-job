using System.Collections.Concurrent;
using System.Text;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Applications;
using AgentJob.Api.Features.Assistant;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.CoverLetters;
using AgentJob.Api.Features.Listings;
using AgentJob.Api.Features.Notifications;
using AgentJob.Api.Features.Profiles;
using AgentJob.Api.Features.Scoring;
using AgentJob.Api.Features.Settings;
using AgentJob.Api.JobSpy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentJob.Api.Features.Scans;

public sealed class ScanSetupException(string message) : Exception(message);

public sealed class ScanService(
    IDbContextFactory<AgentJobDb> dbFactory,
    IJobSpySearchProvider provider,
    ScoreEngine scorer,
    TimeProvider time,
    ILogger<ScanService> logger,
    TelegramNotifier? telegram = null,
    SettingsService? settings = null,
    IOptions<JobSpyOptions>? jobSpyOptions = null,
    AiAssistantService? assistant = null,
    LinkedInJobPageClient? linkedInPages = null,
    CompanyLogoService? companyLogos = null)
{
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _active = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _rateLimitedUntil = new(StringComparer.OrdinalIgnoreCase);

    public bool IsActive(Guid workspaceId) => _active.ContainsKey(workspaceId);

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

    public async Task<ScanRunDto> StartScanAsync(
        Guid workspaceId,
        string trigger,
        CancellationToken cancellationToken = default)
    {
        var cancellation = new CancellationTokenSource();
        if (!_active.TryAdd(workspaceId, cancellation))
        {
            cancellation.Dispose();
            throw new ConflictException("A scan is already running for this workspace.");
        }
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var workspace = await db.Workspaces.FindAsync([workspaceId], cancellationToken)
                ?? throw new NotFoundException("Workspace not found.");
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
                    await ExecuteRunAsync(workspaceId, runId, cancellation.Token);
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
                    if (_active.TryRemove(workspaceId, out var owned)) owned.Dispose();
                    try
                    {
                        // A run must never be left marked as running once its task has ended.
                        await MarkRunFinalIfRunningAsync(workspaceId, runId, "failed", "The scan stopped unexpectedly before it could save its result.");
                    }
                    catch (Exception markError)
                    {
                        logger.LogError(markError, "Could not finalise scan {RunId}", runId);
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

    public async Task RecoverInterruptedAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();
        var running = await db.ScanRuns.Where(r => r.Status == "running").ToListAsync(cancellationToken);
        foreach (var run in running)
        {
            run.Status = "failed";
            run.Stage = "interrupted";
            run.Error = "The app stopped before this scan finished.";
            run.FinishedAt = now;
        }
        if (running.Count > 0) await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Runs one scan for an existing run row. StartScanAsync calls this in the background.</summary>
    public async Task ExecuteRunAsync(Guid workspaceId, Guid runId, CancellationToken cancellationToken = default)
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
        // The user's keywords drive the search: the terms below are the keywords, the proven
        // terms, the AI suggestions and the planner's own expansions (combined, local-language and CV-skill queries).
        var plan = SearchQueryPlanner.Build(workspace.Goal, options.Terms, profile.Roles, location, profile.Country, workspace.CvText);
        var keywords = plan.Keywords;
        var skillContext = SearchSkills.Resolve(options.Boards);
        logger.LogInformation("Search skills for workspace {WorkspaceId}: {Skills}", workspaceId, string.Join(", ", SearchSkills.ResolveNames(options.Boards)));
        var avoidedList = avoidedTerms.OrderBy(term => term, StringComparer.OrdinalIgnoreCase).ToList();
        var aiTerms = await SuggestSearchTermsAsync(assistant, workspace, profile, keywords, options, location, skillContext, provenTerms, avoidedList, cancellationToken);
        var aiUsable = aiTerms.Where(term => !avoidedTerms.Contains(term)).ToList();
        var expansionsUsable = plan.Expansions.Where(term => !avoidedTerms.Contains(term)).ToList();
        var terms = SearchQueryPlanner.Compose(plan.Primary, provenTerms.Concat(aiUsable).ToList(), expansionsUsable, SourceOptions.MaxTerms).ToList();
        if (aiUsable.Count > 0)
            logger.LogInformation("AI planned {Count} extra search term(s) for workspace {WorkspaceId}: {Terms}", aiUsable.Count, workspaceId, string.Join(" | ", aiUsable));
        run.TermsJson = WorkspaceJson.Write(terms);
        if (terms.Count > 0)
            logger.LogInformation("Search plan for workspace {WorkspaceId}: {Terms}", workspaceId, string.Join(" | ", terms));
        var sites = options.Boards;
        var started = time.GetUtcNow();

        try
        {
            if (terms.Count == 0)
                throw new ScanSetupException("Add search terms or target roles before scanning.");

            var existing = await db.Listings.Where(l => l.WorkspaceId == workspaceId).ToListAsync(cancellationToken);
            var byKey = existing.ToDictionary(l => ListingMapping.Key(l.Source, l.ExternalId), StringComparer.OrdinalIgnoreCase);
            var newListings = new List<NewListing>();
            var scoreContext = new ScoreContext(ResumeText: workspace.CvText, Keywords: keywords);
            var detailKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var termCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var termSearched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var found = 0;
            // How many LinkedIn job pages one scan may read to fill in logos and descriptions.
            var linkedInPageReads = Math.Max(0, options.MaxDetailsPerRun);
            var activeSites = sites.ToList();
            var stopSearching = false;
            // A board that fails once (timeout, DNS hiccup) is retried on the next term; only
            // several failures in a row, or a rate limit, drops it for the rest of the run.
            var boardFailures = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            const int MaxBoardFailures = 3;
            var maxRateLimitRetries = Math.Max(0, jobSpyOptions?.Value.RateLimitRetryCount ?? 0);
            var retryDelay = TimeSpan.FromSeconds(Math.Max(0, jobSpyOptions?.Value.RateLimitRetryDelaySeconds ?? 0));
            var searchBudget = TimeSpan.FromMinutes(Math.Max(0, jobSpyOptions?.Value.SearchBudgetMinutes ?? 0));
            var budgetReported = false;

            // Skip boards that recently rate limited us instead of immediately hitting them again.
            var nowForCooldown = time.GetUtcNow();
            foreach (var site in activeSites.ToList())
            {
                if (_rateLimitedUntil.TryGetValue(site, out var until) && until > nowForCooldown)
                {
                    activeSites.RemoveAll(candidate => string.Equals(candidate, site, StringComparison.OrdinalIgnoreCase));
                    AddIssue(issues, new ScanIssue(
                        "warning",
                        site,
                        "",
                        "Skipped because the board asked us to slow down earlier."));
                }
            }

            // JobSpy's MCP search returns at most 25 previews per board per call, so a term's
            // requested results are read page by page with the offset argument. Pages are read
            // breadth first: every term gets its first page before any term asks for a second,
            // so a scan collects varied new postings quickly instead of spending the whole time
            // (and the rate-limit budget) on the first term.
            var termSitesByTerm = terms.ToDictionary(term => term, _ => activeSites.ToList(), StringComparer.OrdinalIgnoreCase);
            var termOffsets = terms.ToDictionary(term => term, _ => 0, StringComparer.OrdinalIgnoreCase);
            var termFound = terms.ToDictionary(term => term, _ => 0, StringComparer.OrdinalIgnoreCase);
            var termLowYield = terms.ToDictionary(term => term, _ => 0, StringComparer.OrdinalIgnoreCase);
            var termsDone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            const int LowYieldPagesBeforeStop = 2;
            while (!stopSearching && termsDone.Count < terms.Count)
            {
                foreach (var term in terms)
                {
                    if (stopSearching) break;
                    if (termsDone.Contains(term)) continue;
                    var termSites = termSitesByTerm[term];
                    var offset = termOffsets[term];
                    // Boards the run already dropped (rate limit or repeated failures) are not asked again.
                    termSites.RemoveAll(site => !activeSites.Contains(site, StringComparer.OrdinalIgnoreCase));
                    if (termSites.Count == 0 || offset >= options.ResultsPerTerm)
                    {
                        termsDone.Add(term);
                        continue;
                    }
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
                    var pageSize = Math.Min(JobSpySearchProvider.MaxPageSize, options.ResultsPerTerm - offset);
                    var stage = offset == 0
                        ? $"Searching {term} ({index + 1} of {terms.Count})"
                        : $"Searching {term} ({index + 1} of {terms.Count}) — {found} found";
                    await UpdateStageAsync(db, run, stage, cancellationToken);

                    var at = time.GetUtcNow();
                    var newOnPage = 0;
                    var pageDetails = new List<(string Key, Listing Listing, string SearchId)>();
                    var attempts = new List<(JobSpySearchResponse Response, List<string> Sites)>();
                    var boardErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var pageCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    var retriesUsed = 0;
                    var firstAttempt = true;
                    List<string>? retrySites = null;

                    while (true)
                    {
                        var requestedSites = firstAttempt ? termSites.ToList() : retrySites!;
                        firstAttempt = false;
                        var searchRequest = new JobSpySearchRequest
                        {
                            SearchTerm = term,
                            Location = location,
                            Sites = requestedSites,
                            ResultsWanted = pageSize,
                            Offset = offset,
                            HoursOld = options.HoursOld,
                            RemoteOnly = options.RemoteOnly,
                            EasyApplyOnly = options.EasyApplyOnly,
                            JobType = string.IsNullOrEmpty(options.JobType) ? null : options.JobType,
                            IndeedCountry = options.IndeedCountry,
                            // JobSpy's fetch_description reads one page per job for LinkedIn, which
                            // triggers HTTP 429 quickly. Full records are read from the cached search
                            // through get_job_details below instead; Indeed supplies descriptions free.
                            FetchDescriptions = false,
                        };

                        JobSpySearchResponse page;
                        try
                        {
                            page = await provider.SearchAsync(searchRequest, cancellationToken);
                            run.RequestsCount++;
                            termSearched.Add(term);
                        }
                        catch (JobSpyToolException error)
                        {
                            // The MCP tool throws when every requested board failed, listing each
                            // board's reason as "linkedin: reason; indeed: reason". Handle each board
                            // separately so one blocked board does not stop the others.
                            var failures = ParseToolErrors(error.Message, requestedSites);
                            var throttled = failures.Where(failure => IsRateLimitMessage(failure.Message))
                                .Select(failure => failure.Board)
                                .ToList();
                            if (failures.Count > 0 && throttled.Count == failures.Count &&
                                retriesUsed < maxRateLimitRetries)
                            {
                                // LinkedIn's 429 is a short pause, not a ban: wait and ask again
                                // instead of losing the board for the rest of the scan.
                                retriesUsed++;
                                await PauseForRateLimitAsync(db, run, term, throttled, retriesUsed, retryDelay, cancellationToken);
                                retrySites = throttled;
                                continue;
                            }
                            foreach (var (board, message) in failures)
                                boardErrors[board] = message;
                            break;
                        }
                        catch (JobSpyMcpException error)
                        {
                            AddIssue(issues, new ScanIssue("error", string.Join(",", requestedSites), term, error.Message));
                            stopSearching = true;
                            break;
                        }

                        attempts.Add((page, requestedSites));
                        foreach (var (board, count) in page.Counts)
                            pageCounts[board] = Math.Max(pageCounts.GetValueOrDefault(board), count);

                        var throttledBoards = page.Errors
                            .Where(pair => IsRateLimitMessage(pair.Value) &&
                                requestedSites.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
                            .Select(pair => pair.Key)
                            .ToList();
                        // Remember errors that will not be retried; a later attempt that answers
                        // for the board clears its error below.
                        foreach (var (board, message) in page.Errors)
                            if (!throttledBoards.Contains(board, StringComparer.OrdinalIgnoreCase))
                                boardErrors[board] = message;
                        if (throttledBoards.Count > 0 && retriesUsed < maxRateLimitRetries)
                        {
                            retriesUsed++;
                            await PauseForRateLimitAsync(db, run, term, throttledBoards, retriesUsed, retryDelay, cancellationToken);
                            retrySites = throttledBoards;
                            continue;
                        }
                        foreach (var board in throttledBoards)
                            boardErrors[board] = page.Errors[board];
                        break;
                    }

                    foreach (var (board, message) in boardErrors)
                        RecordBoardFailure(issues, board, term, message, termSites, activeSites, boardFailures, MaxBoardFailures);
                    // A board that answered without an error is healthy again.
                    foreach (var (attemptPage, askedSites) in attempts)
                    {
                        foreach (var site in askedSites)
                            if (!attemptPage.Errors.ContainsKey(site))
                            {
                                boardFailures[site] = 0;
                                boardErrors.Remove(site);
                            }
                        foreach (var (board, messages) in attemptPage.Warnings)
                            foreach (var message in messages)
                                AddIssue(issues, new ScanIssue("warning", board, term, message));
                    }

                    var pageJobs = attempts.SelectMany(attempt =>
                        attempt.Response.Jobs.Select(job => (attempt.Response.SearchId, Job: job)));
                    foreach (var (searchId, job) in pageJobs)
                    {
                        var source = string.IsNullOrWhiteSpace(job.Site) ? sites[0] : job.Site.ToLowerInvariant();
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
                            db.Listings.Add(listing);
                            newListings.Add(new NewListing(listing, term, searchId));
                        }
                        // Details come from this page's search id: JobSpy keeps only the last 20 searches.
                        // JobSpy answers get_job_details from its cached search records, so reading the
                        // full record costs no board request. Indeed, Glassdoor and the other boards
                        // put the company logo, rating and description only in that full record, so
                        // every listing that still lacks them is read. LinkedIn records carry no logo
                        // there; their job pages are read separately in EnrichLinkedInAsync.
                        if (options.FetchDescriptions &&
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
                            var searchId = pageDetails[0].SearchId;
                            var batch = pageDetails
                                .Where(item => string.Equals(item.SearchId, searchId, StringComparison.Ordinal))
                                .Take(JobSpySearchProvider.MaxDetailBatchSize)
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
                                var details = await provider.GetDetailsAsync(searchId, ids, cancellationToken);
                                run.RequestsCount += (ids.Count + JobSpySearchProvider.MaxDetailBatchSize - 1) / JobSpySearchProvider.MaxDetailBatchSize;
                                var byId = details.Jobs.ToDictionary(job => job.Id, StringComparer.OrdinalIgnoreCase);
                                foreach (var item in batch)
                                    if (byId.TryGetValue(item.Listing.ExternalId, out var detail))
                                        ListingMapping.Apply(item.Listing, detail);
                            }
                            catch (JobSpyException error)
                            {
                                AddIssue(issues, new ScanIssue(
                                    "warning",
                                    string.Join(",", termSites),
                                    term,
                                    "Full listing text could not be read: " + error.Message));
                                if (IsRateLimitMessage(error.Message))
                                {
                                    foreach (var site in termSites.ToList())
                                    {
                                        MarkRateLimited(site);
                                        activeSites.RemoveAll(candidate => string.Equals(candidate, site, StringComparison.OrdinalIgnoreCase));
                                    }
                                    termSites.Clear();
                                    pageDetails.Clear();
                                    break;
                                }
                                if (error is JobSpyMcpException) stopSearching = true;
                            }
                        }
                    }
                    run.FoundCount = found;
                    run.NewCount = newListings.Count;
                    await db.SaveChangesAsync(cancellationToken);

                    offset += pageSize;
                    termOffsets[term] = offset;
                    termFound[term] += newOnPage;
                    if (stopSearching) break;
                    var termFinished = false;
                    if (newOnPage == 0) termFinished = true;
                    if (termSites.Count == 0) termFinished = true;
                    if (offset >= options.ResultsPerTerm) termFinished = true;
                    // Keep paging while at least one board filled the page; a short page means the results ran out.
                    if (!termSites.Any(site => pageCounts.TryGetValue(site, out var count) && count >= pageSize)) termFinished = true;
                    // Overlapping terms ("C#", "C# .NET", "C# Developer") repeat the same postings
                    // on deeper pages. After two pages in a row that add less than two fifths new
                    // listings, stop paging this term so the budget goes to fresh terms.
                    if (newOnPage * 5 < pageSize * 2) termLowYield[term]++;
                    else termLowYield[term] = 0;
                    if (termLowYield[term] >= LowYieldPagesBeforeStop) termFinished = true;
                    if (termFinished) termsDone.Add(term);
                    // No board is left to ask (all rate limited or repeatedly failing): end this scan.
                    if (activeSites.Count == 0) stopSearching = true;
                }
            }
            foreach (var term in terms) termCounts[term] = termFound.GetValueOrDefault(term);

            var newSet = new HashSet<Listing>(newListings.Select(item => item.Listing), ReferenceEqualityComparer.Instance);
            logger.LogInformation(
                "Scan {RunId} search finished in {Elapsed:0.#} s: {Found} found, {New} new, {Requests} requests",
                runId, (time.GetUtcNow() - started).TotalSeconds, found, newListings.Count, run.RequestsCount);

            // Company pictures: first share logos already known for a company across all its
            // listings (any board), then read the public LinkedIn company page for the companies
            // that still have none, so every job card of that company shows the real picture.
            if (companyLogos is not null && existing.Count > 0)
            {
                await UpdateStageAsync(db, run, "Filling company logos", cancellationToken);
                await companyLogos.FetchMissingLogosAsync(
                    db,
                    existing,
                    issues,
                    stage => UpdateStageAsync(db, run, stage, cancellationToken),
                    cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
            }

            // LinkedIn previews carry no company logo and no description: read the public job
            // pages for the listings that miss them before scoring so the text improves the score.
            if (linkedInPageReads > 0 && sites.Any(site => string.Equals(site, "linkedin", StringComparison.OrdinalIgnoreCase)))
            {
                await EnrichLinkedInAsync(
                    db, run, existing, newSet, options, issues, linkedInPageReads, cancellationToken);
                run.NewCount = newListings.Count;
                run.FoundCount = found;
                await db.SaveChangesAsync(cancellationToken);
            }

            await UpdateStageAsync(db, run, "Scoring listings", cancellationToken);
            var scoringStarted = time.GetUtcNow();
            var appSettings = settings is null ? null : await settings.GetAsync(cancellationToken);
            var writeCoverLetters = appSettings?.AutoCoverLetter ?? true;
            var termByListing = new Dictionary<Listing, string>(ReferenceEqualityComparer.Instance);
            foreach (var item in newListings) termByListing[item.Listing] = item.Term;
            var strongNewListings = new List<Listing>();
            var belowSaveScore = 0;
            var strongByTerm = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var scoredByTerm = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var scoreSumByTerm = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var toScore = existing.ToList();
            var scored = 0;
            foreach (var listing in toScore)
            {
                if ((scored++ % 200) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (toScore.Count > 200)
                        await UpdateStageAsync(db, run, $"Scoring listings ({scored} of {toScore.Count})", cancellationToken);
                }
                var result = scorer.Score(ListingMapping.ToText(listing), profile, today, scoreContext);
                if (newSet.Contains(listing) && profile.SaveMinScore is > 0 && result.Total < profile.SaveMinScore.Value)
                {
                    // Below the minimum save score: do not keep the new listing.
                    belowSaveScore++;
                    db.Listings.Remove(listing);
                    existing.Remove(listing);
                    newListings.RemoveAll(item => ReferenceEquals(item.Listing, listing));
                    continue;
                }
                ListingMapping.StoreScore(listing, result);
                if (writeCoverLetters && string.IsNullOrWhiteSpace(listing.CoverLetter))
                {
                    listing.CoverLetter = CoverLetterGenerator.Generate(listing, workspace, profile, workspace.CvText, today);
                    listing.CoverLetterUpdatedAt = time.GetUtcNow();
                }
                if (!newSet.Contains(listing)) continue;
                var originTermKey = termByListing.TryGetValue(listing, out var originTerm) ? SearchTermStats.Key(originTerm) : "";
                if (originTermKey.Length > 0)
                {
                    scoredByTerm[originTermKey] = scoredByTerm.GetValueOrDefault(originTermKey) + 1;
                    scoreSumByTerm[originTermKey] = scoreSumByTerm.GetValueOrDefault(originTermKey) + result.Total;
                }
                if (!result.Excluded && result.Eligibility != "mismatch" && result.Total >= profile.MinScore)
                {
                    strongNewListings.Add(listing);
                    if (originTermKey.Length > 0)
                        strongByTerm[originTermKey] = strongByTerm.GetValueOrDefault(originTermKey) + 1;
                }
            }
            if (belowSaveScore > 0)
                AddIssue(issues, new ScanIssue(
                    "info",
                    null,
                    null,
                    $"{belowSaveScore} listing{(belowSaveScore == 1 ? " was" : "s were")} below the minimum save score and not saved."));
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation(
                "Scan {RunId} scored {Count} listings in {Elapsed:0.#} s",
                runId, toScore.Count, (time.GetUtcNow() - scoringStarted).TotalSeconds);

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
                    strongNewListings.RemoveAll(candidate => ReferenceEquals(candidate, duplicate));
                    if (!termByListing.TryGetValue(duplicate, out var duplicateTerm)) continue;
                    var duplicateTermKey = SearchTermStats.Key(duplicateTerm);
                    if (duplicateTermKey.Length == 0) continue;
                    scoredByTerm[duplicateTermKey] = Math.Max(0, scoredByTerm.GetValueOrDefault(duplicateTermKey) - 1);
                    scoreSumByTerm[duplicateTermKey] = Math.Max(0, scoreSumByTerm.GetValueOrDefault(duplicateTermKey) - duplicate.Score);
                    if (strongByTerm.ContainsKey(duplicateTermKey) && !duplicate.Excluded && duplicate.Eligibility != "mismatch" && duplicate.Score >= profile.MinScore)
                        strongByTerm[duplicateTermKey] = Math.Max(0, strongByTerm[duplicateTermKey] - 1);
                }
                AddIssue(issues, new ScanIssue(
                    "info",
                    null,
                    null,
                    $"{mergedDuplicates.Count} duplicate listing{(mergedDuplicates.Count == 1 ? " was" : "s were")} merged into the best match for the same role."));
            }

            var finished = time.GetUtcNow();
            var hadErrors = issues.Any(issue => issue.Severity == "error");
            run.Status = hadErrors ? (found > 0 ? "partial" : "failed") : "completed";
            run.Error = run.Status == "failed"
                ? issues.FirstOrDefault(issue => issue.Severity == "error")?.Message ?? "The scan returned no listings."
                : null;
            run.FoundCount = found;
            run.NewCount = newListings.Count;
            run.StrongMatchCount = strongNewListings.Count;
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
                    strongByTerm.GetValueOrDefault(key),
                    scoredByTerm.GetValueOrDefault(key),
                    scoreSumByTerm.GetValueOrDefault(key));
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
            var topMatches = strongNewListings
                .OrderByDescending(l => l.Score)
                .ThenByDescending(l => l.PostedDate)
                .ToList();
            // Auto apply is retired: scans only collect and score listings. Applications are filled in the
            // user's own browser through the AgentJob Autofill extension and submitted by the user.
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation(
                "Scan {RunId} finished as {Status} in {Elapsed:0.#} s: {Found} found, {New} new, {Strong} strong, {Requests} requests",
                runId, run.Status, (time.GetUtcNow() - started).TotalSeconds, found, newListings.Count, strongNewListings.Count, run.RequestsCount);
            _ = NotifyScanAsync(workspace, run, profile, topMatches);
            _ = LearnSearchSkillAsync(workspace, profile, options, keywords, terms, termOutcomes, issues, strongNewListings.Count, found, skillContext);
        }
        catch (OperationCanceledException)
        {
            // The counts saved with the last page stay; FinishCancelledAsync records the stop.
            await FinishCancelledAsync(db, workspace, run, issues, started);
        }
        catch (Exception error)
        {
            if (error is not ScanSetupException) logger.LogWarning(error, "Scan {RunId} failed", runId);
            var message = error is ScanSetupException ? error.Message : "The scan failed: " + error.Message;
            await FinishFailedAsync(db, workspace, run, issues, started, message);
        }
    }

    public static List<string> ResolveTerms(Workspace workspace, SearchProfile profile, SourceOptions options) =>
        SearchQueryPlanner.Build(
            workspace.Goal,
            options.Terms,
            profile.Roles,
            options.ResolveLocation(profile),
            profile.Country,
            workspace.CvText).Queries.ToList();

    /// <summary>Asks the AI assistant for extra search terms; any failure leaves the deterministic plan untouched.</summary>
    private static async Task<IReadOnlyList<string>> SuggestSearchTermsAsync(
        AiAssistantService? assistant,
        Workspace workspace,
        SearchProfile profile,
        IReadOnlyList<string> keywords,
        SourceOptions options,
        string? location,
        string skillContext,
        IReadOnlyList<string> provenTerms,
        IReadOnlyList<string> avoidedTerms,
        CancellationToken cancellationToken)
    {
        if (assistant is null || keywords.Count == 0) return [];
        try
        {
            return await assistant.SuggestSearchTermsAsync(
                keywords,
                profile.Roles,
                profile.Skills,
                workspace.CvText,
                location ?? "",
                profile.Country,
                options.Boards,
                skillContext,
                provenTerms,
                avoidedTerms,
                cancellationToken);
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

    private static void AddIssue(List<ScanIssue> issues, ScanIssue issue)
    {
        if (!issues.Contains(issue)) issues.Add(issue);
    }

    private static bool IsRateLimitMessage(string? message) =>
        !string.IsNullOrWhiteSpace(message) &&
        (message.Contains("429", StringComparison.Ordinal) ||
         message.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("too many requests", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("blocked", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Records one board error. A rate limit drops the board for the rest of the run and starts
    /// the cooldown; any other error drops it for this term only, so the next term retries it
    /// until it fails <paramref name="maxFailures"/> times in a row.
    /// </summary>
    private void RecordBoardFailure(
        List<ScanIssue> issues,
        string board,
        string term,
        string message,
        List<string> termSites,
        List<string> activeSites,
        Dictionary<string, int> boardFailures,
        int maxFailures)
    {
        AddIssue(issues, new ScanIssue("error", board, term, message));
        termSites.RemoveAll(site => string.Equals(site, board, StringComparison.OrdinalIgnoreCase));
        if (IsRateLimitMessage(message))
        {
            MarkRateLimited(board);
            activeSites.RemoveAll(site => string.Equals(site, board, StringComparison.OrdinalIgnoreCase));
            return;
        }
        var failures = boardFailures.GetValueOrDefault(board) + 1;
        boardFailures[board] = failures;
        if (failures >= maxFailures)
            activeSites.RemoveAll(site => string.Equals(site, board, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Splits a JobSpy tool error ("linkedin: reason; indeed: reason") into per-board reasons.</summary>
    private static List<(string Board, string Message)> ParseToolErrors(string? message, IReadOnlyList<string> boards)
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
        if (boards.Count == 0) result.Add(("jobspy", message));
        else foreach (var board in boards) result.Add((board, message));
        return result;
    }

    private void MarkRateLimited(string board)
    {
        var minutes = jobSpyOptions?.Value.RateLimitCooldownMinutes ?? 0;
        if (minutes > 0)
            _rateLimitedUntil[board] = time.GetUtcNow().AddMinutes(minutes);
    }

    /// <summary>True while a board that answered HTTP 429 is being left alone.</summary>
    private bool IsRateLimited(string board) =>
        _rateLimitedUntil.TryGetValue(board, out var until) && until > time.GetUtcNow();

    /// <summary>
    /// Pauses before asking a rate-limited board again. Boards such as LinkedIn answer HTTP 429
    /// for a few seconds after a burst of page reads and recover without a proxy.
    /// </summary>
    private async Task PauseForRateLimitAsync(
        AgentJobDb db,
        ScanRun run,
        string term,
        IReadOnlyList<string> boards,
        int attempt,
        TimeSpan baseDelay,
        CancellationToken cancellationToken)
    {
        var wait = TimeSpan.FromTicks(baseDelay.Ticks * attempt);
        await UpdateStageAsync(
            db,
            run,
            $"Waiting for {string.Join(", ", boards)} to slow down before retrying {term} (attempt {attempt + 1})",
            cancellationToken);
        if (wait > TimeSpan.Zero)
            await Task.Delay(wait, cancellationToken);
    }

    /// <summary>
    /// Reads the public LinkedIn job pages of the listings that have no company logo (or no
    /// description yet). LinkedIn previews from JobSpy never contain either, so this is what puts
    /// the real company picture on every card. Requests are spaced out, HTTP 429 pauses and stops
    /// the step instead of losing the listings, and the step never runs longer than the configured
    /// budget so a scan stays quick.
    /// </summary>
    private async Task EnrichLinkedInAsync(
        AgentJobDb db,
        ScanRun run,
        IReadOnlyList<Listing> existing,
        HashSet<Listing> newSet,
        SourceOptions options,
        List<ScanIssue> issues,
        int maxPages,
        CancellationToken cancellationToken)
    {
        if (linkedInPages is null) return;
        if (IsRateLimited("linkedin"))
        {
            // Reading listing pages right after a search 429 only extends the block.
            AddIssue(issues, new ScanIssue(
                "info",
                "linkedin",
                null,
                "LinkedIn is cooling down after a rate limit; listing pages and their logos are read on the next scan."));
            return;
        }
        var now = time.GetUtcNow();
        var candidates = existing
            .Where(listing => string.Equals(listing.Source, "linkedin", StringComparison.OrdinalIgnoreCase))
            .Where(listing => ListingScope.IsTracked(listing.Source, listing.PostedDate, options, now))
            .Where(listing => LinkedInJobPageClient.JobIdFrom(listing) is not null)
            .Where(listing => string.IsNullOrWhiteSpace(listing.CompanyLogo) ||
                (options.FetchDescriptions && string.IsNullOrWhiteSpace(listing.Description)))
            .OrderByDescending(listing => newSet.Contains(listing))
            .ThenByDescending(listing => listing.Score)
            .ThenByDescending(listing => listing.PostedDate)
            .Take(maxPages)
            .ToList();
        if (candidates.Count == 0) return;

        var delay = TimeSpan.FromMilliseconds(Math.Max(0, jobSpyOptions?.Value.LinkedInPageDelayMilliseconds ?? 0));
        var retryDelay = TimeSpan.FromSeconds(Math.Max(0, jobSpyOptions?.Value.RateLimitRetryDelaySeconds ?? 0));
        var budget = TimeSpan.FromSeconds(Math.Max(0, jobSpyOptions?.Value.LinkedInPageBudgetSeconds ?? 0));
        var maxRetries = Math.Max(0, jobSpyOptions?.Value.RateLimitRetryCount ?? 0);
        var stepStarted = time.GetUtcNow();
        var lastCall = DateTimeOffset.MinValue;
        var updated = 0;
        var read = 0;
        var stopped = "";
        foreach (var listing in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var jobId = LinkedInJobPageClient.JobIdFrom(listing);
            if (jobId is null) continue;
            if (budget > TimeSpan.Zero && time.GetUtcNow() - stepStarted >= budget)
            {
                AddIssue(issues, new ScanIssue(
                    "info",
                    "linkedin",
                    null,
                    $"Stopped reading LinkedIn pages after {budget.TotalSeconds:0} s; {updated} listing{(updated == 1 ? "" : "s")} updated, the rest is read on the next scan."));
                break;
            }
            await UpdateStageAsync(db, run, $"Reading LinkedIn listing pages ({read + 1} of {candidates.Count})", cancellationToken);
            LinkedInPageResult result = new(LinkedInPageStatus.Failed, null);
            for (var attempt = 0; attempt <= maxRetries; attempt++)
            {
                if (lastCall != DateTimeOffset.MinValue)
                {
                    var wait = delay - (time.GetUtcNow() - lastCall);
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, cancellationToken);
                }
                lastCall = time.GetUtcNow();
                result = await linkedInPages.FetchAsync(jobId, cancellationToken);
                run.RequestsCount++;
                if (result.Status != LinkedInPageStatus.RateLimited) break;
                if (attempt >= maxRetries) break;
                await UpdateStageAsync(
                    db,
                    run,
                    $"Waiting for linkedin to slow down before reading more listing pages (attempt {attempt + 2})",
                    cancellationToken);
                if (retryDelay > TimeSpan.Zero)
                    await Task.Delay(TimeSpan.FromTicks(retryDelay.Ticks * (attempt + 1)), cancellationToken);
            }
            read++;
            if (result.Status == LinkedInPageStatus.Ok && result.Data is not null)
            {
                LinkedInPageMapping.Apply(listing, result.Data, options.FetchDescriptions);
                updated++;
                if (!string.IsNullOrWhiteSpace(result.Data.CompanyLogo) && companyLogos is not null)
                {
                    // The same employer posted other jobs (here or on other boards): give them
                    // the logo too and remember it for later scans.
                    await companyLogos.RememberAsync(
                        db, listing.Company, result.Data.CompanyLogo, "linkedin-job", existing, cancellationToken);
                }
                continue;
            }
            if (result.Status == LinkedInPageStatus.RateLimited)
            {
                // Remember the block so the next scan's search does not walk into it either.
                MarkRateLimited("linkedin");
                stopped = $"LinkedIn stopped answering listing pages ({result.Error}); {updated} listing{(updated == 1 ? "" : "s")} updated, the rest is read on the next scan.";
                break;
            }
            if (result.Status == LinkedInPageStatus.Failed)
                logger.LogDebug("LinkedIn page read failed for {JobId}: {Error}", jobId, result.Error);
        }
        if (stopped.Length > 0) AddIssue(issues, new ScanIssue("info", "linkedin", null, stopped));
        logger.LogInformation(
            "Scan {RunId} read {Read} LinkedIn job pages ({Updated} updated) in {Elapsed:0.#} s",
            run.Id, read, updated, (time.GetUtcNow() - stepStarted).TotalSeconds);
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
        _ = NotifyScanAsync(workspace, run, WorkspaceJson.ReadProfile(workspace.ProfileJson), []);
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

    private async Task NotifyScanAsync(
        Workspace workspace,
        ScanRun run,
        SearchProfile profile,
        IReadOnlyList<Listing> strongNewListings)
    {
        if (telegram is null) return;
        try
        {
            await telegram.NotifyScanFinishedAsync(workspace, run, profile, strongNewListings, CancellationToken.None);
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Could not send the Telegram scan notification for run {RunId}", run.Id);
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

    private sealed record NewListing(Listing Listing, string Term, string SearchId);
}
