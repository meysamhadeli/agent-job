using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Assistant;
using AgentJob.Api.Features.Candidate;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.CoverLetters;
using AgentJob.Api.Features.Listings;
using AgentJob.Api.Features.Notifications;
using AgentJob.Api.Features.Profiles;
using AgentJob.Api.Features.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;

namespace AgentJob.Api.Features.Applications;

public sealed record FieldOptionDto(string Value, string Label);

public sealed record ApplicationQuestionDto(
    Guid Id,
    Guid AttemptId,
    Guid ListingId,
    string Label,
    string FieldType,
    IReadOnlyList<FieldOptionDto> Options,
    string Answer,
    bool Answered,
    DateTimeOffset CreatedAt,
    DateTimeOffset? AnsweredAt);

public sealed record ApplicationEvidenceDto(
    string Url,
    string PageTitle,
    int FieldsFilled,
    IReadOnlyList<ApplicationFilledField> FilledFields,
    IReadOnlyList<string> FilledLabels,
    IReadOnlyList<string> SkippedLabels,
    IReadOnlyList<string> Notes,
    string? ConfirmationText,
    DateTimeOffset? CapturedAt,
    bool SubmitClicked = false,
    bool Confirmed = false,
    bool Unconfirmed = false,
    string Ats = "");

public sealed record ApplicationAttemptDto(
    Guid Id,
    Guid ListingId,
    Guid WorkspaceId,
    string Mode,
    string Status,
    string CurrentUrl,
    string PageTitle,
    string Note,
    string Error,
    int FieldsFilled,
    IReadOnlyList<ApplicationQuestionDto> Questions,
    string ListingTitle,
    string Company,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    DateTimeOffset? UpdatedAt,
    ApplicationEvidenceDto? Evidence = null);

public sealed record StartApplicationRequest(string? Mode);

public sealed record ClearApplicationsResponseDto(int Removed);

public sealed record AnswerQuestionRequest(string? Answer);

public sealed record StartApplicationBatchRequest(
    string? Mode,
    IReadOnlyList<Guid>? ListingIds,
    string? Scope,
    int? Limit);

public sealed record ApplicationBatchItemDto(
    Guid Id,
    Guid ListingId,
    int Position,
    string Status,
    Guid? AttemptId,
    string Title,
    string Company,
    string Error,
    DateTimeOffset UpdatedAt);

public sealed record ApplicationBatchDto(
    Guid Id,
    Guid WorkspaceId,
    string Mode,
    string Scope,
    string Status,
    string Note,
    string Error,
    int TotalCount,
    int ProcessedCount,
    int SubmittedCount,
    int PreparedCount,
    int NeedsUserCount,
    int FailedCount,
    int SkippedCount,
    Guid? CurrentListingId,
    Guid? CurrentAttemptId,
    string CurrentTitle,
    string CurrentCompany,
    IReadOnlyList<ApplicationBatchItemDto> Items,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    DateTimeOffset? UpdatedAt);

public sealed class ApplicationService(
    IDbContextFactory<AgentJobDb> dbFactory,
    TimeProvider time,
    BrowserAutomation browser,
    SettingsService settings,
    StoragePaths paths,
    TelegramNotifier? telegram,
    AiAssistantService assistant,
    ILogger<ApplicationService> logger)
{
    private static readonly Regex ApplyButtonRegex = new(
        @"(?<![a-z0-9])(apply now|apply for this job|apply for this position|apply for this role|easy apply|apply|jetzt bewerben|bewerben|postuler|postular|başvur|solicitar)(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ApplyButtonExclude = new(
        @"(?<![a-z0-9])(filter|search|save|share|print|alerts?|similar|learn|company|sign in|log in|apply with|more)(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SubmitButtonExclude = new(
        @"(?<![a-z0-9])(cancel|back|previous|save|draft|upload|add|login|sign in|filter|search|close|remove|edit|delete|more|apply with)(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NextButtonRegex = new(
        @"(?<![a-z0-9])(next|continue|next step|continue application|weiter|suivant|siguiente|volgende|naste|dalej)(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NextButtonExclude = new(
        @"(?<![a-z0-9])(cancel|back|previous|submit|send|finish|close|skip|save|draft|login|sign in)(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ConcurrentDictionary<Guid, byte> _active = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _cancellations = new();
    private readonly ConcurrentDictionary<Guid, byte> _batchActive = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _batchCancellations = new();

    public bool IsActive(Guid attemptId) => _active.ContainsKey(attemptId);

    public async Task<ApplicationAttemptDto> StartAsync(
        Guid listingId,
        string? mode = null,
        CancellationToken cancellationToken = default)
    {
        // Review mode was removed: an attempt always fills the form and submits automatically.
        var resolvedMode = string.IsNullOrWhiteSpace(mode) ? "auto" : mode.Trim().ToLowerInvariant();
        if (resolvedMode == "review") resolvedMode = "auto";
        if (resolvedMode != "auto")
            throw new ValidationProblemException("Application mode must be auto.");

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var listing = await db.Listings.FirstOrDefaultAsync(l => l.Id == listingId, cancellationToken)
            ?? throw new NotFoundException("Listing not found.");
        if (listing.Status == ListingStatuses.Applied)
            throw new ConflictException("This listing is already marked as applied.");
        if (await db.ApplicationAttempts.AnyAsync(a => a.ListingId == listingId && a.Status == "submitted", cancellationToken))
            throw new ConflictException("An application for this listing was already submitted.");
        var active = await db.ApplicationAttempts
            .Where(a => a.ListingId == listingId &&
                (a.Status == "queued" || a.Status == "opening" || a.Status == "needs_user" ||
                 a.Status == "needs_input" || a.Status == "ready" || a.Status == "submitting"))
            .OrderByDescending(a => a.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (active is not null) return await MapAttemptAsync(db, active, cancellationToken);

        var workspace = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == listing.WorkspaceId, cancellationToken)
            ?? throw new NotFoundException("Workspace not found.");
        if (string.IsNullOrWhiteSpace(listing.CoverLetter))
        {
            var profile = WorkspaceJson.ReadProfile(workspace.ProfileJson);
            var today = DateOnly.FromDateTime(time.GetLocalNow().Date);
            listing.CoverLetter = CoverLetterGenerator.Generate(listing, workspace, profile, WorkspaceResume.ForAi(workspace), today);
            listing.CoverLetterUpdatedAt = time.GetUtcNow();
        }

        var now = time.GetUtcNow();
        var attempt = new ApplicationAttempt
        {
            Id = Guid.NewGuid(),
            ListingId = listing.Id,
            WorkspaceId = listing.WorkspaceId,
            Mode = resolvedMode,
            Status = "queued",
            Note = "Waiting to open the application page.",
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.ApplicationAttempts.Add(attempt);
        await db.SaveChangesAsync(cancellationToken);

        EnsureRunning(attempt.Id);
        return await MapAttemptAsync(db, attempt, cancellationToken);
    }

    public async Task<IReadOnlyList<ApplicationAttemptDto>> ListAsync(
        Guid? listingId = null,
        Guid? workspaceId = null,
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.ApplicationAttempts.AsNoTracking().AsQueryable();
        if (listingId is not null) query = query.Where(a => a.ListingId == listingId.Value);
        if (workspaceId is not null) query = query.Where(a => a.WorkspaceId == workspaceId.Value);
        var attempts = await query
            .OrderByDescending(a => a.CreatedAt)
            .Take(Math.Clamp(take <= 0 ? 50 : take, 1, 200))
            .ToListAsync(cancellationToken);
        return await MapAttemptsAsync(db, attempts, cancellationToken);
    }

    public async Task<ApplicationAttemptDto> GetAsync(Guid attemptId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var attempt = await db.ApplicationAttempts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken)
            ?? throw new NotFoundException("Application attempt not found.");
        return await MapAttemptAsync(db, attempt, cancellationToken);
    }

    public async Task<ApplicationAttemptDto> AnswerQuestionAsync(
        Guid questionId,
        string? answer,
        CancellationToken cancellationToken = default)
    {
        var text = (answer ?? "").Trim();
        if (text.Length == 0) throw new ValidationProblemException("Type an answer first.");
        if (text.Length > 4000) throw new ValidationProblemException("An answer can be at most 4000 characters.");
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var question = await db.ApplicationQuestions.FirstOrDefaultAsync(q => q.Id == questionId, cancellationToken)
            ?? throw new NotFoundException("Question not found.");
        var now = time.GetUtcNow();
        question.Answer = text;
        question.Answered = true;
        question.AnsweredAt = now;
        await CandidateService.SaveAnswerAsync(db, question.Label.Length > 0 ? question.Label : question.FieldKey, text, now, cancellationToken);
        // Save first, otherwise the remaining-question count still sees this question as unanswered.
        await db.SaveChangesAsync(cancellationToken);
        var remaining = await db.ApplicationQuestions
            .CountAsync(q => q.AttemptId == question.AttemptId && !q.Answered, cancellationToken);
        var attempt = await db.ApplicationAttempts.FirstOrDefaultAsync(a => a.Id == question.AttemptId, cancellationToken);
        if (attempt is not null && remaining == 0 && attempt.Status == "needs_input")
        {
            attempt.Status = "opening";
            attempt.Note = "Answers saved. Continuing the application.";
            attempt.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
        }
        if (attempt is null) throw new NotFoundException("Application attempt not found.");
        if (attempt.Status == "opening" || attempt.Status == "queued") EnsureRunning(attempt.Id);
        return await MapAttemptAsync(db, attempt, cancellationToken);
    }

    public async Task<ApplicationAttemptDto> ResumeAsync(Guid attemptId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var attempt = await db.ApplicationAttempts.FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken)
            ?? throw new NotFoundException("Application attempt not found.");
        if (attempt.Status is "cancelled" or "submitted")
            throw new ConflictException($"This application is already {attempt.Status}.");
        if (attempt.Status == "submitting")
            return await MapAttemptAsync(db, attempt, cancellationToken);
        var wasActive = IsActive(attemptId);
        if (!wasActive && attempt.Status is "failed" or "ready" or "needs_user" or "needs_input" or "queued" or "opening")
        {
            // A new task will reopen the page and continue from the saved facts and answers.
            if (attempt.Status == "failed")
            {
                attempt.Error = "";
                var listing = await db.Listings.AsNoTracking().FirstOrDefaultAsync(l => l.Id == attempt.ListingId, cancellationToken);
                if (listing?.Status == ListingStatuses.Applied)
                    throw new ConflictException("This listing is already marked as applied.");
            }
            attempt.Status = "queued";
            attempt.FinishedAt = null;
            attempt.Note = "Restarting the application.";
        }
        else
        {
            attempt.Status = "opening";
            attempt.Note = "Continuing after your input.";
        }
        attempt.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        EnsureRunning(attemptId);
        return await MapAttemptAsync(db, attempt, cancellationToken);
    }

    public async Task<ApplicationAttemptDto> SubmitAsync(Guid attemptId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var attempt = await db.ApplicationAttempts.FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken)
            ?? throw new NotFoundException("Application attempt not found.");
        if (attempt.Status is "submitted" or "cancelled")
            throw new ConflictException($"This application is already {attempt.Status}.");
        if (attempt.Status is "needs_user" or "needs_input")
            throw new ConflictException("Resolve the open question or sign-in first, then submit.");
        attempt.Status = "submit_requested";
        attempt.Note = "Submitting the application.";
        attempt.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        EnsureRunning(attemptId);
        return await MapAttemptAsync(db, attempt, cancellationToken);
    }

    public async Task<ApplicationAttemptDto> CancelAsync(Guid attemptId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var attempt = await db.ApplicationAttempts.FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken)
            ?? throw new NotFoundException("Application attempt not found.");
        if (attempt.Status == "submitted")
            throw new ConflictException("This application was already submitted.");
        if (_cancellations.TryGetValue(attemptId, out var cts))
        {
            try { cts.Cancel(); } catch { /* already disposed */ }
        }
        if (attempt.Status != "cancelled")
        {
            attempt.Status = "cancelled";
            attempt.Note = "Cancelled.";
            attempt.FinishedAt = time.GetUtcNow();
            attempt.UpdatedAt = time.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
        }
        return await MapAttemptAsync(db, attempt, cancellationToken);
    }

    /// <summary>Stops a running attempt and removes it from the queue together with its questions.</summary>
    public async Task<bool> DeleteAsync(Guid attemptId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var attempt = await db.ApplicationAttempts.FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken);
        if (attempt is null) return false;
        if (_cancellations.TryGetValue(attemptId, out var cts))
        {
            try { cts.Cancel(); } catch { /* already disposed */ }
        }
        var questions = await db.ApplicationQuestions.Where(q => q.AttemptId == attemptId).ToListAsync(cancellationToken);
        db.ApplicationQuestions.RemoveRange(questions);
        var items = await db.ApplicationBatchItems.Where(i => i.AttemptId == attemptId).ToListAsync(cancellationToken);
        foreach (var item in items) item.AttemptId = null;
        db.ApplicationAttempts.Remove(attempt);
        await db.SaveChangesAsync(cancellationToken);
        _active.TryRemove(attemptId, out _);
        return true;
    }

    /// <summary>Removes every application attempt of one workspace from the queue.</summary>
    public async Task<int> ClearAsync(Guid workspaceId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var attempts = await db.ApplicationAttempts.Where(a => a.WorkspaceId == workspaceId).ToListAsync(cancellationToken);
        if (attempts.Count == 0) return 0;
        var ids = attempts.Select(a => a.Id).ToHashSet();
        foreach (var id in ids)
        {
            if (_cancellations.TryGetValue(id, out var cts))
            {
                try { cts.Cancel(); } catch { /* already disposed */ }
            }
        }
        var questions = await db.ApplicationQuestions.Where(q => ids.Contains(q.AttemptId)).ToListAsync(cancellationToken);
        db.ApplicationQuestions.RemoveRange(questions);
        var items = await db.ApplicationBatchItems
            .Where(i => i.AttemptId != null && ids.Contains(i.AttemptId.Value))
            .ToListAsync(cancellationToken);
        foreach (var item in items) item.AttemptId = null;
        db.ApplicationAttempts.RemoveRange(attempts);
        await db.SaveChangesAsync(cancellationToken);
        foreach (var id in ids) _active.TryRemove(id, out _);
        return attempts.Count;
    }

    public async Task RecoverInterruptedAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();
        var active = await db.ApplicationAttempts
            .Where(a => a.Status == "queued" || a.Status == "opening" || a.Status == "needs_user" ||
                        a.Status == "needs_input" || a.Status == "ready" || a.Status == "submitting")
            .ToListAsync(cancellationToken);
        // Attempts that were already waiting for the user keep their status so they stay in the
        // "Needs you" section. Attempts that were mid-run become needs-user as well (they can be
        // resumed) instead of being reported as failed.
        foreach (var attempt in active.Where(a => a.Status is not ("needs_user" or "needs_input")))
        {
            attempt.Status = "needs_user";
            attempt.Error = "";
            attempt.Note = "The app closed before this application finished. Click Resume automation to continue.";
            attempt.FinishedAt = null;
            attempt.UpdatedAt = now;
        }
        var interruptedIds = active.Select(a => a.Id).ToHashSet();
        var batches = await db.ApplicationBatches
            .Where(b => b.Status == "queued" || b.Status == "running")
            .ToListAsync(cancellationToken);
        var batchIds = batches.Select(b => b.Id).ToList();
        var runningItems = batchIds.Count == 0
            ? []
            : await db.ApplicationBatchItems
                .Where(i => batchIds.Contains(i.BatchId) && i.Status == "running")
                .ToListAsync(cancellationToken);
        foreach (var batch in batches)
        {
            batch.Status = "paused";
            batch.Note = "Interrupted when the app closed. Resume the batch to continue.";
            batch.UpdatedAt = now;
        }
        foreach (var item in runningItems)
        {
            if (item.AttemptId is not null && interruptedIds.Contains(item.AttemptId.Value))
            {
                item.Status = "needs_user";
            }
            else
            {
                item.Status = "queued";
                item.AttemptId = null;
            }
            item.UpdatedAt = now;
        }
        if (active.Count == 0 && batches.Count == 0) return;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> HasSubmittedAsync(Guid listingId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.ApplicationAttempts.AnyAsync(a => a.ListingId == listingId && a.Status == "submitted", cancellationToken);
    }

    private void EnsureRunning(Guid attemptId)
    {
        if (_active.ContainsKey(attemptId)) return;
        _ = Task.Run(() => RunAttemptAsync(attemptId));
    }

    private async Task RunAttemptAsync(Guid attemptId)
    {
        if (!_active.TryAdd(attemptId, 0)) return;
        var cts = new CancellationTokenSource();
        _cancellations[attemptId] = cts;
        try
        {
            await ExecuteAttemptAsync(attemptId, cts.Token);
        }
        catch (OperationCanceledException)
        {
            await SetStatusAsync(attemptId, "cancelled", "Cancelled.", null, CancellationToken.None);
        }
        catch (Exception error) when (BrowserAutomation.IsTargetClosedError(error))
        {
            logger.LogInformation(error, "Application attempt {AttemptId} stopped because the automation browser was closed", attemptId);
            await HandleBrowserClosedAsync(attemptId, CancellationToken.None);
        }
        catch (Exception error)
        {
            logger.LogError(error, "Application attempt {AttemptId} stopped unexpectedly", attemptId);
            await SetFailedAsync(attemptId, "The application stopped unexpectedly: " + error.Message, null, null, CancellationToken.None);
        }
        finally
        {
            _active.TryRemove(attemptId, out _);
            if (_cancellations.TryRemove(attemptId, out var source)) source.Dispose();
        }
    }

    private async Task ExecuteAttemptAsync(Guid attemptId, CancellationToken cancellationToken)
    {
        IPage? page = null;
        string? learnAtsName = null;
        AtsPlaybook? learnPlaybook = null;
        string? learnUrl = null;
        string? learnTitle = null;
        string? learnCompany = null;
        string? learnOutcome = null;
        var learnDetail = "";
        PageSnapshot? lastSnapshot = null;
        try
        {
            var started = await SetStatusAsync(attemptId, "opening", "Opening the application page.", null, cancellationToken);
            if (started is null || started.Status is "cancelled" or "submitted") return;

            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var listing = await db.Listings.AsNoTracking().FirstOrDefaultAsync(l => l.Id == started.ListingId, cancellationToken);
            var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == started.WorkspaceId, cancellationToken);
            var attempt = await db.ApplicationAttempts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken);
            if (listing is null || workspace is null || attempt is null) return;
            var ats = AtsDetector.DetectForListing(listing.DirectUrl, listing.JobUrl);
            var url = !string.IsNullOrWhiteSpace(listing.DirectUrl) ? listing.DirectUrl! : listing.JobUrl;
            if (string.IsNullOrWhiteSpace(url))
            {
                await SetFailedAsync(attemptId, "This listing has no URL to open.", null, null, cancellationToken);
                return;
            }
            if (listing.Liveness == "expired")
            {
                await SetFailedAsync(attemptId,
                    "This posting is marked expired by the liveness check. Open the posting, then re-check liveness before applying.",
                    null, null, cancellationToken);
                return;
            }

            var playbooks = AtsSkills.Current;
            var hasDirectUrl = !string.IsNullOrWhiteSpace(listing.DirectUrl);
            // A direct employer/ATS link must not inherit the job board's skill (for example the
            // LinkedIn account-wall rules) just because the listing was found on that board.
            var vendorPlaybook = hasDirectUrl ? playbooks.Resolve(url) : playbooks.Resolve(url, ats);
            var atsName = vendorPlaybook?.Name ?? (hasDirectUrl ? "generic" : ats);
            learnAtsName = atsName;
            learnPlaybook = vendorPlaybook;
            learnUrl = url;
            learnTitle = listing.Title;
            learnCompany = listing.Company ?? "";
            // Every attempt inherits the generic base skill; the vendor skill adds site specifics on top.
            var playbook = playbooks.Effective(vendorPlaybook);
            var submitRegex = AtsPlaybookRegex.SubmitRegex(playbook);
            var appSettings = await settings.GetAsync(cancellationToken);
            var autofill = FormAutofillDictionary.FromJson(
                appSettings.AutofillFieldPatternsJson,
                appSettings.AutofillOptionSynonymsJson);

            page = await browser.OpenPageAsync(cancellationToken);
            if (!await NavigateAsync(page, url, listing.JobUrl, cancellationToken))
            {
                if (IsPageClosed(page))
                {
                    await HandleBrowserClosedAsync(attemptId, cancellationToken);
                    return;
                }
                await SetFailedAsync(attemptId, $"Failed — page could not be opened: {Clip(url, 120)} did not load (connection closed, timeout, or blocked). Check the posting URL in the automation browser.", null, null, cancellationToken);
                return;
            }

            var applyClicks = 0;
            var fieldsReady = false;
            var stepsAdvanced = 0;
            var submitClicked = false;
            var submitRetried = false;
            var triedApplyUrl = false;
            ApplicationEvidence? lastEvidence = null;
            var guard = 0;
            while (guard++ < 25)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsPageClosed(page))
                {
                    await HandleBrowserClosedAsync(attemptId, cancellationToken);
                    return;
                }
                var current = await LoadAttemptAsync(attemptId, cancellationToken);
                if (current is null || current.Status is "cancelled" or "submitted") return;

                var snapshot = await browser.ReadPageAsync(page, cancellationToken);
                lastSnapshot = snapshot;
                await TrackPageAsync(attemptId, snapshot, cancellationToken);

                // A listing page often redirects to the real ATS host (apply link, embed, SPA).
                // Adopt a matching skill there so learned knowledge still applies on this attempt.
                if (vendorPlaybook is null && !string.IsNullOrWhiteSpace(snapshot.Url))
                {
                    var resolved = AtsSkills.Current.Resolve(snapshot.Url);
                    if (resolved is not null)
                    {
                        vendorPlaybook = resolved;
                        atsName = resolved.Name;
                        learnAtsName = atsName;
                        learnPlaybook = resolved;
                        playbook = AtsSkills.Current.Effective(resolved);
                        submitRegex = AtsPlaybookRegex.SubmitRegex(playbook);
                        logger.LogInformation("ATS skill “{Name}” matched after redirect to {Url} (attempt {AttemptId})", resolved.Name, snapshot.Url, attemptId);
                    }
                }

                if (IsConfirmed(snapshot, playbook))
                {
                    await MarkSubmittedCoreAsync(attemptId, $"Applied — submission confirmed: the site showed a confirmation page at {DescribePage(snapshot)}.", snapshot, null, cancellationToken, atsName);
                    return;
                }
                if (snapshot.AlreadyApplied)
                {
                    await SetFailedAsync(attemptId, $"Failed — already applied: the posting says you have already applied ({DescribePage(snapshot)}). AgentJob did not fill or submit again. Check the posting before continuing.", snapshot, null, cancellationToken);
                    return;
                }
                // General ATS rule — account gate BEFORE filling anything: a visible password field
                // (email/username + password), a sign-in/registration wall, or a CAPTCHA stops the
                // attempt immediately as Needs you. Nothing is filled or submitted, so it stays fast.
                var accountWall = playbook?.IsAccountWall(snapshot.Url) == true;
                var accountDescriptor = AccountGateDescriptor(snapshot, accountWall);
                if (snapshot.CaptchaSuspected || accountDescriptor is not null)
                {
                    learnOutcome = snapshot.CaptchaSuspected ? "captcha" : "needs_account";
                    learnDetail = snapshot.CaptchaSuspected
                        ? "A CAPTCHA/anti-bot check blocked the page before the application form."
                        : $"Account gate: {accountDescriptor} detected before filling; nothing was filled.";
                    var reason = snapshot.CaptchaSuspected
                        ? $"Needs you — anti-bot CAPTCHA check: {DescribePage(snapshot)}. AgentJob did not fill or submit the form. Complete the CAPTCHA in the automation browser window, then click Resume automation."
                        : $"Needs you — account required ({accountDescriptor}): {DescribePage(snapshot)}. AgentJob did not fill or submit anything. Sign in or register in the automation browser window, then click Resume automation.";
                    await SetStatusAsync(attemptId, "needs_user", reason, snapshot, cancellationToken);
                    await NotifyAsync($"AgentJob needs you: {reason} ({listing.Title} at {listing.Company})", cancellationToken);
                    var next = await WaitForStatusChangeAsync(attemptId, "needs_user", TimeSpan.FromMinutes(30), cancellationToken, page);
                    if (next is null or WaitTimedOut) return;
                    if (next is "cancelled" or "submitted") return;
                    if (next == "submit_requested") fieldsReady = true;
                    continue;
                }

                if (!fieldsReady)
                {
                    if (!HasApplicationFields(snapshot))
                    {
                        var applyControl = FindControl(snapshot, ApplyButtonRegex, ApplyButtonExclude, preferSubmit: false);
                        if (applyControl is not null && applyClicks < 2)
                        {
                            var target = applyControl.Href;
                            if (applyControl.Kind == "link" && TryAbsoluteHttp(target) && !SameDocument(target, snapshot.Url))
                                await NavigateAsync(page, target, null, cancellationToken);
                            else
                                await browser.ClickControlAsync(page, applyControl.Key, cancellationToken);
                            applyClicks++;
                            await Task.Delay(500, cancellationToken);
                            snapshot = await WaitForFieldsAsync(page, cancellationToken, TimeSpan.FromSeconds(3));
                            if (!HasApplicationFields(snapshot)) continue;
                        }
                        else
                        {
                            var applyTarget = triedApplyUrl ? null : playbook?.ApplyUrl(snapshot.Url);
                            if (applyTarget is not null)
                            {
                                triedApplyUrl = true;
                                await NavigateAsync(page, applyTarget, null, cancellationToken);
                                await Task.Delay(400, cancellationToken);
                            }
                            snapshot = await WaitForFieldsAsync(page, cancellationToken, TimeSpan.FromSeconds(3));
                        }
                    }

                    // Clicking apply can reveal a sign-in/registration page (password field). Re-check the
                    // account gate before mapping or filling anything; the top of the loop tags it Needs you.
                    if (snapshot.CaptchaSuspected || AccountGateDescriptor(snapshot, playbook?.IsAccountWall(snapshot.Url) == true) is not null)
                        continue;

                    if (!HasApplicationFields(snapshot))
                    {
                        if (snapshot.LoginSuspected || playbook?.IsAccountWall(snapshot.Url) == true)
                        {
                            learnOutcome = "needs_account";
                            learnDetail = "No application form; the page asked to sign in or register an account.";
                            var signInReason = $"Needs you — account required: no application form was found; the page asks to sign in or register ({DescribePage(snapshot)}). AgentJob did not fill or submit anything. Sign in or register in the automation browser window, then click Resume automation.";
                            await SetStatusAsync(attemptId, "needs_user", signInReason, snapshot, cancellationToken);
                            await NotifyAsync($"AgentJob needs you: {signInReason} ({listing.Title} at {listing.Company})", cancellationToken);
                            var afterSignIn = await WaitForStatusChangeAsync(attemptId, "needs_user", TimeSpan.FromMinutes(30), cancellationToken, page);
                            if (afterSignIn is null or WaitTimedOut) return;
                            if (afterSignIn is "cancelled" or "submitted") return;
                            if (afterSignIn == "submit_requested") fieldsReady = true;
                            continue;
                        }
                        var attemptsMade = $"{applyClicks} apply click{(applyClicks == 1 ? "" : "s")}" + (triedApplyUrl ? " and a direct apply path" : "");
                        await SetFailedAsync(attemptId, $"Failed — no form found: no application form fields were found on {DescribePage(snapshot)} after {attemptsMade}. Nothing was filled. Open the posting in the automation browser to check.", snapshot, null, cancellationToken);
                        learnOutcome = "no_form";
                        learnDetail = "No application form fields were found on the page reached from the listing URL.";
                        return;
                    }

                    var state = await LoadStateAsync(attemptId, cancellationToken);
                    if (state is null) return;
                    var country = CountryNames.ForCode(WorkspaceJson.ReadProfile(state.Workspace.ProfileJson).Country) ?? "";
                    var mapping = ApplicationFormMapper.Map(snapshot, state.Candidate, state.Answers, state.CoverLetter, country, autofill, playbook);
                    mapping = await ApplyAiFieldFillsAsync(state, snapshot, mapping, playbook?.Guidance, cancellationToken);
                    await SyncQuestionsAsync(attemptId, state.Listing.Id, mapping.Questions, cancellationToken);
                    var pending = await GetUnansweredQuestionsAsync(attemptId, cancellationToken);
                    if (pending.Count > 0)
                    {
                        var aiAnswers = await TryDraftQuestionAnswersAsync(state, pending, playbook?.Guidance, cancellationToken);
                        if (aiAnswers.Count > 0)
                        {
                            // Answers were saved as candidate answers; re-map so they become fills on this pass.
                            state = await LoadStateAsync(attemptId, cancellationToken);
                            if (state is null) return;
                            var aiMapping = ApplicationFormMapper.Map(snapshot, state.Candidate, state.Answers, state.CoverLetter, country, autofill, playbook);
                            var updatedNotes = aiMapping.Notes.ToList();
                            updatedNotes.Add($"AI assistant answered {aiAnswers.Count} question{(aiAnswers.Count == 1 ? "" : "s")} from candidate facts: {string.Join(", ", aiAnswers.Take(4))}.");
                            mapping = await ApplyAiFieldFillsAsync(state, snapshot, aiMapping with { Notes = updatedNotes }, playbook?.Guidance, cancellationToken);
                            await SyncQuestionsAsync(attemptId, state.Listing.Id, mapping.Questions, cancellationToken);
                            pending = await GetUnansweredQuestionsAsync(attemptId, cancellationToken);
                        }
                    }
                    var skippedResumeUpload = false;
                    if (!appSettings.AutoAttachResume && mapping.Fills.Any(field => field.Kind == "file"))
                    {
                        skippedResumeUpload = true;
                        var manualNotes = mapping.Notes.ToList();
                        manualNotes.Add("Resume upload is set to manual in Settings, so file uploads were left for you.");
                        mapping = mapping with
                        {
                            Fills = mapping.Fills.Where(field => field.Kind != "file").ToList(),
                            Notes = manualNotes,
                        };
                    }
                    if (pending.Count > 0)
                    {
                        var questionList = string.Join(", ", pending.Select(question => Clip(string.IsNullOrWhiteSpace(question.Label) ? question.FieldKey : question.Label, 60)).Take(4));
                        var note = $"Needs you — answer {pending.Count} question{(pending.Count == 1 ? "" : "s")} before AgentJob can submit: {questionList}. Nothing was submitted yet. Answer below, then click Resume automation.";
                        await SetStatusAsync(attemptId, "needs_input", note, snapshot, cancellationToken);
                        await NotifyQuestionsAsync(state, pending, cancellationToken);
                        var next = await WaitForStatusChangeAsync(attemptId, "needs_input", TimeSpan.FromMinutes(60), cancellationToken, page);
                        if (next is null or WaitTimedOut) return;
                        if (next is "cancelled" or "submitted") return;
                        if (next == "submit_requested") fieldsReady = true;
                        continue;
                    }

                    string? cvPath = null;
                    string? coverPath = null;
                    if (mapping.Fills.Any(field => field.Kind == "file" && field.Value == "{cv}"))
                    {
                        cvPath = ResolveCvPath(state.Workspace);
                        if (string.IsNullOrWhiteSpace(cvPath) || !File.Exists(cvPath))
                        {
                            await SetFailedAsync(attemptId, "Upload a CV file to this workspace before applying.", snapshot, null, cancellationToken);
                            return;
                        }
                    }
                    if (mapping.Fills.Any(field => field.Kind == "file" && field.Value == "{cover}"))
                    {
                        coverPath = await PrepareCoverLetterPdfAsync(state.Listing, cancellationToken);
                        if (coverPath is null)
                        {
                            var withoutCover = mapping.Fills
                                .Where(field => !(field.Kind == "file" && field.Value == "{cover}"))
                                .ToList();
                            var coverNotes = mapping.Notes.ToList();
                            coverNotes.Add("No cover letter text is available yet, so the cover letter upload was skipped.");
                            mapping = mapping with { Fills = withoutCover, Notes = coverNotes };
                        }
                    }

                    var fillResult = await FillFieldsAsync(page, mapping.Fills, cvPath, coverPath, atsName, cancellationToken);
                    if (coverPath is not null)
                    {
                        try { File.Delete(coverPath); } catch { /* temp file */ }
                        coverPath = null;
                    }
                    var evidence = BuildEvidence(snapshot, mapping, fillResult, atsName);
                    lastEvidence = evidence;
                    await SaveEvidenceAsync(attemptId, evidence, cancellationToken);
                    if (mapping.Fills.Count > 0 && fillResult.Filled == 0)
                    {
                        learnOutcome = "fill_failed";
                        learnDetail = $"Autofill could not fill any of {mapping.Fills.Count} fields; failed: {string.Join(", ", fillResult.Failed.Take(8))}";
                        await SetFailedAsync(attemptId, $"Failed — nothing filled: none of the {mapping.Fills.Count} mapped field{(mapping.Fills.Count == 1 ? "" : "s")} could be filled on {DescribePage(snapshot)}: {string.Join(", ", fillResult.Failed.Take(4))}. Open the page in the automation browser and fill them manually.", snapshot, evidence, cancellationToken);
                        return;
                    }
                    if (fillResult.Failed.Count > 0)
                    {
                        learnOutcome = "fill_issues";
                        learnDetail = $"Autofill collected {fillResult.Filled} field(s) but these failed: {string.Join(", ", fillResult.Failed.Take(8))}";
                        var note = $"Needs you — filled {fillResult.Filled} field{(fillResult.Filled == 1 ? "" : "s")} on {DescribePage(snapshot)}, but {fillResult.Failed.Count} field{(fillResult.Failed.Count == 1 ? "" : "s")} need attention: {string.Join(", ", fillResult.Failed.Take(4))}. Nothing was submitted. Fix them in the automation browser window, then click Resume automation.";
                        await SetStatusAsync(attemptId, "needs_user", note, snapshot, evidence, cancellationToken);
                        await NotifyAsync($"AgentJob needs you: {note} ({listing.Title} at {listing.Company})", cancellationToken);
                        var next = await WaitForStatusChangeAsync(attemptId, "needs_user", TimeSpan.FromMinutes(30), cancellationToken, page);
                        if (next is null or WaitTimedOut) return;
                        if (next is "cancelled" or "submitted") return;
                        if (next == "opening")
                        {
                            fieldsReady = true;
                            continue;
                        }
                        if (next == "submit_requested")
                        {
                            fieldsReady = true;
                            continue;
                        }
                        continue;
                    }
                    if (skippedResumeUpload)
                    {
                        var resumeNote = $"Needs you — resume upload is set to manual in Settings, so the CV upload on {DescribePage(snapshot)} was left empty. Nothing was submitted. Upload your resume in the automation browser window, then click Resume automation.";
                        await SetStatusAsync(attemptId, "needs_user", resumeNote, snapshot, evidence, cancellationToken);
                        await NotifyAsync($"AgentJob needs you: {resumeNote} ({listing.Title} at {listing.Company})", cancellationToken);
                        var resumeNext = await WaitForStatusChangeAsync(attemptId, "needs_user", TimeSpan.FromMinutes(30), cancellationToken, page);
                        if (resumeNext is null or WaitTimedOut) return;
                        if (resumeNext is "cancelled" or "submitted") return;
                        fieldsReady = true;
                        continue;
                    }
                    var postFill = await browser.ReadPageAsync(page, cancellationToken);
                    lastSnapshot = postFill;
                    if (!IsConfirmed(postFill, playbook) && stepsAdvanced < 6 &&
                        FindControl(postFill, submitRegex, SubmitButtonExclude, preferSubmit: true) is null)
                    {
                        var nextControl = FindControl(postFill, NextButtonRegex, NextButtonExclude, preferSubmit: false);
                        if (nextControl is not null)
                        {
                            var signature = string.Join("|", postFill.Fields.Select(f => f.Label + ":" + f.Type));
                            await browser.ClickControlAsync(page, nextControl.Key, cancellationToken);
                            stepsAdvanced++;
                            await Task.Delay(500, cancellationToken);
                            var nextStep = await WaitForFieldsAsync(page, cancellationToken, TimeSpan.FromSeconds(4));
                            var nextSignature = string.Join("|", nextStep.Fields.Select(f => f.Label + ":" + f.Type));
                            if (nextStep.Fields.Count > 0 && nextSignature != signature &&
                                !nextStep.SuccessSuspected && !nextStep.CaptchaSuspected)
                            {
                                fieldsReady = false;
                                continue;
                            }
                        }
                    }
                    fieldsReady = true;
                    continue;
                }

                // Fields are filled (or the user handled the remaining ones): submit automatically.
                var runState = await LoadStateAsync(attemptId, cancellationToken);
                if (runState is null) return;

                if (await HasSubmittedAsync(runState.Listing.Id, cancellationToken))
                {
                    await SetFailedAsync(attemptId, "This listing was already submitted in another run.", snapshot, null, cancellationToken);
                    return;
                }

                snapshot = await browser.ReadPageAsync(page, cancellationToken);
                if (IsConfirmed(snapshot, playbook))
                {
                    await MarkSubmittedCoreAsync(attemptId, $"Applied — submission confirmed: the site showed a confirmation page at {DescribePage(snapshot)}.", snapshot, null, cancellationToken, atsName);
                    return;
                }
                if (submitClicked)
                {
                    var guardEvidence = UnconfirmedEvidence(lastEvidence, snapshot, atsName);
                    lastEvidence = guardEvidence;
                    await SaveEvidenceAsync(attemptId, guardEvidence, cancellationToken);
                    var guardNote = $"Needs you — submit was clicked but no confirmation was detected on {DescribePage(snapshot)}. AgentJob will not click submit again automatically. Check {runState.Listing.Title} at {runState.Listing.Company} in the automation browser, then click Resume automation once you know the outcome.";
                    await SetStatusAsync(attemptId, "needs_user", guardNote, snapshot, guardEvidence, cancellationToken);
                    await NotifyAsync($"AgentJob needs you: {guardNote}", cancellationToken);
                    var guardNext = await WaitForStatusChangeAsync(attemptId, "needs_user", TimeSpan.FromMinutes(30), cancellationToken, page);
                    if (guardNext is null or WaitTimedOut) return;
                    if (guardNext is "cancelled" or "submitted") return;
                    submitClicked = false;
                    if (guardNext == "opening") fieldsReady = false;
                    continue;
                }
                var submitControl = FindControl(snapshot, submitRegex, SubmitButtonExclude, preferSubmit: true);
                if (submitControl is null)
                {
                    var disabledSubmit = snapshot.Controls
                        .FirstOrDefault(control => control.Disabled && control.Kind is "button" or "link" &&
                            control.Text.Trim().Length > 0 && submitRegex.IsMatch(control.Text) && !SubmitButtonExclude.IsMatch(control.Text));
                    if (disabledSubmit is not null)
                    {
                        // A disabled submit button usually means the site is waiting on a CAPTCHA/Cloudflare widget.
                        await browser.WaitForAutoCaptchaAsync(page, TimeSpan.FromSeconds(6), cancellationToken);
                        snapshot = await browser.ReadPageAsync(page, cancellationToken);
                        lastSnapshot = snapshot;
                        submitControl = FindControl(snapshot, submitRegex, SubmitButtonExclude, preferSubmit: true);
                    }
                    if (submitControl is null)
                    {
                        var submitText = disabledSubmit is null ? "" : disabledSubmit.Text.Trim();
                        learnOutcome = "no_submit_button";
                        learnDetail = disabledSubmit is not null
                            ? $"No enabled submit button; the control “{submitText}” is disabled on the page (often waiting for a CAPTCHA/Cloudflare check)."
                            : "No enabled submit button matching the submit labels was found on the page.";
                        var note = disabledSubmit is not null
                            ? $"Needs you — submit button “{submitText}” is disabled on {DescribePage(snapshot)}, which usually means the page is waiting for a CAPTCHA/Cloudflare check. AgentJob did not submit. Complete the check in the automation browser window, then click Resume automation."
                            : $"Needs you — no enabled submit button was detected on {DescribePage(snapshot)}. AgentJob did not submit. Submit the form in the automation browser window, then click Resume automation.";
                        await SetStatusAsync(attemptId, "needs_user", note, snapshot, null, cancellationToken);
                        await NotifyAsync($"AgentJob needs you: {note} ({runState.Listing.Title} at {runState.Listing.Company})", cancellationToken);
                        var next = await WaitForStatusChangeAsync(attemptId, "needs_user", TimeSpan.FromMinutes(30), cancellationToken, page);
                        if (next is null or WaitTimedOut) return;
                        if (next is "cancelled" or "submitted") return;
                        continue;
                    }
                }

                var captchaWait = await browser.WaitForAutoCaptchaAsync(page, TimeSpan.FromSeconds(6), cancellationToken);
                if (captchaWait.Present && !captchaWait.Solved)
                {
                    logger.LogWarning("Self-solving captcha stayed unsolved for attempt {AttemptId} after {Waited}ms: {Stages}",
                        attemptId, captchaWait.WaitedMs, string.Join(" -> ", captchaWait.Stages ?? []));
                    var captchaNote = $"Needs you — anti-bot CAPTCHA check is still running on {DescribePage(snapshot)}. AgentJob did not submit. Complete the CAPTCHA in the automation browser window, then click Resume automation.";
                    await SetStatusAsync(attemptId, "needs_user", captchaNote, snapshot, null, cancellationToken);
                    await NotifyAsync($"AgentJob needs you: {captchaNote} ({runState.Listing.Title} at {runState.Listing.Company})", cancellationToken);
                    var afterCaptcha = await WaitForStatusChangeAsync(attemptId, "needs_user", TimeSpan.FromMinutes(30), cancellationToken, page);
                    if (afterCaptcha is null or WaitTimedOut) return;
                    if (afterCaptcha is "cancelled" or "submitted") return;
                    fieldsReady = true;
                    continue;
                }
                if (captchaWait.Present && captchaWait.Solved)
                {
                    // The widget posts its solution to the site asynchronously; give it a moment to land.
                    await Task.Delay(900, cancellationToken);
                }

                await SetStatusAsync(attemptId, "submitting", "Submitting the application.", snapshot, null, cancellationToken);
                submitClicked = true;
                logger.LogInformation("Clicking submit control “{Text}” ({Kind}/{Type}) for attempt {AttemptId}",
                    submitControl.Text.Trim(), submitControl.Kind, submitControl.ControlType, attemptId);
                await browser.ClickControlAsync(page, submitControl.Key, cancellationToken);
                var result = await WaitForSubmissionAsync(page, cancellationToken, TimeSpan.FromSeconds(25), playbook);
                lastSnapshot = result.Snapshot;
                await TrackPageAsync(attemptId, result.Snapshot, cancellationToken);
                if (!IsConfirmed(result.Snapshot, playbook) && !submitRetried &&
                    HasApplicationFields(result.Snapshot) && result.Snapshot.Url == snapshot.Url)
                {
                    // Submitting may have raced a self-solving captcha. Wait for the widget to finish,
                    // then either click submit once more or fill the form again if the site reset it.
                    var settle = await browser.WaitForAutoCaptchaAsync(page, TimeSpan.FromSeconds(6), cancellationToken);
                    if (settle.Present && settle.Solved)
                    {
                        submitRetried = true;
                        var refreshed = await browser.ReadPageAsync(page, cancellationToken);
                        var stillFilled = refreshed.Fields.Any(field => IsApplicationField(field) && (field.Checked || !string.IsNullOrWhiteSpace(field.Value)));
                        var again = FindControl(refreshed, submitRegex, SubmitButtonExclude, preferSubmit: true);
                        if (stillFilled && again is not null)
                        {
                            await SetStatusAsync(attemptId, "submitting", "Submitting the application again after the captcha check finished.", refreshed, null, cancellationToken);
                            await browser.ClickControlAsync(page, again.Key, cancellationToken);
                            result = await WaitForSubmissionAsync(page, cancellationToken, TimeSpan.FromSeconds(25), playbook);
                            await TrackPageAsync(attemptId, result.Snapshot, cancellationToken);
                        }
                        else if (!stillFilled)
                        {
                            submitClicked = false;
                            fieldsReady = false;
                            await SetStatusAsync(attemptId, "opening", "The site reset the form after the first submit; filling it again.", refreshed, null, cancellationToken);
                            continue;
                        }
                    }
                }
                if (!IsConfirmed(result.Snapshot, playbook) && HasApplicationFields(result.Snapshot))
                {
                    // The site may have rejected some values with its own validation messages
                    // (wrong phone format, salary must be digits, ...). Read those messages, let the
                    // AI correct just those fields, and submit again before bothering the user.
                    for (var repairRound = 0; repairRound < 2; repairRound++)
                    {
                        var rejected = RejectedFields(result.Snapshot);
                        if (rejected.Count == 0) break;
                        logger.LogInformation("Submit was rejected by validation for attempt {AttemptId}: {Fields}",
                            attemptId, string.Join(" | ", rejected.Select(field =>
                                $"{AiShorten(field.Label, 60)} = “{AiShorten(field.Value, 40)}” ({AiShorten(field.Error, 90)})")));
                        var repaired = await RepairRejectedFieldsAsync(runState, result.Snapshot, rejected, playbook?.Guidance, page, cancellationToken);
                        if (!repaired) break;
                        var refreshed = await browser.ReadPageAsync(page, cancellationToken);
                        var again = FindControl(refreshed, submitRegex, SubmitButtonExclude, preferSubmit: true);
                        if (again is null) break;
                        await SetStatusAsync(attemptId, "submitting", "Corrected the values the site rejected and submitting again.", refreshed, null, cancellationToken);
                        await browser.ClickControlAsync(page, again.Key, cancellationToken);
                        result = await WaitForSubmissionAsync(page, cancellationToken, TimeSpan.FromSeconds(25), playbook);
                        lastSnapshot = result.Snapshot;
                        await TrackPageAsync(attemptId, result.Snapshot, cancellationToken);
                        if (IsConfirmed(result.Snapshot, playbook)) break;
                    }
                }
                if (IsConfirmed(result.Snapshot, playbook))
                {
                    await MarkSubmittedCoreAsync(attemptId, $"Applied — submission confirmed: the site showed a confirmation page at {DescribePage(result.Snapshot)}.", result.Snapshot, null, cancellationToken, atsName);
                    return;
                }
                var unconfirmed = UnconfirmedEvidence(lastEvidence, result.Snapshot, atsName);
                lastEvidence = unconfirmed;
                await SaveEvidenceAsync(attemptId, unconfirmed, cancellationToken);
                if (result.Snapshot.CaptchaSuspected)
                {
                    var note = $"Needs you — anti-bot CAPTCHA check is blocking the submit on {DescribePage(result.Snapshot)}. AgentJob did not confirm a submission. Complete the CAPTCHA in the automation browser window, then click Resume automation.";
                    await SetStatusAsync(attemptId, "needs_user", note, result.Snapshot, unconfirmed, cancellationToken);
                    await NotifyAsync($"AgentJob needs you: {note} ({runState.Listing.Title} at {runState.Listing.Company})", cancellationToken);
                    var next = await WaitForStatusChangeAsync(attemptId, "needs_user", TimeSpan.FromMinutes(30), cancellationToken, page);
                    if (next is null or WaitTimedOut) return;
                    if (next is "cancelled" or "submitted") return;
                    submitClicked = false;
                    fieldsReady = true;
                    continue;
                }

                var verdict = await TryVerifySubmissionAsync(runState, atsName, result.Snapshot, playbook?.Guidance, cancellationToken);
                if (verdict is not null && verdict.Outcome == "submitted")
                {
                    var submittedEvidence = ConfirmedEvidence(unconfirmed, result.Snapshot, atsName, verdict.Reason);
                    await SaveEvidenceAsync(attemptId, submittedEvidence, cancellationToken);
                    await MarkSubmittedCoreAsync(
                        attemptId,
                        $"Applied (AI verified) — {Clip(verdict.Reason.Length > 0 ? verdict.Reason : "the page shows the application was sent", 220)} ({DescribePage(result.Snapshot)}).",
                        result.Snapshot,
                        submittedEvidence,
                        cancellationToken,
                        atsName);
                    return;
                }
                var aiReason = verdict is not null && verdict.Reason.Length > 0 ? $" AI check: {verdict.Reason}" : "";
                learnOutcome = verdict?.Outcome == "asks_more" ? "asks_more" : "unconfirmed";
                learnDetail = $"Submit was clicked but no confirmation was detected. AI check: {verdict?.Outcome ?? "unknown"} — {verdict?.Reason ?? "no verdict"}";
                var stillRejected = RejectedFields(result.Snapshot);
                var rejectedNote = stillRejected.Count > 0
                    ? " The site rejected: " + string.Join("; ", stillRejected.Take(3).Select(field =>
                        $"{AiShorten(string.IsNullOrWhiteSpace(field.Error) ? field.Label : field.Label + " — " + field.Error, 110)}")) + "."
                    : "";
                var checkNote = verdict?.Outcome == "asks_more"
                    ? $"Needs you — AgentJob clicked submit, but the page at {DescribePage(result.Snapshot)} asks for more input before finishing.{aiReason}{rejectedNote} Nothing was confirmed. Check the browser, complete the remaining step, then click Resume automation."
                    : $"Needs you — AgentJob clicked submit, but the page at {DescribePage(result.Snapshot)} did not show a confirmation.{aiReason}{rejectedNote} Check the browser, finish or retry there, then click Resume automation. AgentJob will not click submit again automatically.";
                if (aiReason.Length > 0)
                {
                    var notedNotes = unconfirmed.Notes.ToList();
                    notedNotes.Add($"AI submission check: {verdict!.Outcome} — {verdict.Reason}".TrimEnd(' ', '—'));
                    unconfirmed = unconfirmed with { Notes = notedNotes.Take(120).ToList() };
                    await SaveEvidenceAsync(attemptId, unconfirmed, cancellationToken);
                }
                await SetStatusAsync(attemptId, "needs_user", checkNote, result.Snapshot, unconfirmed, cancellationToken);
                await NotifyAsync($"AgentJob needs you: {checkNote} ({runState.Listing.Title} at {runState.Listing.Company})", cancellationToken);
                var finalNext = await WaitForStatusChangeAsync(attemptId, "needs_user", TimeSpan.FromMinutes(30), cancellationToken, page);
                if (finalNext is null or WaitTimedOut) return;
                if (finalNext is "cancelled" or "submitted") return;
                submitClicked = false;
                fieldsReady = true;
            }

            var retryWhere = lastSnapshot is not null ? DescribePage(lastSnapshot) : "the application page";
            await SetFailedAsync(attemptId, $"Failed — retry limit reached: the application flow took too many steps ({guard - 1}) on {retryWhere}. Nothing else was attempted; check the posting page.", null, null, cancellationToken);
        }
        finally
        {
            await browser.ClosePageAsync(page);
            await TryLearnAtsSkillAsync(attemptId, learnAtsName, learnPlaybook, learnUrl, learnTitle, learnCompany, lastSnapshot, learnOutcome, learnDetail);
        }
    }

    private async Task<bool> NavigateAsync(IPage page, string url, string? fallbackUrl, CancellationToken cancellationToken)
    {
        var candidates = new[] { url, fallbackUrl }.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct().ToList();
        foreach (var candidate in candidates)
        {
            // Direct ATS links sometimes answer with a flaky redirect; retry once before falling back.
            // Deterministic failures (connection closed/refused, DNS) are not retried: move to the
            // fallback URL immediately so a dead host does not burn a full timeout twice.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await page.GotoAsync(candidate!, new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                        Timeout = 15000,
                    });
                    return true;
                }
                catch (Exception error) when (BrowserAutomation.IsTargetClosedError(error))
                {
                    throw;
                }
                catch (Exception error) when (error is PlaywrightException or TimeoutException)
                {
                    logger.LogInformation(error, "Could not open {Url} (attempt {Attempt})", candidate, attempt + 1);
                    if (IsHardNavigationFailure(error.Message)) break;
                    if (attempt == 0) await Task.Delay(1500, cancellationToken);
                }
            }
        }
        return false;
    }

    /// <summary>Navigation errors that will fail again immediately (no point retrying).</summary>
    private static bool IsHardNavigationFailure(string message) =>
        message.Contains("ERR_CONNECTION_CLOSED", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("ERR_CONNECTION_REFUSED", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("ERR_CONNECTION_RESET", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("ERR_NAME_NOT_RESOLVED", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("ERR_INTERNET_DISCONNECTED", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("ERR_ABORTED", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("ERR_SSL", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("ERR_CERT_", StringComparison.OrdinalIgnoreCase);

    private static bool IsApplicationField(FormField field)
    {
        var label = ((field.Label ?? "") + " " + (field.Name ?? "")).ToLowerInvariant();
        if (label.Contains("language", StringComparison.Ordinal) || label.Contains("sprache", StringComparison.Ordinal) ||
            label.Contains("langue", StringComparison.Ordinal) || label.Contains("idioma", StringComparison.Ordinal))
            return false;
        return field.Type is "file" or "email" or "tel" or "textarea" or "contenteditable" or "text" or "combobox" or "radio" or "checkbox"
            || field.Type == "select";
    }

    private static bool HasApplicationFields(PageSnapshot snapshot) => snapshot.Fields.Any(IsApplicationField);

    private static string Clip(string value, int max) =>
        string.IsNullOrEmpty(value) || value.Length <= max ? value : value[..max] + "…";

    /// <summary>Short human reference to a page: title and URL, clipped for notes.</summary>
    private static string DescribePage(PageSnapshot snapshot)
    {
        var title = (snapshot.Title ?? "").Trim();
        var url = (snapshot.Url ?? "").Trim();
        var titlePart = title.Length > 0 ? $"“{Clip(title, 70)}”" : "";
        var urlPart = url.Length > 0 ? Clip(url, 110) : "";
        if (titlePart.Length > 0 && urlPart.Length > 0) return $"{titlePart} ({urlPart})";
        if (titlePart.Length > 0) return titlePart;
        return urlPart.Length > 0 ? urlPart : "the current page";
    }

    /// <summary>
    /// General ATS account gate: before any field is filled, detects a sign-in or registration form
    /// (email/username + password, or an account wall). Returns a short descriptor such as
    /// “Email + Password” or “Username + Password” when the page needs the user to sign in or
    /// register, otherwise null.
    /// </summary>
    private static string? AccountGateDescriptor(PageSnapshot snapshot, bool accountWall)
    {
        if (!snapshot.HasPassword)
        {
            return accountWall || (!HasApplicationFields(snapshot) && snapshot.LoginSuspected)
                ? "Sign-in / registration page"
                : null;
        }
        var texts = snapshot.Fields
            .Where(field => field.Type != "password")
            .Select(field => ((field.Label ?? "") + " " + (field.Name ?? "")).ToLowerInvariant())
            .ToList();
        var hasEmail = snapshot.Fields.Any(field => field.Type == "email") ||
            texts.Any(text => Regex.IsMatch(text, @"e-?mail|mail\b|correo|courriel"));
        var hasUsername = texts.Any(text => Regex.IsMatch(text, @"user\s*name|username|benutzername|login|user\s*id|kennung"));
        var credential = hasEmail ? "Email + Password" : hasUsername ? "Username + Password" : "Password";
        var formContent = snapshot.Fields.Any(field => field.Type is "file" or "textarea" or "contenteditable");
        return formContent
            ? $"{credential} (account-creating application form)"
            : $"{credential} (sign-in / registration form)";
    }

    private async Task<PageSnapshot> WaitForFieldsAsync(IPage page, CancellationToken cancellationToken, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        PageSnapshot snapshot = await browser.ReadPageAsync(page, cancellationToken);
        while (watch.Elapsed < timeout && !HasApplicationFields(snapshot) && !snapshot.CaptchaSuspected &&
               !snapshot.SuccessSuspected && !snapshot.LoginSuspected)
        {
            await Task.Delay(400, cancellationToken);
            snapshot = await browser.ReadPageAsync(page, cancellationToken);
        }
        return snapshot;
    }

    private static bool IsConfirmed(PageSnapshot snapshot, AtsPlaybook? playbook) =>
        snapshot.SuccessSuspected ||
        (!HasApplicationFields(snapshot) && (playbook?.MatchesGuidance(snapshot.Url) ?? false));

    private async Task<(PageSnapshot Snapshot, bool Confirmed)> WaitForSubmissionAsync(
        IPage page,
        CancellationToken cancellationToken,
        TimeSpan timeout,
        AtsPlaybook? playbook = null)
    {
        var watch = Stopwatch.StartNew();
        PageSnapshot snapshot = await browser.ReadPageAsync(page, cancellationToken);
        while (watch.Elapsed < timeout)
        {
            if (IsConfirmed(snapshot, playbook)) return (snapshot, true);
            if (snapshot.CaptchaSuspected) return (snapshot, false);
            await Task.Delay(300, cancellationToken);
            snapshot = await browser.ReadPageAsync(page, cancellationToken);
        }
        return (snapshot, IsConfirmed(snapshot, playbook));
    }

    /// <summary>
    /// AI field mapper: when the AI assistant is enabled the model decides EVERY data field value
    /// from the candidate facts, CV, cover letter and saved answers — including fields the rule
    /// mapper already guessed, which the AI answer replaces. Rules stay as an offline fallback
    /// and for file uploads. Nothing here is site-specific; confident answers are stored as
    /// saved answers for future runs.
    /// </summary>
    private async Task<FormMapping> ApplyAiFieldFillsAsync(
        RunState state,
        PageSnapshot snapshot,
        FormMapping mapping,
        string? atsSkill,
        CancellationToken cancellationToken)
    {
        var current = await settings.GetAsync(cancellationToken);
        if (!current.AiEnabled) return mapping;
        var ruleFilledKeys = mapping.Fills.Select(fill => fill.Key).ToHashSet(StringComparer.Ordinal);
        var candidates = snapshot.Fields
            .Where(field => IsApplicationField(field) && field.Type is not "file" and not "password")
            .Where(field => ruleFilledKeys.Contains(field.Key) || string.IsNullOrWhiteSpace(field.Value) ||
                            field.Type is "select" or "radio" or "checkbox" or "combobox")
            .Where(field => !string.IsNullOrWhiteSpace(field.Label))
            .Take(30)
            .ToList();
        if (candidates.Count == 0) return mapping;

        var inputs = candidates
            .Select(field => new AssistantFieldInput(
                field.Key,
                AiShorten(field.Label, 400),
                field.Type,
                field.Required,
                field.Options.Select(option => option.Label).Where(label => !string.IsNullOrWhiteSpace(label)).ToList()))
            .ToList();

        IReadOnlyList<AssistantFieldFill>? results;
        try
        {
            results = await assistant.MapFieldsAsync(
                inputs,
                state.Candidate,
                state.Workspace.ResumeText ?? "",
                state.CoverLetter ?? "",
                state.Listing.Title,
                state.Listing.Company ?? "",
                state.Listing.Description ?? "",
                atsSkill,
                cancellationToken);
        }
        catch (Exception error) when (error is AssistantException or HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(error, "AI field mapping failed for attempt {AttemptId}", state.Attempt.Id);
            return mapping;
        }
        if (results is null || results.Count == 0)
        {
            logger.LogInformation("AI field mapper returned no values for attempt {AttemptId} ({Count} candidate field(s)); keeping rule fills", state.Attempt.Id, candidates.Count);
            return mapping;
        }

        var byKey = candidates.ToDictionary(field => field.Key, StringComparer.Ordinal);
        var fills = mapping.Fills.ToList();
        var notes = mapping.Notes.ToList();
        var applied = new HashSet<string>(StringComparer.Ordinal);
        var saved = new List<(string Label, string Answer)>();
        foreach (var result in results)
        {
            if (!result.Confident || string.IsNullOrWhiteSpace(result.Value)) continue;
            if (!byKey.TryGetValue(result.Key, out var field)) continue;
            var label = string.IsNullOrWhiteSpace(field.Label) ? field.Key : field.Label;
            var fill = BuildAiFill(field, label, result.Value);
            if (fill is null)
            {
                logger.LogInformation("AI field value for “{Label}” did not match any option; skipped", AiShorten(label, 120));
                continue;
            }
            // The AI answer wins over a rule guess for the same field.
            fills.RemoveAll(existing => string.Equals(existing.Key, field.Key, StringComparison.Ordinal) && existing.Kind != "file");
            fills.Add(fill);
            applied.Add(field.Key);
            notes.Add($"AI filled “{AiShorten(label)}” with “{AiShorten(fill.Value, 60)}”" +
                (result.Reason.Length > 0 ? $" ({AiShorten(result.Reason, 120)})." : "."));
            if (label.Length <= 250) saved.Add((label, fill.Value));
        }
        if (applied.Count == 0) return mapping;

        if (saved.Count > 0)
        {
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
                var now = time.GetUtcNow();
                foreach (var (label, answer) in saved)
                    await CandidateService.SaveAnswerAsync(db, label, answer, now, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException error)
            {
                logger.LogWarning(error, "Could not store AI field answers for attempt {AttemptId}", state.Attempt.Id);
            }
        }
        logger.LogInformation("AI field mapper filled {Count} field(s) for attempt {AttemptId}: {Labels}",
            applied.Count, state.Attempt.Id, string.Join(", ", applied.Take(6)));
        var remaining = mapping.Questions.Where(question => !applied.Contains(question.FieldKey)).ToList();
        return mapping with { Fills = fills, Questions = remaining, Notes = notes };
    }

    /// <summary>
    /// Fields the site itself flagged as invalid or attached an error message to after a submit.
    /// </summary>
    private static List<FormField> RejectedFields(PageSnapshot snapshot) =>
        snapshot.Fields
            .Where(field => IsApplicationField(field) && field.Type is not "file" and not "password")
            .Where(field => field.Invalid || !string.IsNullOrWhiteSpace(field.Error))
            .Where(field => !string.IsNullOrWhiteSpace(field.Error) || !string.IsNullOrWhiteSpace(field.Value) || field.Checked)
            .Where(field => !string.IsNullOrWhiteSpace(field.Label))
            .Take(12)
            .ToList();

    /// <summary>
    /// Asks the AI to correct values the site rejected (with the site's own error messages) and
    /// writes the corrected values back into the form. Returns true when something was applied.
    /// </summary>
    private async Task<bool> RepairRejectedFieldsAsync(
        RunState state,
        PageSnapshot snapshot,
        List<FormField> rejected,
        string? atsSkill,
        IPage page,
        CancellationToken cancellationToken)
    {
        var current = await settings.GetAsync(cancellationToken);
        if (!current.AiEnabled) return false;
        var inputs = rejected
            .Select(field => new AssistantFieldInput(
                field.Key,
                AiShorten(field.Label, 400),
                field.Type,
                field.Required,
                field.Options.Select(option => option.Label).Where(label => !string.IsNullOrWhiteSpace(label)).ToList(),
                string.IsNullOrWhiteSpace(field.Error) ? "" : AiShorten(field.Value, 200),
                AiShorten(field.Error, 300)))
            .ToList();
        IReadOnlyList<AssistantFieldFill>? results;
        try
        {
            results = await assistant.MapFieldsAsync(
                inputs,
                state.Candidate,
                state.Workspace.ResumeText ?? "",
                state.CoverLetter ?? "",
                state.Listing.Title,
                state.Listing.Company ?? "",
                state.Listing.Description ?? "",
                atsSkill,
                cancellationToken);
        }
        catch (Exception error) when (error is AssistantException or HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(error, "AI field repair failed for attempt {AttemptId}", state.Attempt.Id);
            return false;
        }
        if (results is null || results.Count == 0) return false;

        var byKey = rejected.ToDictionary(field => field.Key, StringComparer.Ordinal);
        var fills = new List<FieldFill>();
        var saved = new List<(string Label, string Answer)>();
        foreach (var result in results)
        {
            if (!result.Confident || string.IsNullOrWhiteSpace(result.Value)) continue;
            if (!byKey.TryGetValue(result.Key, out var field)) continue;
            var label = string.IsNullOrWhiteSpace(field.Label) ? field.Key : field.Label;
            var fill = BuildAiFill(field, label, result.Value);
            if (fill is null) continue;
            // Never retry the exact value the site just rejected.
            if (string.Equals(result.Value.Trim(), field.Value.Trim(), StringComparison.Ordinal) && field.Type is not ("select" or "radio" or "checkbox" or "combobox"))
            {
                logger.LogInformation("AI repair repeated the rejected value for “{Label}”; skipped", AiShorten(label, 80));
                continue;
            }
            fills.Add(fill);
            if (label.Length <= 250) saved.Add((label, fill.Value));
            logger.LogInformation("AI corrected “{Label}” from “{Old}” to “{New}” after validation error “{Error}”",
                AiShorten(label, 80), AiShorten(field.Value, 40), AiShorten(fill.Value, 60), AiShorten(field.Error, 100));
        }
        if (fills.Count == 0) return false;

        var applied = await FillFieldsAsync(page, fills, null, null, "", cancellationToken, allowRepair: false);
        if (applied.Filled == 0) return false;
        if (saved.Count > 0)
        {
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
                var now = time.GetUtcNow();
                foreach (var (label, answer) in saved)
                    await CandidateService.SaveAnswerAsync(db, label, answer, now, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException error)
            {
                logger.LogWarning(error, "Could not store corrected answers for attempt {AttemptId}", state.Attempt.Id);
            }
        }
        return true;
    }

    private static FieldFill? BuildAiFill(FormField field, string label, string value)
    {
        var shortLabel = AiShorten(label);
        switch (field.Type)
        {
            case "select":
            case "combobox":
            {
                var option = MatchAiOption(field.Options, value);
                if (option is null) return null;
                return field.Type == "select"
                    ? new FieldFill(field.Key, "select", option.Label, OptionIndex: option.Index, Label: shortLabel, Frame: field.Frame)
                    : new FieldFill(field.Key, "combobox", option.Label, Label: shortLabel, Frame: field.Frame);
            }
            case "radio":
            {
                var option = MatchAiOption(field.Options, value);
                if (option is null) return null;
                return new FieldFill(field.Key, "radio", option.Label, OptionIndex: option.Index, Label: shortLabel, Frame: field.Frame);
            }
            case "checkbox":
                return new FieldFill(field.Key, "checkbox", value, Check: IsTruthyText(value), Label: shortLabel, Frame: field.Frame);
            case "textarea":
            case "contenteditable":
                return new FieldFill(field.Key, "textarea", value, Label: shortLabel, Frame: field.Frame);
            default:
                return new FieldFill(field.Key, "text", value, Label: shortLabel, Frame: field.Frame);
        }
    }

    private static FieldOption? MatchAiOption(IReadOnlyList<FieldOption> options, string value)
    {
        var wanted = value.Trim().ToLowerInvariant();
        if (wanted.Length == 0) return null;
        return options.FirstOrDefault(option => option.Label.Trim().ToLowerInvariant() == wanted)
            ?? options.FirstOrDefault(option => option.Value.Trim().ToLowerInvariant() == wanted)
            ?? options.FirstOrDefault(option =>
            {
                var label = option.Label.Trim().ToLowerInvariant();
                if (label.Length < 2) return false;
                return label.Contains(wanted, StringComparison.Ordinal) ||
                       (wanted.Length >= 2 && wanted.Contains(label, StringComparison.Ordinal));
            });
    }

    private static string FillIdentity(FieldFill fill) => (fill.Label.Length > 0 ? fill.Label : fill.Key) + "|" + fill.Kind;

    /// <summary>
    /// Re-reads the page and refreshes every fill's DOM key by matching the field label.
    /// Needed after a server-side re-render replaced the form nodes and wiped our attributes.
    /// </summary>
    private async Task<List<FieldFill>> RefreshFillKeysAsync(IPage page, IReadOnlyList<FieldFill> fills, CancellationToken cancellationToken)
    {
        PageSnapshot snapshot;
        try
        {
            snapshot = await browser.ReadPageAsync(page, cancellationToken);
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException)
        {
            if (BrowserAutomation.IsTargetClosedError(error)) throw;
            return [.. fills];
        }
        var refreshed = new List<FieldFill>(fills.Count);
        foreach (var fill in fills)
        {
            var match = MatchSnapshotField(snapshot, fill);
            refreshed.Add(match is null ? fill : fill with { Key = match.Key, Frame = match.Frame });
        }
        return refreshed;
    }

    private static FormField? MatchSnapshotField(PageSnapshot snapshot, FieldFill fill)
    {
        // Fills store shortened labels ("…"), so compare on the prefix before the ellipsis.
        var wanted = NormalizeLabel(fill.Label).TrimEnd('…', '.', ' ').Trim();
        FormField? match = null;
        if (wanted.Length > 0)
        {
            match = snapshot.Fields.FirstOrDefault(field => NormalizeLabel(field.Label) == wanted);
            match ??= snapshot.Fields.FirstOrDefault(field => NormalizeLabel(field.Label).Length > 0 &&
                (NormalizeLabel(field.Label).Contains(wanted, StringComparison.Ordinal) || wanted.Contains(NormalizeLabel(field.Label), StringComparison.Ordinal)));
            if (match is null && wanted.Length >= 12)
            {
                match = snapshot.Fields.FirstOrDefault(field =>
                    NormalizeLabel(field.Label).StartsWith(wanted, StringComparison.Ordinal));
            }
        }
        match ??= snapshot.Fields.FirstOrDefault(field => field.Key == fill.Key);
        return match;
    }

    /// <summary>Writes many fields in one script call, grouped by frame.</summary>
    private async Task FillBatchAsync(IPage page, IReadOnlyList<FieldFill> fills, CancellationToken cancellationToken)
    {
        foreach (var group in fills.GroupBy(fill => BrowserAutomation.ParseFrameIndex(fill.Key)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frame = BrowserAutomation.FrameAt(page, group.First().Key);
            var payload = group
                .Select(fill => new { key = fill.Key, kind = fill.Kind, value = fill.Value, optionIndex = fill.OptionIndex, check = fill.Check })
                .ToArray();
            try
            {
                await frame.EvaluateAsync<int>(BrowserScripts.FillFieldsBatch, payload);
            }
            catch (Exception error) when (error is PlaywrightException or TimeoutException)
            {
                if (BrowserAutomation.IsTargetClosedError(error)) throw;
                logger.LogWarning(error, "Batch fill failed in frame {Frame}", group.Key);
            }
        }
    }

    private static bool IsTruthyText(string value)
    {
        var text = value.Trim().ToLowerInvariant();
        return text is "true" or "yes" or "ja" or "1" or "on" or "oui" or "si" or "sí"
            || text.StartsWith("yes", StringComparison.Ordinal) || text.StartsWith("ja", StringComparison.Ordinal);
    }

    private static string AiShorten(string label, int max = 90) =>
        label.Length <= max ? label : label[..(max - 1)] + "…";

    private async Task<List<string>> TryDraftQuestionAnswersAsync(
        RunState state,
        IReadOnlyList<ApplicationQuestion> pending,
        string? atsSkill,
        CancellationToken cancellationToken)
    {
        var answered = new List<string>();
        var current = await settings.GetAsync(cancellationToken);
        if (!current.AiEnabled) return answered;
        try
        {
            var inputs = pending
                .Select(question => new AssistantQuestionInput(
                    question.Id,
                    question.Label,
                    question.FieldType,
                    WorkspaceJson.ReadList<FieldOption>(question.OptionsJson).Select(option => option.Label).Where(label => !string.IsNullOrWhiteSpace(label)).ToList()))
                .ToList();
            var drafts = await assistant.DraftAnswersAsync(
                inputs,
                state.Candidate,
                state.Workspace.ResumeText ?? "",
                state.Listing.Title,
                state.Listing.Company ?? "",
                state.Listing.Description ?? "",
                atsSkill,
                cancellationToken);
            if (drafts is null || drafts.Count == 0) return answered;
            var accepted = drafts.Where(draft => draft.Confident && !string.IsNullOrWhiteSpace(draft.Answer)).ToList();
            if (accepted.Count == 0) return answered;

            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var now = time.GetUtcNow();
            foreach (var draft in accepted)
            {
                var question = await db.ApplicationQuestions.FirstOrDefaultAsync(q => q.Id == draft.Id, cancellationToken);
                if (question is null || question.Answered) continue;
                question.Answer = draft.Answer;
                question.Answered = true;
                question.AnsweredAt = now;
                await CandidateService.SaveAnswerAsync(db, question.Label.Length > 0 ? question.Label : question.FieldKey, draft.Answer, now, cancellationToken);
                answered.Add(question.Label.Length > 0 ? question.Label : question.FieldKey);
            }
            if (answered.Count > 0)
            {
                await db.SaveChangesAsync(cancellationToken);
                logger.LogInformation("AI assistant answered {Count} application questions for attempt {AttemptId}", answered.Count, state.Attempt.Id);
            }
        }
        catch (Exception error) when (error is AssistantException or HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(error, "AI question drafting failed for attempt {AttemptId}", state.Attempt.Id);
        }
        return answered;
    }

    /// <summary>
    /// AI skill learning: after an attempt the model reviews what happened (outcome, page reached)
    /// and updates the ATS skill file, or creates a new skill when the vendor was unknown. Skills
    /// live in App_Data/ats-playbooks and are read by future attempts, so knowledge grows with use.
    /// Best-effort: failures never affect the attempt result.
    /// </summary>
    private async Task TryLearnAtsSkillAsync(
        Guid attemptId,
        string? atsName,
        AtsPlaybook? playbook,
        string? listingUrl,
        string? listingTitle,
        string? company,
        PageSnapshot? snapshot,
        string? outcome,
        string detail)
    {
        try
        {
            logger.LogInformation("ATS skill learning start for attempt {AttemptId} (ats “{Ats}”, outcome “{Outcome}”, known skill {Known})",
                attemptId, atsName ?? "", outcome ?? "", playbook is not null);
            var current = await settings.GetAsync(CancellationToken.None);
            if (!current.AiEnabled) return;

            var attempt = await LoadAttemptAsync(attemptId, CancellationToken.None);
            var status = attempt?.Status ?? "";
            if (status is "queued" or "opening" or "ready") return;
            var finalOutcome = status == "submitted" ? "submitted" : outcome ?? "";
            if (finalOutcome.Length == 0) return;
            var finalDetail = status == "submitted"
                ? $"Application submitted successfully. {attempt?.Note ?? ""}".Trim()
                : $"{detail} {attempt?.Note ?? ""}".Trim();

            var observedUrl = !string.IsNullOrWhiteSpace(snapshot?.Url)
                ? snapshot!.Url
                : !string.IsNullOrWhiteSpace(attempt?.CurrentUrl) ? attempt!.CurrentUrl! : listingUrl ?? "";
            if (string.IsNullOrWhiteSpace(observedUrl) || !Uri.TryCreate(observedUrl.Trim(), UriKind.Absolute, out var uri)) return;
            var host = uri.Host.ToLowerInvariant();

            // Another attempt may have written a skill for this host while this one was running.
            var existing = playbook ?? AtsSkills.Current.Resolve(observedUrl);
            var existingMarkdown = existing is null ? null : AtsPlaybookCatalog.ToSkillMarkdown(existing);
            var learned = await assistant.LearnAtsSkillAsync(
                atsName ?? existing?.Name ?? "",
                existingMarkdown,
                observedUrl,
                snapshot?.Title ?? attempt?.PageTitle ?? "",
                snapshot?.BodyText ?? "",
                finalOutcome,
                finalDetail,
                listingTitle ?? "",
                company ?? "",
                CancellationToken.None);
            if (learned is null)
            {
                logger.LogInformation("ATS skill learning returned no update for attempt {AttemptId} ({Outcome})", attemptId, finalOutcome);
                return;
            }
            if (learned.Lessons is { Count: > 0 } lessons)
            {
                var appended = AtsSkills.AppendGenericLessons(lessons);
                if (appended > 0)
                    logger.LogInformation("Generic ATS skill learned {Count} lesson(s) from attempt {AttemptId}", appended, attemptId);
            }
            if (!learned.Changed && existing is not null)
            {
                logger.LogInformation("ATS skill learning: “{Name}” already current (attempt {AttemptId}, {Outcome})", existing.Name, attemptId, finalOutcome);
                return;
            }

            var learnedSkill = new AtsPlaybook(
                AtsSkills.SanitizeSlug(learned.Name),
                learned.Label,
                learned.Hosts,
                learned.ApplyPath,
                learned.NeedsAccount || finalOutcome == "needs_account",
                learned.SubmitLabels,
                learned.ConfirmationUrlPatterns,
                learned.SkipFieldPatterns,
                learned.Guidance);
            var merged = AtsSkills.Merge(existing, learnedSkill, host);
            if (existing is null && merged.Guidance.Length == 0) return;
            var before = existingMarkdown;
            var after = AtsPlaybookCatalog.ToSkillMarkdown(merged);
            if (before == after) return;
            var savedPath = AtsSkills.Save(merged);
            if (savedPath is null) return;
            logger.LogInformation("ATS skill “{Name}” {Action} from attempt {AttemptId} ({Outcome}): {Path}",
                merged.Name, existing is null ? "created" : "updated", attemptId, finalOutcome, savedPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or AssistantException or HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            logger.LogWarning(error, "ATS skill learning failed for attempt {AttemptId}", attemptId);
        }
    }

    /// <summary>
    /// Builds the text the AI reads to judge a submission: visible page text plus the current
    /// form values, because input values are not part of the visible text and would otherwise
    /// look like empty required fields.
    /// </summary>
    private static string BuildVerificationText(PageSnapshot snapshot)
    {
        var text = snapshot.BodyText ?? "";
        if (text.Length > 4500) text = text[..4500];
        var lines = new List<string>();
        foreach (var field in snapshot.Fields)
        {
            if (field.Type is "hidden" or "password") continue;
            var label = Regex.Replace(field.Label ?? "", @"\s+", " ").Trim();
            if (label.Length > 70) label = label[..70];
            string value;
            if (field.Type is "checkbox" or "radio") value = field.Checked ? "checked" : "";
            else value = (field.Value ?? "").Trim();
            var error = Regex.Replace(field.Error ?? "", @"\s+", " ").Trim();
            if (value.Length == 0 && error.Length == 0) continue;
            if (value.Length > 70) value = value[..70];
            if (error.Length > 120) error = error[..120];
            lines.Add($"- {(label.Length > 0 ? label : field.Name)} = {value}{(error.Length > 0 ? $" (validation error: {error})" : "")}");
            if (lines.Count >= 30) break;
        }
        if (lines.Count == 0) return text;
        return text + "\n\nCurrent form field values (already entered in the form):\n" + string.Join("\n", lines);
    }

    private async Task<SubmissionVerdictDto?> TryVerifySubmissionAsync(
        RunState state,
        string ats,
        PageSnapshot snapshot,
        string? atsSkill,
        CancellationToken cancellationToken)
    {
        try
        {
            var missing = snapshot.Fields
                .Where(field => field.Required && field.Type is not ("hidden" or "file") &&
                    (field.Type is "checkbox" or "radio" ? !field.Checked : string.IsNullOrWhiteSpace(field.Value)))
                .Select(field => Regex.Replace(field.Label ?? field.Name, "\\s+", " ").Trim())
                .Where(label => label.Length > 0)
                .Take(5)
                .ToList();
            if (missing.Count > 0)
                logger.LogInformation("Required fields still empty after submit for attempt {AttemptId}: {Fields}",
                    state.Attempt.Id, string.Join(" | ", missing));
            var verificationText = BuildVerificationText(snapshot);
            var verdict = await assistant.VerifySubmissionAsync(
                state.Listing.Title,
                state.Listing.Company ?? "",
                ats,
                snapshot.Url,
                snapshot.Title,
                verificationText,
                atsSkill,
                cancellationToken);
            if (verdict is null) return null;
            logger.LogInformation("AI submission check for attempt {AttemptId}: {Outcome} — {Reason}", state.Attempt.Id, verdict.Outcome, verdict.Reason);
            return verdict;
        }
        catch (Exception error) when (error is AssistantException or HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(error, "AI submission verification failed for attempt {AttemptId}", state.Attempt.Id);
            return null;
        }
    }

    private sealed record FillResult(int Filled, List<string> Failed, List<string> Labels, List<ApplicationFilledField> Details);
    private async Task<FillResult> FillFieldsAsync(
        IPage page,
        IReadOnlyList<FieldFill> fills,
        string? cvPath,
        string? coverPath,
        string ats,
        CancellationToken cancellationToken,
        bool allowRepair = true)
    {
        var filled = 0;
        var failed = new List<string>();
        var labels = new List<string>();
        var details = new List<ApplicationFilledField>();

        // 1. File uploads first: server-rendered forms (Wicket, JSF, ...) often replace the whole
        //    form body after an upload, which would wipe values typed before it.
        foreach (var fileFill in fills.Where(f => f.Kind == "file").ToList())
        {
            var path = fileFill.Value == "{cover}" ? coverPath : cvPath;
            var fileLabel = fileFill.Value == "{cover}" ? "Cover letter file" : "CV file";
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                failed.Add(fileFill.Label.Length > 0 ? fileFill.Label : fileLabel);
                continue;
            }
            var fileDone = false;
            try
            {
                var frame = BrowserAutomation.FrameAt(page, fileFill.Key);
                var input = frame.Locator($"[data-autojob-field='{fileFill.Key}']").First;
                await input.SetInputFilesAsync(path, new LocatorSetInputFilesOptions { Timeout = 5000 });
                var fileName = Path.GetFileName(path);
                // React-style uploaders move the file into their own state and clear the native
                // input, so accept either the input still holding the file or its name shown on the page.
                var uploaded = await frame.EvaluateAsync<bool>("""
                    ({ key, name }) => {
                      const el = document.querySelector('[data-autojob-field="' + key + '"]');
                      if (el && el.files && el.files.length > 0) return true;
                      return name.length > 0 && (document.body.innerText || '').includes(name);
                    }
                    """, new { key = fileFill.Key, name = fileName });
                fileDone = uploaded;
            }
            catch (Exception error) when (error is PlaywrightException or TimeoutException)
            {
                if (BrowserAutomation.IsTargetClosedError(error)) throw;
                fileDone = false;
            }
            if (fileDone)
            {
                filled++;
                labels.Add(fileLabel);
                details.Add(new ApplicationFilledField(fileLabel, Path.GetFileName(path), "file"));
            }
            else
            {
                failed.Add(fileFill.Label.Length > 0 ? fileFill.Label : fileLabel);
            }
        }
        if (fills.Any(f => f.Kind == "file"))
        {
            // Let the upload's re-render finish before touching the rest of the form.
            await WaitForDomSettledAsync(page, cancellationToken);
        }
        fills = fills.Where(f => f.Kind != "file").ToList();

        // 2. Atomic batch fill for plain fields: one evaluate call writes every field, so a slow
        //    AJAX re-render cannot wipe values between two fields. Fields the site resets are
        //    re-applied in another atomic batch (max 3 rounds).
        var batchable = fills.Where(f => f.Kind is "text" or "textarea" or "select" or "radio" or "checkbox" or "boolean" or "contenteditable").ToList();
        if (batchable.Count > 0)
        {
            var pending = batchable;
            for (var round = 0; round < 3 && pending.Count > 0; round++)
            {
                pending = await RefreshFillKeysAsync(page, pending, cancellationToken);
                await FillBatchAsync(page, pending, cancellationToken);
                await Task.Delay(350, cancellationToken);
                var reset = await FindResetFillsAsync(page, pending, cancellationToken);
                var resetIds = reset.Select(FillIdentity).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var applied in pending.Where(fill => !resetIds.Contains(FillIdentity(fill))))
                {
                    filled++;
                    var label = applied.Label.Length > 0 ? applied.Label : applied.Key;
                    labels.Add(label);
                    details.Add(new ApplicationFilledField(label, applied.Kind is "checkbox" or "boolean" ? (applied.Check ? "Yes" : "No") : applied.Value, applied.Kind));
                }
                if (reset.Count > 0)
                {
                    logger.LogInformation("A re-render reset {Count} field(s); re-applying atomically (round {Round}) for {Ats}", reset.Count, round + 1, ats);
                }
                pending = reset;
            }
            foreach (var unresolved in pending)
                failed.Add(unresolved.Label.Length > 0 ? unresolved.Label : unresolved.Key);
            var batchIds = batchable.Select(FillIdentity).ToHashSet(StringComparer.OrdinalIgnoreCase);
            fills = fills.Where(fill => !batchIds.Contains(FillIdentity(fill))).ToList();
        }

        foreach (var original in fills)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fill = original;
            var succeeded = false;
            for (var attempt = 0; attempt < 2 && !succeeded; attempt++)
            {
                var selector = $"[data-autojob-field='{fill.Key}']";
                var frame = BrowserAutomation.FrameAt(page, fill.Key);
                try
                {
                    if (fill.Kind == "file")
                    {
                        var path = fill.Value == "{cover}" ? coverPath : cvPath;
                        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) { failed.Add(fill.Label.Length > 0 ? fill.Label : "File"); succeeded = true; continue; }
                        var input = frame.Locator(selector).First;
                        await input.SetInputFilesAsync(path, new LocatorSetInputFilesOptions { Timeout = 5000 });
                        var uploaded = await frame.EvaluateAsync<int>(
                            "(key) => document.querySelector('[data-autojob-field=\"' + key + '\"]')?.files?.length || 0", fill.Key);
                        if (uploaded <= 0) throw new PlaywrightException("The file input stayed empty.");
                        // Uploading a file often re-renders the form (preview panels, parsers).
                        // Let that settle so the fields filled next are not wiped by the re-render.
                        await WaitForDomSettledAsync(page, cancellationToken);
                        filled++;
                        var fileLabel = fill.Value == "{cover}" ? "Cover letter file" : "CV file";
                        labels.Add(fileLabel);
                        details.Add(new ApplicationFilledField(fileLabel, Path.GetFileName(path), "file"));
                        succeeded = true;
                        continue;
                    }
                    if (fill.Kind == "radio" && fill.OptionIndex is not null)
                    {
                        var ok = await frame.EvaluateAsync<bool>(BrowserScripts.CheckField, new
                        {
                            key = fill.Key,
                            option = (int?)fill.OptionIndex.Value,
                            value = true,
                        });
                        if (!ok) throw new PlaywrightException("Radio option could not be selected.");
                        filled++;
                        labels.Add(fill.Label.Length > 0 ? fill.Label : fill.Key);
                        details.Add(new ApplicationFilledField(fill.Label.Length > 0 ? fill.Label : fill.Key, fill.Value, "radio"));
                        succeeded = true;
                        continue;
                    }
                    if (fill.Kind == "select")
                    {
                        var index = fill.OptionIndex ?? 0;
                        var ok = await frame.EvaluateAsync<bool>("""
                            ({ key, index }) => {
                              const el = document.querySelector('[data-autojob-field="' + key + '"]');
                              if (!el || el.tagName.toLowerCase() !== 'select') return false;
                              if (index < 0 || index >= el.options.length) return false;
                              el.selectedIndex = index;
                              el.dispatchEvent(new Event('input', { bubbles: true }));
                              el.dispatchEvent(new Event('change', { bubbles: true }));
                              try {
                                if (window.jQuery) {
                                  window.jQuery(el).trigger('change');
                                  window.jQuery(el).trigger('chosen:updated');
                                  window.jQuery(el).trigger('select2:select');
                                }
                              } catch {}
                              return el.selectedIndex === index && index >= 0;
                            }
                            """, new { key = fill.Key, index });
                        if (!ok) throw new PlaywrightException("Select option could not be applied.");
                        filled++;
                        labels.Add(fill.Label.Length > 0 ? fill.Label : fill.Key);
                        details.Add(new ApplicationFilledField(fill.Label.Length > 0 ? fill.Label : fill.Key, fill.Value, "select"));
                        succeeded = true;
                        continue;
                    }
                    if (fill.Kind == "checkbox" || fill.Kind == "boolean")
                    {
                        var ok = await frame.EvaluateAsync<bool>(BrowserScripts.CheckField, new
                        {
                            key = fill.Key,
                            option = (int?)null,
                            value = fill.Check,
                        });
                        if (!ok) throw new PlaywrightException("Checkbox state did not match.");
                        filled++;
                        labels.Add(fill.Label.Length > 0 ? fill.Label : fill.Key);
                        details.Add(new ApplicationFilledField(fill.Label.Length > 0 ? fill.Label : fill.Key, fill.Check ? "Yes" : "No", "checkbox"));
                        succeeded = true;
                        continue;
                    }
                    if (fill.Kind == "combobox")
                    {
                        var verified = await FillComboboxAsync(page, frame, selector, fill, cancellationToken);
                        if (!verified) throw new PlaywrightException("Combobox choice could not be verified.");
                        filled++;
                        labels.Add(fill.Label.Length > 0 ? fill.Label : fill.Key);
                        details.Add(new ApplicationFilledField(fill.Label.Length > 0 ? fill.Label : fill.Key, fill.Value, "combobox"));
                        succeeded = true;
                        continue;
                    }
                    var field = frame.Locator(selector).First;
                    await field.ScrollIntoViewIfNeededAsync(new LocatorScrollIntoViewIfNeededOptions { Timeout = 5000 });
                    await field.FillAsync(fill.Value, new LocatorFillOptions { Timeout = 5000 });
                    var actual = await frame.EvaluateAsync<string>(BrowserScripts.ReadFieldValue, fill.Key);
                    if (string.IsNullOrWhiteSpace(actual) && !string.IsNullOrWhiteSpace(fill.Value))
                        throw new PlaywrightException("The text field stayed empty.");
                    filled++;
                    labels.Add(fill.Label.Length > 0 ? fill.Label : fill.Key);
                    details.Add(new ApplicationFilledField(fill.Label.Length > 0 ? fill.Label : fill.Key, fill.Value, fill.Kind));
                    succeeded = true;
                }
                catch (Exception error) when (error is PlaywrightException or TimeoutException)
                {
                    if (attempt == 0)
                    {
                        var refreshed = await RefreshFieldAsync(page, fill, cancellationToken);
                        if (refreshed is not null)
                        {
                            fill = refreshed;
                            continue;
                        }
                    }
                    if (fill.Kind is "text" or "textarea" or "contenteditable")
                    {
                        var jsFilled = await TryJsFillAsync(page, fill, cancellationToken);
                        if (jsFilled)
                        {
                            filled++;
                            labels.Add(fill.Label.Length > 0 ? fill.Label : fill.Key);
                            details.Add(new ApplicationFilledField(fill.Label.Length > 0 ? fill.Label : fill.Key, fill.Value, fill.Kind));
                            succeeded = true;
                        }
                    }
                }
            }
            if (!succeeded) failed.Add(string.IsNullOrWhiteSpace(fill.Label) ? fill.Key : fill.Label);
        }
        if (allowRepair)
        {
            // Sites that validate or re-render per field (Wicket, JSF, some React forms) wipe
            // earlier fields while later ones are being filled. Re-apply what the page reset
            // until the form stays full (max 3 rounds).
            for (var round = 0; round < 3; round++)
            {
                var reset = await FindResetFillsAsync(page, fills, cancellationToken);
                if (reset.Count == 0) break;
                logger.LogInformation("The page re-rendered and reset {Count} filled field(s); filling them again (round {Round})", reset.Count, round + 1);
                var repaired = await FillFieldsAsync(page, reset, cvPath, coverPath, ats, cancellationToken, allowRepair: false);
                filled += repaired.Filled;
                labels.AddRange(repaired.Labels);
                details.AddRange(repaired.Details);
                var repairedLabels = repaired.Labels.ToHashSet(StringComparer.Ordinal);
                failed.RemoveAll(label => repairedLabels.Contains(label));
                if (repaired.Failed.Count > 0)
                    failed.AddRange(repaired.Failed.Where(label => !failed.Contains(label)));
            }
        }
        return new FillResult(filled, failed, labels.Distinct().ToList(), details);
    }

    /// <summary>Waits until the page stops re-rendering (network idle plus stable form structure).</summary>
    private static async Task WaitForDomSettledAsync(IPage page, CancellationToken cancellationToken)
    {
        try
        {
            await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new PageWaitForLoadStateOptions { Timeout = 4000 });
        }
        catch (Exception error) when (error is not OperationCanceledException) { /* long-polling pages never become idle */ }
        string? previous = null;
        var stable = 0;
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 4000 && stable < 2)
        {
            await Task.Delay(300, cancellationToken);
            string? signature;
            try
            {
                signature = await page.MainFrame.EvaluateAsync<string>("""
                    () => { const inputs = document.querySelectorAll('input, textarea, select'); const forms = document.querySelectorAll('form'); return inputs.length + ':' + forms.length + ':' + (document.body ? document.body.innerText.length : 0); }
                    """);
            }
            catch (Exception error) when (error is PlaywrightException or TimeoutException)
            {
                return;
            }
            stable = signature == previous ? stable + 1 : 0;
            previous = signature;
        }
    }

    /// <summary>
    /// After filling, checks the live DOM for fields that were reset (a re-render, framework
    /// hydration, validation round-trip). Returns those fills so the caller can re-apply them.
    /// </summary>
    private async Task<List<FieldFill>> FindResetFillsAsync(IPage page, IReadOnlyList<FieldFill> fills, CancellationToken cancellationToken)
    {
        await Task.Delay(600, cancellationToken);
        await WaitForDomSettledAsync(page, cancellationToken);
        PageSnapshot snapshot;
        try
        {
            snapshot = await browser.ReadPageAsync(page, cancellationToken);
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException)
        {
            return [];
        }
        var reset = new List<FieldFill>();
        foreach (var fill in fills)
        {
            if (fill.Kind == "file") continue;
            var match = MatchSnapshotField(snapshot, fill);
            if (match is null) continue;
            var stillApplied = true;
            if (fill.Kind == "select")
            {
                var index = fill.OptionIndex ?? 0;
                var expected = match.Options.FirstOrDefault(option => option.Index == index)?.Value
                    ?? (index >= 0 && index < match.Options.Count ? match.Options[index].Value : null);
                stillApplied = expected is not null && string.Equals(match.Value, expected, StringComparison.Ordinal);
            }
            else if (fill.Kind is "checkbox" or "boolean")
            {
                stillApplied = match.Checked == fill.Check;
            }
            else if (fill.Kind == "radio")
            {
                stillApplied = match.Checked;
            }
            else
            {
                stillApplied = string.IsNullOrWhiteSpace(fill.Value) || !string.IsNullOrWhiteSpace(match.Value);
            }
            if (stillApplied) continue;
            reset.Add(fill with { Key = match.Key });
        }
        return reset;
    }

    private static async Task<bool> FillComboboxAsync(
        IPage page,
        IFrame frame,
        string selector,
        FieldFill fill,
        CancellationToken cancellationToken)
    {
        var box = frame.Locator(selector).First;
        await box.ScrollIntoViewIfNeededAsync(new LocatorScrollIntoViewIfNeededOptions { Timeout = 5000 });
        await box.ClickAsync(new LocatorClickOptions { Timeout = 5000 });
        await page.Keyboard.PressAsync("Control+A");
        await page.Keyboard.PressAsync("Backspace");
        await page.Keyboard.TypeAsync(fill.Value, new KeyboardTypeOptions { Delay = 70 });
        await Task.Delay(600, cancellationToken);
        var picked = await frame.EvaluateAsync<bool>(BrowserScripts.PickComboboxOption, new { key = fill.Key, value = fill.Value });
        if (!picked && !ReferenceEquals(frame, page.MainFrame))
            picked = await page.MainFrame.EvaluateAsync<bool>(BrowserScripts.PickComboboxOption, new { key = fill.Key, value = fill.Value });
        if (!picked)
        {
            await page.Keyboard.PressAsync("Enter");
            await Task.Delay(400, cancellationToken);
        }
        else
        {
            await Task.Delay(250, cancellationToken);
        }
        var verified = await frame.EvaluateAsync<bool>(BrowserScripts.VerifyComboboxValue, new { key = fill.Key, value = fill.Value });
        return verified;
    }

    private async Task<FieldFill?> RefreshFieldAsync(IPage page, FieldFill fill, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(fill.Label)) return null;
        var snapshot = await browser.ReadPageAsync(page, cancellationToken);
        var wanted = NormalizeLabel(fill.Label);
        if (wanted.Length == 0) return null;
        var match = snapshot.Fields.FirstOrDefault(field => NormalizeLabel(field.Label) == wanted)
            ?? snapshot.Fields.FirstOrDefault(field => NormalizeLabel(field.Label).StartsWith(wanted, StringComparison.Ordinal))
            ?? snapshot.Fields.FirstOrDefault(field => wanted.StartsWith(NormalizeLabel(field.Label), StringComparison.Ordinal));
        return match is null ? null : fill with { Key = match.Key };
    }

    private static string NormalizeLabel(string value) =>
        string.Join(' ', value.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Trim().ToLowerInvariant();

    private static async Task<bool> TryJsFillAsync(IPage page, FieldFill fill, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(fill.Key)) return false;
        try
        {
            var frame = BrowserAutomation.FrameAt(page, fill.Key);
            var written = await frame.EvaluateAsync<bool>(BrowserScripts.FillFieldValue, new { key = fill.Key, value = fill.Value });
            if (!written) return false;
            var actual = await frame.EvaluateAsync<string>(BrowserScripts.ReadFieldValue, fill.Key);
            return string.IsNullOrWhiteSpace(fill.Value) || !string.IsNullOrWhiteSpace(actual);
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException)
        {
            return false;
        }
    }

    private ApplicationEvidence UnconfirmedEvidence(ApplicationEvidence? existing, PageSnapshot snapshot, string ats) => new()
    {
        Url = snapshot.Url,
        PageTitle = snapshot.Title,
        FieldsFilled = existing?.FieldsFilled ?? 0,
        FilledFields = existing?.FilledFields ?? [],
        FilledLabels = existing?.FilledLabels ?? [],
        SkippedLabels = existing?.SkippedLabels ?? [],
        Notes = existing?.Notes ?? [],
        ConfirmationText = existing?.ConfirmationText,
        SubmitClicked = true,
        Confirmed = false,
        Unconfirmed = true,
        Ats = string.IsNullOrWhiteSpace(existing?.Ats) ? ats : existing!.Ats,
        CapturedAt = time.GetUtcNow(),
    };

    private ApplicationEvidence ConfirmedEvidence(ApplicationEvidence existing, PageSnapshot snapshot, string ats, string? reason) => new()
    {
        Url = snapshot.Url,
        PageTitle = snapshot.Title,
        FieldsFilled = existing.FieldsFilled,
        FilledFields = existing.FilledFields,
        FilledLabels = existing.FilledLabels,
        SkippedLabels = existing.SkippedLabels,
        Notes = existing.Notes,
        ConfirmationText = snapshot.SuccessSuspected
            ? (snapshot.BodyText.Length > 800 ? snapshot.BodyText[..800] : snapshot.BodyText)
            : (string.IsNullOrWhiteSpace(reason) ? "Submission confirmed." : "Submission confirmed: " + reason),
        SubmitClicked = true,
        Confirmed = true,
        Unconfirmed = false,
        Ats = string.IsNullOrWhiteSpace(existing.Ats) ? ats : existing.Ats,
        CapturedAt = time.GetUtcNow(),
    };

    private ApplicationEvidence BuildEvidence(PageSnapshot snapshot, FormMapping mapping, FillResult result, string ats) => new()
    {
        Url = snapshot.Url,
        PageTitle = snapshot.Title,
        FieldsFilled = result.Filled,
        FilledFields = result.Details.Take(80).ToList(),
        FilledLabels = result.Labels.Take(80).ToList(),
        SkippedLabels = result.Failed.Take(80).ToList(),
        Notes = mapping.Questions.Select(q => "Question: " + q.Label).Concat(mapping.Notes).Take(120).ToList(),
        ConfirmationText = null,
        SubmitClicked = false,
        Confirmed = false,
        Unconfirmed = false,
        Ats = ats,
        CapturedAt = time.GetUtcNow(),
    };

    private async Task<ApplicationEvidence?> SaveEvidenceAsync(Guid attemptId, ApplicationEvidence evidence, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var attempt = await db.ApplicationAttempts.FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken);
        if (attempt is null) return null;
        attempt.EvidenceJson = WorkspaceJson.Write(evidence);
        attempt.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return evidence;
    }

    private async Task<RunState?> LoadStateAsync(Guid attemptId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var attempt = await db.ApplicationAttempts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken);
        if (attempt is null) return null;
        var listing = await db.Listings.AsNoTracking().FirstOrDefaultAsync(l => l.Id == attempt.ListingId, cancellationToken);
        var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == attempt.WorkspaceId, cancellationToken);
        if (listing is null || workspace is null) return null;
        var candidate = await db.CandidateProfiles.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, cancellationToken)
            ?? new CandidateProfile();
        var answers = await db.CandidateAnswers.AsNoTracking().ToListAsync(cancellationToken);
        return new RunState(attempt, listing, workspace, candidate, answers, listing.CoverLetter);
    }

    private async Task<ApplicationAttempt?> LoadAttemptAsync(Guid attemptId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.ApplicationAttempts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken);
    }

    private Task<ApplicationAttempt?> SetStatusAsync(
        Guid attemptId,
        string status,
        string? note,
        PageSnapshot? snapshot,
        CancellationToken cancellationToken,
        ApplicationEvidence? evidence = null) =>
        SetStatusCoreAsync(attemptId, status, note, snapshot, evidence, cancellationToken);

    private Task<ApplicationAttempt?> SetStatusAsync(
        Guid attemptId,
        string status,
        string? note,
        PageSnapshot? snapshot,
        ApplicationEvidence? evidence,
        CancellationToken cancellationToken) =>
        SetStatusCoreAsync(attemptId, status, note, snapshot, evidence, cancellationToken);

    private async Task<ApplicationAttempt?> SetStatusCoreAsync(
        Guid attemptId,
        string status,
        string? note,
        PageSnapshot? snapshot,
        ApplicationEvidence? evidence,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var attempt = await db.ApplicationAttempts.FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken);
        if (attempt is null) return null;
        var now = time.GetUtcNow();
        if (status == "opening" && attempt.StartedAt is null) attempt.StartedAt = now;
        attempt.Status = status;
        attempt.Note = note ?? attempt.Note;
        if (snapshot is not null)
        {
            attempt.CurrentUrl = snapshot.Url;
            attempt.PageTitle = snapshot.Title;
        }
        if (evidence is not null) attempt.EvidenceJson = WorkspaceJson.Write(evidence);
        attempt.UpdatedAt = now;
        if (status is "submitted" or "failed" or "cancelled") attempt.FinishedAt = now;
        if (status != "failed") attempt.Error = "";
        await db.SaveChangesAsync(cancellationToken);
        return attempt;
    }

    private async Task SetFailedAsync(
        Guid attemptId,
        string message,
        PageSnapshot? snapshot,
        ApplicationEvidence? evidence,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var attempt = await db.ApplicationAttempts.FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken);
        if (attempt is null || attempt.Status == "submitted") return;
        var now = time.GetUtcNow();
        attempt.Status = "failed";
        attempt.Error = message.Length > 1000 ? message[..1000] : message;
        attempt.Note = attempt.Error;
        attempt.FinishedAt = now;
        attempt.UpdatedAt = now;
        if (snapshot is not null)
        {
            attempt.CurrentUrl = snapshot.Url;
            attempt.PageTitle = snapshot.Title;
        }
        if (evidence is not null) attempt.EvidenceJson = WorkspaceJson.Write(evidence);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task TrackPageAsync(Guid attemptId, PageSnapshot snapshot, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var attempt = await db.ApplicationAttempts.FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken);
        if (attempt is null) return;
        if (attempt.CurrentUrl == snapshot.Url && attempt.PageTitle == snapshot.Title) return;
        attempt.CurrentUrl = snapshot.Url;
        attempt.PageTitle = snapshot.Title;
        attempt.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
    }

    private const string WaitTimedOut = "wait_timeout";

    private async Task<string?> WaitForStatusChangeAsync(
        Guid attemptId,
        string waitingStatus,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        IPage? page = null)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsPageClosed(page))
            {
                await HandleBrowserClosedAsync(attemptId, cancellationToken);
                return "browser_closed";
            }
            var attempt = await LoadAttemptAsync(attemptId, cancellationToken);
            if (attempt is null) return null;
            if (attempt.Status != waitingStatus) return attempt.Status;
            await Task.Delay(300, cancellationToken);
        }
        // Keep the attempt in its waiting status so the user can resolve it later and the
        // batch can move on to other listings instead of failing this one.
        logger.LogInformation("Attempt {AttemptId} is still waiting for the user after {Minutes} minutes; leaving it open for a later Resume.", attemptId, Math.Round(timeout.TotalMinutes));
        return WaitTimedOut;
    }

    private static bool IsPageClosed(IPage? page)
    {
        if (page is null) return false;
        try { return page.IsClosed; }
        catch { return true; }
    }

    private async Task HandleBrowserClosedAsync(Guid attemptId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var attempt = await db.ApplicationAttempts.FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken);
        if (attempt is null || attempt.Status is "submitted" or "cancelled") return;
        attempt.Status = "needs_user";
        attempt.Note = "The automation browser page was closed before the application finished. Click Resume automation to reopen the posting and continue.";
        attempt.Error = "";
        attempt.FinishedAt = null;
        attempt.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task SyncQuestionsAsync(
        Guid attemptId,
        Guid listingId,
        IReadOnlyList<QuestionRequest> requests,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.ApplicationQuestions
            .Where(q => q.AttemptId == attemptId)
            .ToListAsync(cancellationToken);
        var wanted = new Dictionary<string, QuestionRequest>(StringComparer.OrdinalIgnoreCase);
        foreach (var request in requests)
        {
            var key = CandidateService.NormalizeKey(request.Label);
            if (key.Length == 0) key = request.FieldKey;
            if (!wanted.ContainsKey(key)) wanted[key] = request;
        }
        foreach (var question in existing.Where(q => !q.Answered))
        {
            var key = CandidateService.NormalizeKey(question.Label);
            if (key.Length == 0) key = question.FieldKey;
            if (!wanted.ContainsKey(key)) db.ApplicationQuestions.Remove(question);
        }
        var existingKeys = existing
            .Select(q => CandidateService.NormalizeKey(q.Label.Length > 0 ? q.Label : q.FieldKey))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var now = time.GetUtcNow();
        foreach (var (key, request) in wanted)
        {
            if (existingKeys.Contains(key)) continue;
            db.ApplicationQuestions.Add(new ApplicationQuestion
            {
                Id = Guid.NewGuid(),
                AttemptId = attemptId,
                ListingId = listingId,
                FieldKey = request.FieldKey,
                Label = request.Label,
                FieldType = request.FieldType,
                OptionsJson = WorkspaceJson.Write(request.Options),
                Answer = "",
                Answered = false,
                CreatedAt = now,
            });
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<List<ApplicationQuestion>> GetUnansweredQuestionsAsync(Guid attemptId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.ApplicationQuestions.AsNoTracking()
            .Where(q => q.AttemptId == attemptId && !q.Answered)
            .OrderBy(q => q.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    private async Task MarkSubmittedCoreAsync(
        Guid attemptId,
        string note,
        PageSnapshot snapshot,
        ApplicationEvidence? evidence,
        CancellationToken cancellationToken,
        string ats = "")
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var attempt = await db.ApplicationAttempts.FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken);
        if (attempt is null) return;
        if (attempt.Status == "submitted") return;
        var listing = await db.Listings.FirstOrDefaultAsync(l => l.Id == attempt.ListingId, cancellationToken);
        if (listing is null) return;
        if (listing.Status == ListingStatuses.Applied)
        {
            await SetFailedAsync(attemptId, "This listing is already marked as applied.", snapshot, evidence, cancellationToken);
            return;
        }
        var now = time.GetUtcNow();
        listing.Status = ListingStatuses.Applied;
        if (string.IsNullOrWhiteSpace(listing.CoverLetter))
        {
            var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == listing.WorkspaceId, cancellationToken);
            if (workspace is not null)
            {
                var profile = WorkspaceJson.ReadProfile(workspace.ProfileJson);
                var today = DateOnly.FromDateTime(time.GetLocalNow().Date);
                listing.CoverLetter = CoverLetterGenerator.Generate(listing, workspace, profile, WorkspaceResume.ForAi(workspace), today);
                listing.CoverLetterUpdatedAt = now;
            }
        }
        attempt.Status = "submitted";
        attempt.Note = note;
        attempt.Error = "";
        attempt.CurrentUrl = snapshot.Url;
        attempt.PageTitle = snapshot.Title;
        attempt.FinishedAt = now;
        attempt.UpdatedAt = now;
        if (evidence is null)
        {
            ApplicationEvidence? existing = null;
            try
            {
                existing = WorkspaceJson.Deserialize<ApplicationEvidence>(attempt.EvidenceJson);
            }
            catch { /* keep empty */ }
            var text = snapshot.BodyText.Length > 800 ? snapshot.BodyText[..800] : snapshot.BodyText;
            evidence = new ApplicationEvidence
            {
                Url = snapshot.Url,
                PageTitle = snapshot.Title,
                FieldsFilled = existing?.FieldsFilled ?? 0,
                FilledFields = existing?.FilledFields ?? [],
                FilledLabels = existing?.FilledLabels ?? [],
                SkippedLabels = existing?.SkippedLabels ?? [],
                Notes = existing?.Notes ?? [],
                ConfirmationText = snapshot.SuccessSuspected ? text : "Submission confirmed.",
                SubmitClicked = existing?.SubmitClicked ?? true,
                Confirmed = true,
                Unconfirmed = false,
                Ats = string.IsNullOrWhiteSpace(existing?.Ats) ? ats : existing!.Ats,
                CapturedAt = time.GetUtcNow(),
            };
        }
        attempt.EvidenceJson = WorkspaceJson.Write(evidence);
        var batchItems = await db.ApplicationBatchItems
            .Where(i => i.AttemptId == attemptId && i.Status != "submitted")
            .ToListAsync(cancellationToken);
        foreach (var batchItem in batchItems)
        {
            batchItem.Status = "submitted";
            batchItem.Error = "";
            batchItem.UpdatedAt = now;
        }
        await db.SaveChangesAsync(cancellationToken);
        await NotifyAsync($"Application submitted: {listing.Title} at {listing.Company}.", cancellationToken);
    }

    private async Task NotifyQuestionsAsync(RunState state, IReadOnlyList<ApplicationQuestion> questions, CancellationToken cancellationToken)
    {
        var lines = new List<string>
        {
            $"AgentJob needs answers before applying to {state.Listing.Title} at {state.Listing.Company}:",
        };
        foreach (var question in questions.Take(5))
        {
            var shortId = question.Id.ToString("N")[..8];
            lines.Add($"- [#{shortId}] {question.Label}");
        }
        lines.Add("Reply here with the answer, or use: /answer <id> <answer>");
        await NotifyAsync(string.Join("\n", lines), cancellationToken);
    }

    private async Task NotifyAsync(string text, CancellationToken cancellationToken)
    {
        if (telegram is null) return;
        try
        {
            await telegram.SendTextAsync(text, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning(error, "Could not send a Telegram application update");
        }
    }

    private static PageControl? FindControl(PageSnapshot snapshot, Regex include, Regex exclude, bool preferSubmit)
    {
        var matches = snapshot.Controls
            .Where(control => !control.Disabled && control.Kind is "button" or "link")
            .Select(control => new { Control = control, Score = ScoreControl(control, snapshot.Url, include, exclude, preferSubmit) })
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .ToList();
        return matches.FirstOrDefault()?.Control;
    }

    private static bool TryAbsoluteHttp(string? url) =>
        Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    private static bool SameDocument(string? url, string? currentUrl)
    {
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var candidate)) return true;
        if (!Uri.TryCreate((currentUrl ?? "").Trim(), UriKind.Absolute, out var current)) return false;
        return string.Equals(candidate.AbsolutePath.TrimEnd('/'), current.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) &&
               string.Equals(candidate.Authority, current.Authority, StringComparison.OrdinalIgnoreCase);
    }

    private static int ScoreControl(PageControl control, string? currentUrl, Regex include, Regex exclude, bool preferSubmit)
    {
        var text = control.Text.Trim();
        if (text.Length == 0 || exclude.IsMatch(text)) return 0;
        if (!include.IsMatch(text)) return 0;
        var score = 10;
        if (preferSubmit && control.ControlType == "submit") score += 20;
        if (preferSubmit && control.Kind == "link")
        {
            // A link that only scrolls to another part of the same page (“Bewerben” → #application-form)
            // is a navigation shortcut, never the control that submits the form.
            var href = control.Href.Trim();
            if (href.StartsWith('#') || href.Contains('#') && SameDocument(href, currentUrl)) score -= 25;
            else score -= 5;
        }
        if (preferSubmit && Regex.IsMatch(text, @"(?<![a-z0-9])(submit|send|senden|absenden|abschicken)(?![a-z0-9])", RegexOptions.IgnoreCase)) score += 15;
        if (!preferSubmit && Regex.IsMatch(text, @"(?<![a-z0-9])(apply now|easy apply|jetzt bewerben)(?![a-z0-9])", RegexOptions.IgnoreCase)) score += 10;
        if (text.Length > 80) score -= 5;
        return score;
    }

    private string? ResolveCvPath(Workspace workspace)
    {
        if (!string.IsNullOrWhiteSpace(workspace.CvFilePath) && File.Exists(workspace.CvFilePath)) return workspace.CvFilePath;
        var directory = Path.Combine(paths.CvDirectory, workspace.Id.ToString());
        if (!Directory.Exists(directory)) return null;
        return Directory.GetFiles(directory).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }

    /// <summary>Writes the listing's cover letter text as a small PDF file that can be uploaded to apply forms.</summary>
    private async Task<string?> PrepareCoverLetterPdfAsync(Listing listing, CancellationToken cancellationToken)
    {
        var text = listing.CoverLetter;
        if (string.IsNullOrWhiteSpace(text))
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == listing.WorkspaceId, cancellationToken);
            if (workspace is not null)
            {
                var profile = WorkspaceJson.ReadProfile(workspace.ProfileJson);
                var today = DateOnly.FromDateTime(time.GetLocalNow().Date);
                text = CoverLetterGenerator.Generate(listing, workspace, profile, WorkspaceResume.ForAi(workspace), today);
            }
        }
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            var bytes = SimplePdfWriter.Render(text);
            var directory = Path.Combine(Path.GetTempPath(), "autojob-cover-letters");
            Directory.CreateDirectory(directory);
            var slug = new string(listing.Company.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');
            if (slug.Length == 0) slug = "company";
            if (slug.Length > 40) slug = slug[..40];
            var path = Path.Combine(directory, $"cover-letter-{slug}-{listing.Id:N}.pdf");
            await File.WriteAllBytesAsync(path, bytes, cancellationToken);
            return path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "Cover letter PDF could not be prepared for listing {ListingId}", listing.Id);
            return null;
        }
    }

    public async Task<ApplicationBatchDto> StartBatchAsync(
        Guid workspaceId,
        StartApplicationBatchRequest request,
        CancellationToken cancellationToken = default)
    {
        // Review mode was removed: a batch always applies automatically.
        var mode = string.IsNullOrWhiteSpace(request.Mode) ? "auto" : request.Mode.Trim().ToLowerInvariant();
        if (mode == "review") mode = "auto";
        if (mode != "auto")
            throw new ValidationProblemException("Application mode must be auto.");

        var hasIds = request.ListingIds is { Count: > 0 };
        var scope = hasIds
            ? "selected"
            : string.IsNullOrWhiteSpace(request.Scope) ? "strong" : request.Scope.Trim().ToLowerInvariant();
        if (scope is not ("selected" or "strong" or "all"))
            throw new ValidationProblemException("Batch scope must be selected, strong or all.");

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var workspace = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == workspaceId, cancellationToken)
            ?? throw new NotFoundException("Workspace not found.");
        var existingBatch = await db.ApplicationBatches
            .Where(b => b.WorkspaceId == workspaceId && (b.Status == "queued" || b.Status == "running" || b.Status == "paused"))
            .OrderByDescending(b => b.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (existingBatch is not null)
            throw new ConflictException("Resume or cancel the current application batch before starting another.");

        var profile = WorkspaceJson.ReadProfile(workspace.ProfileJson);
        string[] blockingStatuses = ["queued", "opening", "needs_user", "needs_input", "ready", "submitting"];
        var unavailable = db.ApplicationAttempts
            .Where(a => a.WorkspaceId == workspaceId &&
                (a.Status == "submitted" || blockingStatuses.Contains(a.Status)))
            .Select(a => a.ListingId);
        var query = db.Listings.Where(l =>
            l.WorkspaceId == workspaceId &&
            l.Status != ListingStatuses.Applied &&
            l.Status != ListingStatuses.Dismissed &&
            l.Status != ListingStatuses.Rejected &&
            l.Liveness != "expired" &&
            (l.JobUrl != "" || l.DirectUrl != null) &&
            !unavailable.Contains(l.Id));
        var ids = hasIds ? request.ListingIds!.Distinct().ToList() : [];
        if (hasIds)
        {
            query = query.Where(l => ids.Contains(l.Id));
        }
        else if (scope == "strong")
        {
            query = query.Where(l => !l.Excluded && l.Eligibility != "mismatch" && l.Score >= profile.MinScore);
        }
        else if (scope == "all")
        {
            query = query.Where(l => !l.Excluded);
        }

        var requestedLimit = request.Limit is > 0 ? request.Limit.Value : hasIds ? ids.Count : 25;
        var limit = Math.Clamp(requestedLimit, 1, 100);
        List<Listing> candidates;
        if (hasIds)
        {
            var order = ids.Select((id, index) => (id, index)).ToDictionary(item => item.id, item => item.index);
            var fetched = await query.ToListAsync(cancellationToken);
            candidates = fetched
                .OrderBy(l => order.GetValueOrDefault(l.Id, int.MaxValue))
                .Take(limit)
                .ToList();
        }
        else
        {
            candidates = await query
                .OrderByDescending(l => l.Score)
                .ThenByDescending(l => l.PostedDate)
                .ThenByDescending(l => l.FirstSeenAt)
                .Take(limit)
                .ToListAsync(cancellationToken);
        }
        if (candidates.Count == 0)
            throw new ValidationProblemException("No eligible listings were found for this batch. Listings already applied to, dismissed, or with an active application are skipped.");

        var now = time.GetUtcNow();
        var batch = new ApplicationBatch
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            Mode = mode,
            Scope = scope,
            Status = "queued",
            Note = $"Queued {candidates.Count} listing{(candidates.Count == 1 ? "" : "s")}.",
            TotalCount = candidates.Count,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.ApplicationBatches.Add(batch);
        for (var index = 0; index < candidates.Count; index++)
        {
            var listing = candidates[index];
            db.ApplicationBatchItems.Add(new ApplicationBatchItem
            {
                Id = Guid.NewGuid(),
                BatchId = batch.Id,
                ListingId = listing.Id,
                Position = index,
                Status = "queued",
                Title = listing.Title,
                Company = listing.Company,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }
        await db.SaveChangesAsync(cancellationToken);
        var mapped = await MapBatchAsync(db, batch, cancellationToken);
        // Start the worker after the response snapshot is built so its first
        // database writes cannot race this request.
        EnsureBatchRunning(batch.Id);
        return mapped;
    }

    public async Task<IReadOnlyList<ApplicationBatchDto>> ListBatchesAsync(
        Guid workspaceId,
        int take = 10,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var batches = await db.ApplicationBatches.AsNoTracking()
            .Where(b => b.WorkspaceId == workspaceId)
            .OrderByDescending(b => b.CreatedAt)
            .Take(Math.Clamp(take <= 0 ? 10 : take, 1, 50))
            .ToListAsync(cancellationToken);
        if (batches.Count == 0) return [];
        var batchIds = batches.Select(b => b.Id).ToList();
        var items = await db.ApplicationBatchItems.AsNoTracking()
            .Where(i => batchIds.Contains(i.BatchId))
            .OrderBy(i => i.Position)
            .ToListAsync(cancellationToken);
        var byBatch = items.GroupBy(i => i.BatchId).ToDictionary(group => group.Key, group => group.ToList());
        return batches.Select(batch => MapBatch(batch, byBatch.GetValueOrDefault(batch.Id, []))).ToList();
    }

    public async Task<ApplicationBatchDto> GetBatchAsync(Guid batchId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var batch = await db.ApplicationBatches.AsNoTracking().FirstOrDefaultAsync(b => b.Id == batchId, cancellationToken)
            ?? throw new NotFoundException("Application batch not found.");
        var items = await db.ApplicationBatchItems.AsNoTracking()
            .Where(i => i.BatchId == batchId)
            .OrderBy(i => i.Position)
            .ToListAsync(cancellationToken);
        return MapBatch(batch, items);
    }

    public async Task<ApplicationBatchDto> PauseBatchAsync(Guid batchId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var batch = await db.ApplicationBatches.FirstOrDefaultAsync(b => b.Id == batchId, cancellationToken)
            ?? throw new NotFoundException("Application batch not found.");
        if (batch.Status is "completed" or "cancelled" or "failed")
            throw new ConflictException($"This batch is already {batch.Status}.");
        if (batch.Status == "paused")
            return await MapBatchAsync(db, batch, cancellationToken);
        batch.Status = "paused";
        batch.Note = "Paused by you. The current application is still open in the browser.";
        batch.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return await MapBatchAsync(db, batch, cancellationToken);
    }

    public async Task<ApplicationBatchDto> ResumeBatchAsync(Guid batchId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var batch = await db.ApplicationBatches.FirstOrDefaultAsync(b => b.Id == batchId, cancellationToken)
            ?? throw new NotFoundException("Application batch not found.");
        if (batch.Status is "completed" or "cancelled" or "failed")
            throw new ConflictException($"This batch is already {batch.Status}.");
        batch.Status = "running";
        batch.Error = "";
        batch.Note = "Resuming the batch.";
        batch.UpdatedAt = time.GetUtcNow();
        if (batch.StartedAt is null) batch.StartedAt = batch.UpdatedAt;
        await db.SaveChangesAsync(cancellationToken);
        EnsureBatchRunning(batchId);
        return await MapBatchAsync(db, batch, cancellationToken);
    }

    public async Task<ApplicationBatchDto> CancelBatchAsync(Guid batchId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var batch = await db.ApplicationBatches.FirstOrDefaultAsync(b => b.Id == batchId, cancellationToken)
            ?? throw new NotFoundException("Application batch not found.");
        if (batch.Status is "completed" or "cancelled")
            throw new ConflictException($"This batch is already {batch.Status}.");
        var now = time.GetUtcNow();
        var items = await db.ApplicationBatchItems.Where(i => i.BatchId == batchId).ToListAsync(cancellationToken);
        var activeAttempts = items
            .Where(i => (i.Status is "running" or "needs_user" or "prepared") && i.AttemptId is not null)
            .Select(i => i.AttemptId!.Value)
            .Distinct()
            .ToList();
        foreach (var item in items.Where(i => i.Status is "queued" or "running" or "needs_user" or "prepared"))
        {
            item.Status = "cancelled";
            item.UpdatedAt = now;
        }
        batch.Status = "cancelled";
        batch.Note = "Cancelled.";
        batch.Error = "";
        batch.FinishedAt = now;
        batch.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        if (_batchCancellations.TryGetValue(batchId, out var cts))
        {
            try { cts.Cancel(); } catch { /* already disposed */ }
        }
        foreach (var attemptId in activeAttempts)
        {
            try { await CancelAsync(attemptId, CancellationToken.None); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(error, "Could not cancel application attempt {AttemptId} while cancelling a batch", attemptId);
            }
        }
        await using var fresh = await dbFactory.CreateDbContextAsync(cancellationToken);
        var updated = await fresh.ApplicationBatches.AsNoTracking().FirstAsync(b => b.Id == batchId, cancellationToken);
        var updatedItems = await fresh.ApplicationBatchItems.AsNoTracking()
            .Where(i => i.BatchId == batchId).OrderBy(i => i.Position).ToListAsync(cancellationToken);
        return MapBatch(updated, updatedItems);
    }

    public async Task<ApplicationBatchDto> SkipBatchCurrentAsync(Guid batchId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var batch = await db.ApplicationBatches.FirstOrDefaultAsync(b => b.Id == batchId, cancellationToken)
            ?? throw new NotFoundException("Application batch not found.");
        if (batch.Status is "completed" or "cancelled")
            throw new ConflictException($"This batch is already {batch.Status}.");
        var now = time.GetUtcNow();
        var current = await db.ApplicationBatchItems
            .Where(i => i.BatchId == batchId && (i.Status == "running" || i.Status == "needs_user" || i.Status == "prepared"))
            .OrderBy(i => i.Position)
            .FirstOrDefaultAsync(cancellationToken);
        Guid? attemptId = null;
        if (current is not null)
        {
            current.Status = "skipped";
            current.Error = "Skipped by you.";
            current.UpdatedAt = now;
            attemptId = current.AttemptId;
        }
        batch.Status = "running";
        batch.Note = "Skipping the current listing and continuing.";
        batch.Error = "";
        batch.UpdatedAt = now;
        if (batch.StartedAt is null) batch.StartedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        if (attemptId is not null)
        {
            try { await CancelAsync(attemptId.Value, CancellationToken.None); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(error, "Could not cancel skipped application attempt {AttemptId}", attemptId);
            }
        }
        EnsureBatchRunning(batchId);
        await using var fresh = await dbFactory.CreateDbContextAsync(cancellationToken);
        var updated = await fresh.ApplicationBatches.AsNoTracking().FirstAsync(b => b.Id == batchId, cancellationToken);
        var items = await fresh.ApplicationBatchItems.AsNoTracking()
            .Where(i => i.BatchId == batchId).OrderBy(i => i.Position).ToListAsync(cancellationToken);
        return MapBatch(updated, items);
    }

    private void EnsureBatchRunning(Guid batchId)
    {
        if (_batchActive.ContainsKey(batchId)) return;
        _ = Task.Run(() => RunBatchAsync(batchId));
    }

    private async Task RunBatchAsync(Guid batchId)
    {
        if (!_batchActive.TryAdd(batchId, 0)) return;
        var cts = new CancellationTokenSource();
        _batchCancellations[batchId] = cts;
        try
        {
            await ExecuteBatchAsync(batchId, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // CancelBatchAsync records the cancelled status.
        }
        catch (Exception error)
        {
            logger.LogError(error, "Application batch {BatchId} stopped unexpectedly", batchId);
            await FailBatchAsync(batchId, "The application batch stopped unexpectedly: " + error.Message);
        }
        finally
        {
            _batchActive.TryRemove(batchId, out _);
            if (_batchCancellations.TryRemove(batchId, out var source)) source.Dispose();
            // Resume can arrive while this worker is still winding down after a pause.
            // Re-check the stored status once the worker slot is free so it is not lost.
            try
            {
                var status = await LoadBatchStatusAsync(batchId, CancellationToken.None);
                if (status is "queued" or "running") EnsureBatchRunning(batchId);
            }
            catch
            {
                // The batch may have been removed with its workspace.
            }
        }
    }

    private async Task ExecuteBatchAsync(Guid batchId, CancellationToken cancellationToken)
    {
        var consecutiveFailures = 0;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var batch = await db.ApplicationBatches.FirstOrDefaultAsync(b => b.Id == batchId, cancellationToken);
            if (batch is null || batch.Status is not ("queued" or "running")) return;
            batch.Status = "running";
            batch.Error = "";
            batch.Note = "Preparing the next application.";
            batch.StartedAt ??= time.GetUtcNow();
            batch.UpdatedAt = time.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ApplicationBatch batch;
            List<ApplicationBatchItem> items;
            await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            {
                batch = await db.ApplicationBatches.AsNoTracking().FirstOrDefaultAsync(b => b.Id == batchId, cancellationToken)
                    ?? throw new NotFoundException("Application batch not found.");
                if (batch.Status != "running") return;
                items = await db.ApplicationBatchItems.AsNoTracking()
                    .Where(i => i.BatchId == batchId)
                    .OrderBy(i => i.Position)
                    .ToListAsync(cancellationToken);
            }

            var item = items
                .Where(i => i.Status is "queued" or "running" or "prepared")
                .OrderBy(i => i.Position)
                .FirstOrDefault();
            if (item is null)
            {
                await RefreshBatchNeedsUserItemsAsync(batchId);
                await CompleteBatchAsync(batchId);
                return;
            }

            var currentSettings = await settings.GetAsync(cancellationToken);
            var todayCount = await CountSubmittedTodayAsync(cancellationToken);
            if (currentSettings.AutoApplyDailyLimit <= 0 || todayCount >= currentSettings.AutoApplyDailyLimit)
            {
                await PauseBatchWithNoteAsync(
                    batchId,
                    $"Daily auto-apply limit reached ({todayCount} of {currentSettings.AutoApplyDailyLimit}). Raise the limit in Settings and resume the batch.");
                return;
            }

            Guid attemptId;
            if (item.AttemptId is null)
            {
                try
                {
                    var started = await StartAsync(item.ListingId, batch.Mode, cancellationToken);
                    attemptId = started.Id;
                }
                catch (Exception error) when (error is ConflictException or ValidationProblemException or NotFoundException)
                {
                    await SetBatchItemStatusAsync(batchId, item.Id, "failed", null, error.Message);
                    consecutiveFailures++;
                    if (consecutiveFailures >= 3)
                    {
                        await PauseBatchWithNoteAsync(batchId, "Paused after 3 listings could not be started: " + error.Message);
                        return;
                    }
                    continue;
                }
                await SetBatchRunningItemAsync(batchId, item, attemptId);
            }
            else
            {
                attemptId = item.AttemptId.Value;
                await SetBatchRunningItemAsync(batchId, item, attemptId);
            }

            var watch = Stopwatch.StartNew();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var batchState = await LoadBatchStatusAsync(batchId, cancellationToken);
                if (batchState is null || batchState != "running") return;
                var itemState = await LoadBatchItemStatusAsync(item.Id, cancellationToken);
                if (itemState is "skipped" or "cancelled") break;
                var attempt = await LoadAttemptAsync(attemptId, cancellationToken);
                if (attempt is null)
                {
                    await SetBatchItemStatusAsync(batchId, item.Id, "failed", attemptId, "The application attempt could not be found.");
                    consecutiveFailures++;
                    break;
                }
                if (attempt.Status == "submitted")
                {
                    await SetBatchItemStatusAsync(batchId, item.Id, "submitted", attemptId, "");
                    await NotifyBatchProgressAsync(batchId, item.Title, item.Company, "submitted", cancellationToken);
                    consecutiveFailures = 0;
                    break;
                }
                if (attempt.Status == "failed")
                {
                    await SetBatchItemStatusAsync(batchId, item.Id, "failed", attemptId, attempt.Error);
                    consecutiveFailures++;
                    break;
                }
                if (attempt.Status == "cancelled")
                {
                    await SetBatchItemStatusAsync(batchId, item.Id, "skipped", attemptId, "Cancelled.");
                    break;
                }
                if (attempt.Status is "needs_user" or "needs_input")
                {
                    // One listing that needs the user (sign-in, CAPTCHA, an open question) must not
                    // stop the rest of the batch: record it as needs-you and keep going.
                    await SetBatchItemStatusAsync(batchId, item.Id, "needs_user", attemptId, attempt.Note);
                    await NotifyBatchProgressAsync(batchId, item.Title, item.Company, "needs_user", cancellationToken);
                    break;
                }
                if (watch.Elapsed > TimeSpan.FromMinutes(10))
                {
                    await SetBatchItemStatusAsync(batchId, item.Id, "failed", attemptId, "The application took too long and was paused.");
                    await PauseBatchWithNoteAsync(batchId, "Paused after an application took more than 10 minutes.");
                    return;
                }
                await Task.Delay(300, cancellationToken);
            }

            if (consecutiveFailures >= 3)
            {
                await PauseBatchWithNoteAsync(batchId, "Paused after 3 applications failed in a row. Check the browser and resume when ready.");
                return;
            }
            await Task.Delay(300, cancellationToken);
        }
    }

    private async Task<int> CountSubmittedTodayAsync(CancellationToken cancellationToken)
    {
        var todayLocal = DateOnly.FromDateTime(time.GetLocalNow().Date);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var attempts = await db.ApplicationAttempts.AsNoTracking()
            .Where(a => a.Status == "submitted")
            .Select(a => new { a.CreatedAt, a.FinishedAt })
            .ToListAsync(cancellationToken);
        return attempts.Count(item =>
            DateOnly.FromDateTime((item.FinishedAt ?? item.CreatedAt).ToLocalTime().DateTime) == todayLocal);
    }

    private async Task<string?> LoadBatchStatusAsync(Guid batchId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.ApplicationBatches.AsNoTracking()
            .Where(b => b.Id == batchId)
            .Select(b => b.Status)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<string?> LoadBatchItemStatusAsync(Guid itemId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.ApplicationBatchItems.AsNoTracking()
            .Where(i => i.Id == itemId)
            .Select(i => i.Status)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task SetBatchRunningItemAsync(Guid batchId, ApplicationBatchItem item, Guid attemptId)
    {
        var now = time.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync();
        var batch = await db.ApplicationBatches.FirstOrDefaultAsync(b => b.Id == batchId);
        if (batch is not null)
        {
            batch.CurrentListingId = item.ListingId;
            batch.CurrentAttemptId = attemptId;
            batch.CurrentTitle = item.Title;
            batch.CurrentCompany = item.Company;
            batch.Note = $"Applying to {item.Title} at {item.Company}.";
            batch.UpdatedAt = now;
        }
        var row = await db.ApplicationBatchItems.FirstOrDefaultAsync(i => i.Id == item.Id);
        if (row is not null)
        {
            row.Status = "running";
            row.AttemptId = attemptId;
            row.Error = "";
            row.UpdatedAt = now;
        }
        await db.SaveChangesAsync();
    }

    private async Task SetBatchItemStatusAsync(Guid batchId, Guid itemId, string status, Guid? attemptId, string error)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var row = await db.ApplicationBatchItems.FirstOrDefaultAsync(i => i.Id == itemId);
        var now = time.GetUtcNow();
        if (row is not null)
        {
            if (row.Status is "skipped" or "cancelled") return;
            row.Status = status;
            if (attemptId is not null) row.AttemptId = attemptId;
            row.Error = string.IsNullOrWhiteSpace(error) ? "" : error.Length > 500 ? error[..500] : error;
            row.UpdatedAt = now;
        }
        var batch = await db.ApplicationBatches.FirstOrDefaultAsync(b => b.Id == batchId);
        if (batch is not null)
        {
            batch.UpdatedAt = now;
        }
        await db.SaveChangesAsync();
    }

    private async Task PauseBatchWithNoteAsync(Guid batchId, string note)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var batch = await db.ApplicationBatches.FirstOrDefaultAsync(b => b.Id == batchId);
        if (batch is null || batch.Status is not ("queued" or "running")) return;
        batch.Status = "paused";
        batch.Note = note;
        batch.Error = "";
        batch.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync();
    }

    private async Task CompleteBatchAsync(Guid batchId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var batch = await db.ApplicationBatches.FirstOrDefaultAsync(b => b.Id == batchId);
        if (batch is null || batch.Status != "running") return;
        var items = await db.ApplicationBatchItems.AsNoTracking()
            .Where(i => i.BatchId == batchId)
            .ToListAsync();
        var submitted = items.Count(i => i.Status == "submitted");
        var prepared = items.Count(i => i.Status == "prepared");
        var needsUser = items.Count(i => i.Status == "needs_user");
        var failed = items.Count(i => i.Status == "failed");
        var skipped = items.Count(i => i.Status is "skipped" or "cancelled");
        var now = time.GetUtcNow();
        batch.Status = failed > 0 && submitted == 0 && prepared == 0 && needsUser == 0 ? "failed" : "completed";
        batch.Note = $"Batch finished: {submitted} submitted, {needsUser} need you, {skipped} skipped, {failed} failed.";
        batch.Error = "";
        batch.CurrentListingId = null;
        batch.CurrentAttemptId = null;
        batch.CurrentTitle = "";
        batch.CurrentCompany = "";
        batch.FinishedAt = now;
        batch.UpdatedAt = now;
        await db.SaveChangesAsync();
        await NotifyAsync(batch.Note, CancellationToken.None);
    }

    private async Task RefreshBatchNeedsUserItemsAsync(Guid batchId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var items = await db.ApplicationBatchItems
            .Where(i => i.BatchId == batchId && i.Status == "needs_user" && i.AttemptId != null)
            .ToListAsync();
        if (items.Count == 0) return;
        var attemptIds = items.Select(i => i.AttemptId!.Value).Distinct().ToList();
        var attempts = await db.ApplicationAttempts.AsNoTracking()
            .Where(a => attemptIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, a => a.Status);
        var now = time.GetUtcNow();
        var changed = false;
        foreach (var item in items)
        {
            if (!attempts.TryGetValue(item.AttemptId!.Value, out var status)) continue;
            var mapped = status switch
            {
                "submitted" => "submitted",
                "failed" => "failed",
                "cancelled" => "skipped",
                _ => null,
            };
            if (mapped is null) continue;
            item.Status = mapped;
            item.UpdatedAt = now;
            changed = true;
        }
        if (changed) await db.SaveChangesAsync();
    }

    private async Task FailBatchAsync(Guid batchId, string message)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var batch = await db.ApplicationBatches.FirstOrDefaultAsync(b => b.Id == batchId);
        if (batch is null || batch.Status is "completed" or "cancelled") return;
        var now = time.GetUtcNow();
        batch.Status = "failed";
        batch.Error = message.Length > 1000 ? message[..1000] : message;
        batch.Note = batch.Error;
        batch.FinishedAt = now;
        batch.UpdatedAt = now;
        await db.SaveChangesAsync();
    }

    private async Task NotifyBatchProgressAsync(Guid batchId, string title, string company, string outcome, CancellationToken cancellationToken)
    {
        if (telegram is null) return;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var batch = await db.ApplicationBatches.AsNoTracking().FirstOrDefaultAsync(b => b.Id == batchId, cancellationToken);
        if (batch is null) return;
        var items = await db.ApplicationBatchItems.AsNoTracking()
            .Where(i => i.BatchId == batchId)
            .ToListAsync(cancellationToken);
        var done = items.Count(i => i.Status is "submitted" or "prepared" or "failed" or "skipped" or "cancelled" or "needs_user");
        await NotifyAsync(
            $"Batch progress {done}/{items.Count}: {title} at {company} {outcome}.",
            cancellationToken);
    }

    private async Task<ApplicationBatchDto> MapBatchAsync(AgentJobDb db, ApplicationBatch batch, CancellationToken cancellationToken)
    {
        var items = await db.ApplicationBatchItems.AsNoTracking()
            .Where(i => i.BatchId == batch.Id)
            .OrderBy(i => i.Position)
            .ToListAsync(cancellationToken);
        return MapBatch(batch, items);
    }

    private static ApplicationBatchDto MapBatch(ApplicationBatch batch, IReadOnlyList<ApplicationBatchItem> items) =>
        new(
            batch.Id,
            batch.WorkspaceId,
            batch.Mode,
            batch.Scope,
            batch.Status,
            batch.Note,
            batch.Error,
            items.Count > 0 ? items.Count : batch.TotalCount,
            items.Count(i => i.Status is "submitted" or "prepared" or "failed" or "skipped" or "cancelled" or "needs_user"),
            items.Count(i => i.Status == "submitted"),
            items.Count(i => i.Status == "prepared"),
            items.Count(i => i.Status == "needs_user"),
            items.Count(i => i.Status == "failed"),
            items.Count(i => i.Status is "skipped" or "cancelled"),
            batch.CurrentListingId,
            batch.CurrentAttemptId,
            batch.CurrentTitle,
            batch.CurrentCompany,
            items.Select(i => new ApplicationBatchItemDto(
                i.Id,
                i.ListingId,
                i.Position,
                i.Status,
                i.AttemptId,
                i.Title,
                i.Company,
                i.Error,
                i.UpdatedAt ?? i.CreatedAt)).ToList(),
            batch.CreatedAt,
            batch.StartedAt,
            batch.FinishedAt,
            batch.UpdatedAt);

    private async Task<ApplicationAttemptDto> MapAttemptAsync(AgentJobDb db, ApplicationAttempt attempt, CancellationToken cancellationToken)
    {
        var mapped = await MapAttemptsAsync(db, [attempt], cancellationToken);
        return mapped[0];
    }

    private async Task<IReadOnlyList<ApplicationAttemptDto>> MapAttemptsAsync(
        AgentJobDb db,
        IReadOnlyList<ApplicationAttempt> attempts,
        CancellationToken cancellationToken)
    {
        if (attempts.Count == 0) return [];
        var attemptIds = attempts.Select(a => a.Id).ToList();
        var listingIds = attempts.Select(a => a.ListingId).Distinct().ToList();
        var questions = await db.ApplicationQuestions.AsNoTracking()
            .Where(q => attemptIds.Contains(q.AttemptId))
            .OrderBy(q => q.CreatedAt)
            .ToListAsync(cancellationToken);
        var listings = await db.Listings.AsNoTracking()
            .Where(l => listingIds.Contains(l.Id))
            .Select(l => new { l.Id, l.Title, l.Company })
            .ToListAsync(cancellationToken);
        var byListing = listings.ToDictionary(l => l.Id);
        var byAttempt = questions.GroupBy(q => q.AttemptId).ToDictionary(g => g.Key, g => g.ToList());
        return attempts.Select(attempt =>
        {
            var info = byListing.GetValueOrDefault(attempt.ListingId);
            var fieldsFilled = 0;
            ApplicationEvidenceDto? evidenceDto = null;
            try
            {
                var evidence = string.IsNullOrWhiteSpace(attempt.EvidenceJson)
                    ? null
                    : WorkspaceJson.Deserialize<ApplicationEvidence>(attempt.EvidenceJson);
                fieldsFilled = evidence?.FieldsFilled ?? 0;
                if (evidence is not null)
                {
                    var storedFields = evidence.FilledFields ?? [];
                    var storedLabels = evidence.FilledLabels ?? [];
                    var filledFields = storedFields.Count > 0
                        ? storedFields
                        : storedLabels
                            .Where(label => !label.StartsWith("Skipped ", StringComparison.OrdinalIgnoreCase))
                            .Select(label => new ApplicationFilledField(label, "", ""))
                            .ToList();
                    evidenceDto = new ApplicationEvidenceDto(
                        evidence.Url,
                        evidence.PageTitle,
                        evidence.FieldsFilled,
                        filledFields.Take(80).ToList(),
                        (evidence.FilledLabels ?? []).Take(80).ToList(),
                        (evidence.SkippedLabels ?? []).Take(80).ToList(),
                        (evidence.Notes ?? []).Take(120).ToList(),
                        evidence.ConfirmationText,
                        evidence.CapturedAt == default ? null : evidence.CapturedAt,
                        evidence.SubmitClicked,
                        evidence.Confirmed,
                        evidence.Unconfirmed,
                        evidence.Ats ?? "");
                }
            }
            catch { /* old or partial evidence */ }
            return new ApplicationAttemptDto(
                attempt.Id,
                attempt.ListingId,
                attempt.WorkspaceId,
                attempt.Mode,
                attempt.Status,
                attempt.CurrentUrl,
                attempt.PageTitle,
                attempt.Note,
                attempt.Error,
                fieldsFilled,
                byAttempt.GetValueOrDefault(attempt.Id, []).Select(MapQuestion).ToList(),
                info?.Title ?? "",
                info?.Company ?? "",
                attempt.CreatedAt,
                attempt.StartedAt,
                attempt.FinishedAt,
                attempt.UpdatedAt,
                evidenceDto);
        }).ToList();
    }

    private static ApplicationQuestionDto MapQuestion(ApplicationQuestion question)
    {
        var options = WorkspaceJson.ReadList<FieldOption>(question.OptionsJson)
            .Select(option => new FieldOptionDto(option.Value, option.Label))
            .ToList();
        return new ApplicationQuestionDto(
            question.Id,
            question.AttemptId,
            question.ListingId,
            question.Label,
            question.FieldType,
            options,
            question.Answer,
            question.Answered,
            question.CreatedAt,
            question.AnsweredAt);
    }

    private sealed record RunState(
        ApplicationAttempt Attempt,
        Listing Listing,
        Workspace Workspace,
        CandidateProfile Candidate,
        List<CandidateAnswer> Answers,
        string CoverLetter);
}
