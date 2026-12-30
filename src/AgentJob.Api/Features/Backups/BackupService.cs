using AgentJob.Api.Data;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Listings;
using AgentJob.Api.Features.Profiles;
using Microsoft.EntityFrameworkCore;

namespace AgentJob.Api.Features.Backups;

public sealed record BackupFile(
    int Version,
    DateTimeOffset ExportedAt,
    List<BackupWorkspace> Workspaces,
    BackupCandidate? Candidate = null,
    List<BackupCandidateAnswer>? Answers = null);

public sealed record BackupCandidate(
    string FirstName,
    string LastName,
    string Email,
    string Phone,
    string Address,
    string City,
    string PostalCode,
    string Country,
    string LinkedInUrl,
    string Website,
    string SalaryExpectation,
    string NoticePeriod,
    string WorkAuthorization,
    string Availability,
    string Languages,
    string? GitHubUrl = null);

public sealed record BackupCandidateAnswer(string Key, string Question, string Answer);

public sealed record BackupWorkspace(
    string Title,
    string Goal,
    string ProfileJson,
    string SourceOptionsJson,
    string CvText,
    string? CvFileName,
    int IntervalMinutes,
    bool ScheduleEnabled,
    List<BackupListing> Listings,
    string ResumeText = "");

public sealed record BackupListing(
    string Source,
    string ExternalId,
    string Title,
    string Company,
    string Location,
    string JobUrl,
    string? DirectUrl,
    DateOnly? PostedDate,
    bool IsRemote,
    string? JobType,
    string? JobLevel,
    string? WorkFromHomeType,
    decimal? SalaryMin,
    decimal? SalaryMax,
    string? SalaryCurrency,
    string? SalaryInterval,
    string? SalarySource,
    string Description,
    string? Emails,
    string? Skills,
    string? CompanyUrl,
    string? CompanyIndustry,
    string? CompanyLogo,
    string RawJson,
    int Score,
    string ScoreJson,
    bool Excluded,
    string? ExcludedBy,
    string Status,
    bool Starred,
    string Notes,
    string CoverLetter,
    DateTimeOffset? CoverLetterUpdatedAt,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    string? Liveness = null,
    string? LivenessReason = null,
    DateTimeOffset? LivenessCheckedAt = null,
    string? AiEvaluationJson = null,
    DateTimeOffset? AiEvaluatedAt = null);

public sealed record RestoreResultDto(int Workspaces, int Listings, string Mode);

public sealed class BackupService(
    IDbContextFactory<AgentJobDb> dbFactory,
    TimeProvider time)
{
    public async Task<BackupFile> ExportAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var workspaces = await db.Workspaces.AsNoTracking().OrderBy(w => w.CreatedAt).ToListAsync(cancellationToken);
        var listings = await db.Listings.AsNoTracking().OrderBy(l => l.FirstSeenAt).ToListAsync(cancellationToken);
        var candidateRow = await db.CandidateProfiles.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, cancellationToken);
        var answerRows = await db.CandidateAnswers.AsNoTracking().OrderBy(a => a.UpdatedAt).ToListAsync(cancellationToken);
        var byWorkspace = listings.GroupBy(l => l.WorkspaceId).ToDictionary(group => group.Key, group => group.ToList());

        var rows = workspaces.Select(workspace =>
        {
            var items = byWorkspace.GetValueOrDefault(workspace.Id, []);
            return new BackupWorkspace(
                workspace.Title,
                workspace.Goal,
                workspace.ProfileJson,
                workspace.SourceOptionsJson,
                workspace.CvText,
                workspace.CvFileName,
                workspace.IntervalMinutes,
                workspace.ScheduleEnabled,
                items.Select(ToBackupListing).ToList(),
                workspace.ResumeText);
        }).ToList();
        var candidate = candidateRow is null
            ? null
            : new BackupCandidate(
                candidateRow.FirstName, candidateRow.LastName, candidateRow.Email, candidateRow.Phone,
                candidateRow.Address, candidateRow.City, candidateRow.PostalCode, candidateRow.Country,
                candidateRow.LinkedInUrl, candidateRow.Website, candidateRow.SalaryExpectation,
                candidateRow.NoticePeriod, candidateRow.WorkAuthorization, candidateRow.Availability,
                candidateRow.Languages, candidateRow.GitHubUrl);
        var answers = answerRows.Select(a => new BackupCandidateAnswer(a.Key, a.Question, a.Answer)).ToList();
        return new BackupFile(2, time.GetUtcNow(), rows, candidate, answers);
    }

    public async Task<RestoreResultDto> RestoreAsync(
        BackupFile? backup,
        string mode,
        CancellationToken cancellationToken = default)
    {
        if (backup is null) throw new ValidationProblemException("Send the backup file as JSON.");
        if (backup.Version < 1 || backup.Version > 2)
            throw new ValidationProblemException($"Backup version {backup.Version} is not supported.");
        var normalizedMode = (mode ?? "merge").Trim().ToLowerInvariant();
        if (normalizedMode is not ("merge" or "replace"))
            throw new ValidationProblemException("Restore mode must be merge or replace.");

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();
        var restoredWorkspaces = 0;
        var restoredListings = 0;

        if (normalizedMode == "replace")
        {
            if (await db.ScanRuns.AnyAsync(r => r.Status == "running", cancellationToken))
                throw new ConflictException("Wait for the running scan to finish before restoring a backup.");
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await db.Database.ExecuteSqlRawAsync("DELETE FROM \"ApplicationQuestions\";", cancellationToken);
            await db.Database.ExecuteSqlRawAsync("DELETE FROM \"ApplicationAttempts\";", cancellationToken);
            await db.Database.ExecuteSqlRawAsync("DELETE FROM \"Contacts\";", cancellationToken);
            await db.Database.ExecuteSqlRawAsync("DELETE FROM \"Listings\";", cancellationToken);
            await db.Database.ExecuteSqlRawAsync("DELETE FROM \"ScanRuns\";", cancellationToken);
            await db.Database.ExecuteSqlRawAsync("DELETE FROM \"Workspaces\";", cancellationToken);
            await db.Database.ExecuteSqlRawAsync("DELETE FROM \"CandidateAnswers\";", cancellationToken);
            await db.Database.ExecuteSqlRawAsync("DELETE FROM \"CandidateProfiles\";", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        if (backup.Candidate is not null)
        {
            var candidate = await db.CandidateProfiles.FirstOrDefaultAsync(x => x.Id == 1, cancellationToken);
            if (candidate is null)
            {
                candidate = new CandidateProfile { Id = 1 };
                db.CandidateProfiles.Add(candidate);
            }
            candidate.FirstName = backup.Candidate.FirstName ?? "";
            candidate.LastName = backup.Candidate.LastName ?? "";
            candidate.Email = backup.Candidate.Email ?? "";
            candidate.Phone = backup.Candidate.Phone ?? "";
            candidate.Address = backup.Candidate.Address ?? "";
            candidate.City = backup.Candidate.City ?? "";
            candidate.PostalCode = backup.Candidate.PostalCode ?? "";
            candidate.Country = backup.Candidate.Country ?? "";
            candidate.LinkedInUrl = backup.Candidate.LinkedInUrl ?? "";
            candidate.Website = backup.Candidate.Website ?? "";
            candidate.GitHubUrl = backup.Candidate.GitHubUrl ?? "";
            candidate.SalaryExpectation = backup.Candidate.SalaryExpectation ?? "";
            candidate.NoticePeriod = backup.Candidate.NoticePeriod ?? "";
            candidate.WorkAuthorization = backup.Candidate.WorkAuthorization ?? "";
            candidate.Availability = backup.Candidate.Availability ?? "";
            candidate.Languages = backup.Candidate.Languages ?? "";
            candidate.UpdatedAt = now;
        }
        if (backup.Answers is not null)
        {
            var existingAnswers = await db.CandidateAnswers.ToListAsync(cancellationToken);
            var byKey = existingAnswers.ToDictionary(a => a.Key, StringComparer.OrdinalIgnoreCase);
            foreach (var incoming in backup.Answers)
            {
                var key = string.IsNullOrWhiteSpace(incoming.Key) ? incoming.Key : incoming.Key.Trim();
                if (string.IsNullOrWhiteSpace(key)) continue;
                if (byKey.TryGetValue(key, out var row))
                {
                    row.Question = incoming.Question ?? row.Question;
                    row.Answer = incoming.Answer ?? "";
                    row.UpdatedAt = now;
                }
                else
                {
                    var created = new CandidateAnswer
                    {
                        Id = Guid.NewGuid(),
                        Key = key,
                        Question = incoming.Question ?? key,
                        Answer = incoming.Answer ?? "",
                        UpdatedAt = now,
                    };
                    db.CandidateAnswers.Add(created);
                    byKey[key] = created;
                }
            }
        }

        var existingWorkspaces = await db.Workspaces.ToListAsync(cancellationToken);
        var byTitle = existingWorkspaces
            .GroupBy(w => w.Title.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var existingKeys = new HashSet<string>(
            await db.Listings.Select(l => l.WorkspaceId + "|" + l.Source + "|" + l.ExternalId).ToListAsync(cancellationToken),
            StringComparer.OrdinalIgnoreCase);

        foreach (var incoming in backup.Workspaces ?? [])
        {
            var title = (incoming.Title ?? "").Trim();
            if (title.Length == 0) title = "Restored workspace";
            if (title.Length > 200) title = title[..200];
            var goal = (incoming.Goal ?? "").Trim();
            if (goal.Length > 2000) goal = goal[..2000];

            Workspace? workspace;
            var isNewWorkspace = false;
            if (normalizedMode == "merge" && byTitle.TryGetValue(title, out var existing))
            {
                workspace = existing;
            }
            else
            {
                workspace = new Workspace
                {
                    Id = Guid.NewGuid(),
                    Title = title,
                    Goal = goal,
                    ProfileJson = WorkspaceJson.Write(WorkspaceJson.ReadProfile(incoming.ProfileJson)),
                    SourceOptionsJson = WorkspaceJson.Write(WorkspaceJson.ReadSourceOptions(incoming.SourceOptionsJson)),
                    CvText = incoming.CvText ?? "",
                    CvFileName = incoming.CvFileName,
                    ResumeText = WorkspaceResume.Clean(incoming.ResumeText),
                    IntervalMinutes = Math.Clamp(incoming.IntervalMinutes <= 0 ? 720 : incoming.IntervalMinutes, 1, 10080),
                    ScheduleEnabled = false,
                    CreatedAt = now,
                    UpdatedAt = now,
                    NextScanAt = null,
                };
                db.Workspaces.Add(workspace);
                byTitle[title] = workspace;
                isNewWorkspace = true;
                restoredWorkspaces++;
            }

            foreach (var item in incoming.Listings ?? [])
            {
                var source = string.IsNullOrWhiteSpace(item.Source) ? "linkedin" : item.Source.Trim().ToLowerInvariant();
                var externalId = (item.ExternalId ?? "").Trim();
                if (externalId.Length == 0) continue;
                var key = workspace.Id + "|" + source + "|" + externalId;
                if (!isNewWorkspace && existingKeys.Contains(key)) continue;
                if (!existingKeys.Add(key)) continue;

                var listing = FromBackupListing(item, workspace.Id, source, externalId, now);
                db.Listings.Add(listing);
                restoredListings++;
            }
            workspace.UpdatedAt = now;
        }

        await db.SaveChangesAsync(cancellationToken);
        return new RestoreResultDto(restoredWorkspaces, restoredListings, normalizedMode);
    }

    private static BackupListing ToBackupListing(Listing listing) => new(
        listing.Source, listing.ExternalId, listing.Title, listing.Company, listing.Location, listing.JobUrl,
        listing.DirectUrl, listing.PostedDate, listing.IsRemote, listing.JobType, listing.JobLevel,
        listing.WorkFromHomeType, listing.SalaryMin, listing.SalaryMax, listing.SalaryCurrency,
        listing.SalaryInterval, listing.SalarySource, listing.Description, listing.Emails, listing.Skills,
        listing.CompanyUrl, listing.CompanyIndustry, listing.CompanyLogo, listing.RawJson, listing.Score,
        listing.ScoreJson, listing.Excluded, listing.ExcludedBy, listing.Status, listing.Starred, listing.Notes,
        listing.CoverLetter, listing.CoverLetterUpdatedAt, listing.FirstSeenAt, listing.LastSeenAt,
        listing.Liveness, listing.LivenessReason, listing.LivenessCheckedAt,
        listing.AiEvaluationJson, listing.AiEvaluatedAt);

    private static Listing FromBackupListing(
        BackupListing item,
        Guid workspaceId,
        string source,
        string externalId,
        DateTimeOffset now)
    {
        var status = ListingStatuses.IsValid(item.Status) ? item.Status.Trim().ToLowerInvariant() : ListingStatuses.New;
        return new Listing
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            Source = source,
            ExternalId = externalId.Length > 400 ? externalId[..400] : externalId,
            Title = item.Title ?? "",
            Company = item.Company ?? "",
            Location = item.Location ?? "",
            JobUrl = item.JobUrl ?? "",
            DirectUrl = item.DirectUrl,
            PostedDate = item.PostedDate,
            IsRemote = item.IsRemote,
            JobType = item.JobType,
            JobLevel = item.JobLevel,
            WorkFromHomeType = item.WorkFromHomeType,
            SalaryMin = item.SalaryMin,
            SalaryMax = item.SalaryMax,
            SalaryCurrency = item.SalaryCurrency,
            SalaryInterval = item.SalaryInterval,
            SalarySource = item.SalarySource,
            Description = item.Description ?? "",
            Emails = item.Emails,
            Skills = item.Skills,
            CompanyUrl = item.CompanyUrl,
            CompanyIndustry = item.CompanyIndustry,
            CompanyLogo = item.CompanyLogo,
            RawJson = string.IsNullOrWhiteSpace(item.RawJson) ? "{}" : item.RawJson,
            Score = item.Score,
            ScoreJson = string.IsNullOrWhiteSpace(item.ScoreJson) ? "[]" : item.ScoreJson,
            Excluded = item.Excluded,
            ExcludedBy = item.ExcludedBy,
            Status = status,
            Starred = item.Starred,
            Notes = item.Notes ?? "",
            CoverLetter = item.CoverLetter ?? "",
            CoverLetterUpdatedAt = item.CoverLetterUpdatedAt,
            FirstSeenAt = item.FirstSeenAt == default ? now : item.FirstSeenAt,
            LastSeenAt = item.LastSeenAt == default ? now : item.LastSeenAt,
            Liveness = item.Liveness is "active" or "expired" or "uncertain" ? item.Liveness : "",
            LivenessReason = item.LivenessReason,
            LivenessCheckedAt = item.LivenessCheckedAt,
            AiEvaluationJson = string.IsNullOrWhiteSpace(item.AiEvaluationJson) ? "{}" : item.AiEvaluationJson,
            AiEvaluatedAt = item.AiEvaluatedAt,
            FirstRunId = null,
        };
    }
}
