using AgentJob.Api.Data;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Cv;
using AgentJob.Api.Features.Listings;
using AgentJob.Api.Features.Scans;
using AgentJob.Api.Features.Scoring;
using AgentJob.Api.Features.Dtos;
using Microsoft.EntityFrameworkCore;

namespace AgentJob.Api.Features.Workspaces;

public sealed class WorkspaceService(
    IDbContextFactory<AgentJobDb> dbFactory,
    ScoreEngine scorer,
    TimeProvider time,
    ScanService scans,
    StoragePaths paths)
{
    public async Task<IReadOnlyList<WorkspaceSummaryDto>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var workspaces = await db.Workspaces.AsNoTracking().OrderByDescending(w => w.UpdatedAt).ToListAsync(cancellationToken);
        if (workspaces.Count == 0) return [];

        var ids = workspaces.Select(w => w.Id).ToList();
        var listings = await db.Listings.AsNoTracking()
            .Where(l => ids.Contains(l.WorkspaceId))
            .Select(l => new ListingStatRow(l.WorkspaceId, l.Status, l.Score, l.Excluded, l.Eligibility, l.Source, l.PostedDate))
            .ToListAsync(cancellationToken);
        var runs = await db.ScanRuns.AsNoTracking()
            .Where(r => ids.Contains(r.WorkspaceId))
            .OrderByDescending(r => r.StartedAt)
            .Select(r => new RunRow(r.WorkspaceId, r.Status))
            .ToListAsync(cancellationToken);
        var now = time.GetUtcNow();

        return workspaces.Select(workspace =>
        {
            var profile = WorkspaceJson.ReadProfile(workspace.ProfileJson);
            var options = WorkspaceJson.ReadSourceOptions(workspace.SourceOptionsJson);
            var rows = listings
                .Where(row => row.WorkspaceId == workspace.Id && ListingScope.IsTracked(row.Source, row.PostedDate, options, now))
                .ToList();
            var lastRunStatus = runs.FirstOrDefault(row => row.WorkspaceId == workspace.Id)?.Status;
            // A run row that says "running" while no scan task is alive is stale (the task ended
            // without saving its result); only a live scan counts as scanning.
            var scanning = scans.IsActive(workspace.Id);
            return new WorkspaceSummaryDto(
                workspace.Id, workspace.Title, workspace.Goal,
                rows.Count, StrongMatches(rows, profile.MinScore),
                rows.Count(row => row.Status == "new"),
                rows.Count(row => row.Status == "shortlisted"),
                rows.Count(row => row.Status == "applied"),
                rows.Count(row => row.Status == "interview"),
                rows.Count(row => row.Status == "rejected"),
                rows.Count(row => row.Status == "dismissed"),
                workspace.IntervalMinutes, workspace.ScheduleEnabled, workspace.LastScanAt, workspace.NextScanAt,
                scanning, lastRunStatus, workspace.CreatedAt, workspace.UpdatedAt);
        }).ToList();
    }

    public async Task<WorkspaceDetailDto> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, cancellationToken)
            ?? throw new NotFoundException("Workspace not found.");
        var profile = WorkspaceJson.ReadProfile(workspace.ProfileJson);
        var options = WorkspaceJson.ReadSourceOptions(workspace.SourceOptionsJson);
        var now = time.GetUtcNow();
        var rows = await db.Listings.AsNoTracking()
            .Where(l => l.WorkspaceId == id)
            .Select(l => new ListingStatRow(l.WorkspaceId, l.Status, l.Score, l.Excluded, l.Eligibility, l.Source, l.PostedDate))
            .ToListAsync(cancellationToken);
        rows = rows.Where(row => ListingScope.IsTracked(row.Source, row.PostedDate, options, now)).ToList();
        var runs = await db.ScanRuns.AsNoTracking()
            .Where(r => r.WorkspaceId == id)
            .OrderByDescending(r => r.StartedAt)
            .Take(12)
            .ToListAsync(cancellationToken);
        // The live task is the source of truth: a stale "running" row must not lock the scan button.
        var active = scans.IsActive(id) ? runs.FirstOrDefault(run => run.Status == "running") : null;
        var last = runs.FirstOrDefault(run => run.Status != "running") ?? runs.FirstOrDefault(run => !ReferenceEquals(run, active));
        // Searches of the last run that never finished (stopped, interrupted or failed). The desk offers
        // Resume remaining for them; a fresh rescan ignores them.
        var remainingSearches = active is null && last is not null
            ? await db.ScanTasks.CountAsync(t => t.RunId == last.Id && t.Status != "done", cancellationToken)
            : 0;
        return new WorkspaceDetailDto(
            workspace.Id, workspace.Title, workspace.Goal, profile, WorkspaceJson.ReadSourceOptions(workspace.SourceOptionsJson),
            workspace.CvFileName, workspace.CvText.Length, workspace.CvText, workspace.IntervalMinutes, workspace.ScheduleEnabled,
            workspace.LastScanAt, workspace.NextScanAt, workspace.CreatedAt, workspace.UpdatedAt,
            ToStats(rows, profile.MinScore),
            active is null ? null : DtoMapper.MapRun(active),
            last is null ? null : DtoMapper.MapRun(last),
            workspace.ResumeText,
            scans.IsPolishing(id),
            scans.PolishRemaining(id),
            remainingSearches,
            scans.IsPolishStopped(id));
    }

    public async Task<WorkspaceDetailDto> CreateAsync(CreateWorkspaceRequest request, CancellationToken cancellationToken = default)
    {
        var title = (request.Title ?? "").Trim();
        if (title.Length == 0) throw new ValidationProblemException("A workspace title is required.");
        if (title.Length > 200) title = title[..200];
        var goal = (request.Goal ?? "").Trim();
        if (goal.Length > 2000) goal = goal[..2000];
        var now = time.GetUtcNow();
        var interval = ClampInterval(request.IntervalMinutes ?? 720);
        var workspace = new Workspace
        {
            Id = Guid.NewGuid(),
            Title = title,
            Goal = goal,
            ProfileJson = WorkspaceJson.Write(NormalizeProfile(request.Profile)),
            SourceOptionsJson = WorkspaceJson.Write((request.SourceOptions ?? new SourceOptions()).Normalized()),
            ResumeText = WorkspaceResume.Clean(request.ResumeText),
            IntervalMinutes = interval,
            ScheduleEnabled = false,
            CreatedAt = now,
            UpdatedAt = now,
            NextScanAt = null,
        };
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        db.Workspaces.Add(workspace);
        await db.SaveChangesAsync(cancellationToken);
        return await GetAsync(workspace.Id, cancellationToken);
    }

    public async Task<WorkspaceDetailDto> UpdateAsync(Guid id, UpdateWorkspaceRequest request, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var workspace = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == id, cancellationToken)
            ?? throw new NotFoundException("Workspace not found.");
        var now = time.GetUtcNow();
        if (request.Title is not null)
        {
            var title = request.Title.Trim();
            if (title.Length == 0) throw new ValidationProblemException("A workspace title is required.");
            workspace.Title = title.Length > 200 ? title[..200] : title;
        }
        var searchChanged = false;
        if (request.Goal is not null)
        {
            var goal = request.Goal.Trim();
            var stored = goal.Length > 2000 ? goal[..2000] : goal;
            if (stored != workspace.Goal) searchChanged = true;
            workspace.Goal = stored;
        }
        if (request.ResumeText is not null)
        {
            // The text resume drives AI drafts, search planning and scoring, so a change re-ranks the feed.
            var resumeText = WorkspaceResume.Clean(request.ResumeText);
            if (resumeText != workspace.ResumeText) searchChanged = true;
            workspace.ResumeText = resumeText;
        }

        var profileChanged = false;
        if (request.Profile is not null)
        {
            var profileJson = WorkspaceJson.Write(NormalizeProfile(request.Profile));
            if (profileJson != workspace.ProfileJson) searchChanged = true;
            workspace.ProfileJson = profileJson;
            profileChanged = true;
        }
        if (request.SourceOptions is not null)
        {
            var optionsJson = WorkspaceJson.Write(request.SourceOptions.Normalized());
            if (optionsJson != workspace.SourceOptionsJson) searchChanged = true;
            workspace.SourceOptionsJson = optionsJson;
        }

        if (request.IntervalMinutes is not null)
        {
            workspace.IntervalMinutes = ClampInterval(request.IntervalMinutes.Value);
        }
        // Scans are manual only; never schedule another run.
        workspace.ScheduleEnabled = false;
        workspace.NextScanAt = null;
        if (searchChanged) await ClearTermStatsAsync(db, id, cancellationToken);
        workspace.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        // Keywords, description and the exclude boxes all shape the score, so saving them re-ranks the feed.
        if (profileChanged || searchChanged)
        {
            var today = DateOnly.FromDateTime(time.GetLocalNow().Date);
            await ListingMapping.RescoreAsync(db, workspace, scorer, today, time.GetUtcNow(), cancellationToken);
        }
        return await GetAsync(id, cancellationToken);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var workspace = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == id, cancellationToken)
            ?? throw new NotFoundException("Workspace not found.");
        if (scans.IsActive(id)) throw new ConflictException("Stop the running scan before deleting this workspace.");
        await ClearTermStatsAsync(db, id, cancellationToken);
        db.Workspaces.Remove(workspace);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<CvUploadDto> UploadCvAsync(
        Guid id,
        string fileName,
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var workspace = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == id, cancellationToken)
            ?? throw new NotFoundException("Workspace not found.");
        var safeName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "cv";
        if (safeName.Length > 200) safeName = safeName[^200..];
        string text;
        byte[] bytes;
        try
        {
            await using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken);
            bytes = buffer.ToArray();
            text = CvTextExtractor.Extract(new MemoryStream(bytes), safeName);
        }
        catch (CvFormatException error)
        {
            throw new ValidationProblemException(error.Message);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            throw new ValidationProblemException("The CV file could not be read.");
        }
        if (!string.Equals(workspace.CvText, text, StringComparison.Ordinal))
            await ClearTermStatsAsync(db, id, cancellationToken);
        workspace.CvText = text;
        workspace.CvFileName = safeName;
        try
        {
            var directory = paths.EnsureDirectory(Path.Combine(paths.CvDirectory, id.ToString()));
            var storedPath = Path.Combine(directory, safeName);
            await File.WriteAllBytesAsync(storedPath, bytes, cancellationToken);
            workspace.CvFilePath = storedPath;
        }
        catch (IOException error)
        {
            throw new ValidationProblemException("The CV file could not be saved: " + error.Message);
        }
        workspace.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        var suggestions = CvTextExtractor.SuggestSkills(text);
        var preview = text.Length <= 300 ? text : text[..300];
        return new CvUploadDto(safeName, text.Length, suggestions, preview);
    }

    public async Task<RescoreResponseDto> RescoreAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var workspace = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == id, cancellationToken)
            ?? throw new NotFoundException("Workspace not found.");
        var today = DateOnly.FromDateTime(time.GetLocalNow().Date);
        var (total, strong) = await ListingMapping.RescoreAsync(db, workspace, scorer, today, time.GetUtcNow(), cancellationToken);
        return new RescoreResponseDto(total, strong);
    }

    private static int ClampInterval(int value) => Math.Clamp(value, 1, 10080);

    /// <summary>
    /// Search term performance is measured against a specific profile, CV and keyword set;
    /// when any of those change the old stats no longer apply and are dropped.
    /// </summary>
    private static async Task ClearTermStatsAsync(AgentJobDb db, Guid workspaceId, CancellationToken cancellationToken)
    {
        var rows = await db.ScanTermStats.Where(stat => stat.WorkspaceId == workspaceId).ToListAsync(cancellationToken);
        if (rows.Count > 0) db.ScanTermStats.RemoveRange(rows);
    }

    private static SearchProfile NormalizeProfile(SearchProfile? profile)
    {
        var value = profile ?? new SearchProfile();
        HardRuleParser.NormalizeStrict(value.HardRules);
        return value.Normalized();
    }

    private static int StrongMatches(IEnumerable<ListingStatRow> rows, int minScore) =>
        rows.Count(row => !row.Excluded && row.Eligibility != "mismatch" && row.Score >= minScore &&
            row.Status != "dismissed" && row.Status != "rejected");

    private static ListingStatsDto ToStats(IEnumerable<ListingStatRow> rows, int minScore)
    {
        var list = rows.ToList();
        return new ListingStatsDto(
            list.Count,
            StrongMatches(list, minScore),
            list.Count(row => row.Status == "new"),
            list.Count(row => row.Status == "shortlisted"),
            list.Count(row => row.Status == "applied"),
            list.Count(row => row.Status == "interview"),
            list.Count(row => row.Status == "rejected"),
            list.Count(row => row.Status == "dismissed"));
    }

    private sealed record ListingStatRow(Guid WorkspaceId, string Status, int Score, bool Excluded, string Eligibility, string Source, DateOnly? PostedDate);

    private sealed record RunRow(Guid WorkspaceId, string Status);
}
