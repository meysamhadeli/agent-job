namespace AgentJob.Api.Data;

public sealed class Workspace
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "";
    public string Goal { get; set; } = "";
    public string ProfileJson { get; set; } = "{}";
    public string SourceOptionsJson { get; set; } = "{}";
    public string CvText { get; set; } = "";
    public string? CvFileName { get; set; }
    public string? CvFilePath { get; set; }
    public int IntervalMinutes { get; set; } = 720;
    public bool ScheduleEnabled { get; set; }
    public DateTimeOffset? NextScanAt { get; set; }
    public DateTimeOffset? LastScanAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public List<Listing> Listings { get; set; } = [];
    public List<ScanRun> Runs { get; set; } = [];
}

public sealed class ScanRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Workspace? Workspace { get; set; }

    /// <summary>manual or schedule.</summary>
    public string Trigger { get; set; } = "manual";

    /// <summary>running, completed, partial or failed.</summary>
    public string Status { get; set; } = "running";
    public string Stage { get; set; } = "starting";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public int FoundCount { get; set; }
    public int NewCount { get; set; }
    public int StrongMatchCount { get; set; }
    public int RequestsCount { get; set; }
    public string TermsJson { get; set; } = "[]";
    public string IssuesJson { get; set; } = "[]";
    public string? Error { get; set; }
}

public sealed class Listing
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Workspace? Workspace { get; set; }

    public string Source { get; set; } = "linkedin";
    public string ExternalId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Company { get; set; } = "";
    public string Location { get; set; } = "";
    public string JobUrl { get; set; } = "";
    public string? DirectUrl { get; set; }
    public DateOnly? PostedDate { get; set; }
    public bool IsRemote { get; set; }
    public string? JobType { get; set; }
    public string? JobLevel { get; set; }
    public string? WorkFromHomeType { get; set; }
    public decimal? SalaryMin { get; set; }
    public decimal? SalaryMax { get; set; }
    public string? SalaryCurrency { get; set; }
    public string? SalaryInterval { get; set; }
    public string? SalarySource { get; set; }
    public string Description { get; set; } = "";
    public string? Emails { get; set; }
    public string? Skills { get; set; }
    public string? CompanyUrl { get; set; }
    public string? CompanyIndustry { get; set; }
    public string? CompanyLogo { get; set; }
    public string RawJson { get; set; } = "{}";

    public int Score { get; set; }
    public string ScoreJson { get; set; } = "[]";
    public bool Excluded { get; set; }
    public string? ExcludedBy { get; set; }

    /// <summary>verified, unverified, mismatch, or empty when no elimination rules are set.</summary>
    public string Eligibility { get; set; } = "";
    public string? EligibilityReason { get; set; }
    public string RuleResultsJson { get; set; } = "[]";

    /// <summary>active, expired, uncertain, or empty when the posting has not been checked.</summary>
    public string Liveness { get; set; } = "";
    public string? LivenessReason { get; set; }
    public DateTimeOffset? LivenessCheckedAt { get; set; }

    /// <summary>Serialized lightweight AI assessment of fit and red flags.</summary>
    public string AiEvaluationJson { get; set; } = "{}";
    public DateTimeOffset? AiEvaluatedAt { get; set; }

    /// <summary>new, shortlisted, applied, interview, rejected or dismissed.</summary>
    public string Status { get; set; } = "new";
    public bool Starred { get; set; }
    public string Notes { get; set; } = "";
    public string CoverLetter { get; set; } = "";
    public DateTimeOffset? CoverLetterUpdatedAt { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public Guid? FirstRunId { get; set; }
}

/// <summary>Global user preferences, stored as key/value pairs.</summary>
public sealed class AppSetting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>Candidate facts used to fill application forms and write messages.</summary>
public sealed class CandidateProfile
{
    public int Id { get; set; } = 1;
    public string FirstName { get; set; } = "";
    public string LastName { get; set; } = "";
    public string Email { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Address { get; set; } = "";
    public string City { get; set; } = "";
    public string PostalCode { get; set; } = "";
    public string Country { get; set; } = "";
    public string LinkedInUrl { get; set; } = "";
    public string Website { get; set; } = "";
    public string GitHubUrl { get; set; } = "";
    public string SalaryExpectation { get; set; } = "";
    public string NoticePeriod { get; set; } = "";
    public string WorkAuthorization { get; set; } = "";
    public string Availability { get; set; } = "";
    public string Languages { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Reusable answers to application questions, remembered across applications.</summary>
public sealed class CandidateAnswer
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Key { get; set; } = "";
    public string Question { get; set; } = "";
    public string Answer { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One attempt to prepare or submit an application for a listing.</summary>
public sealed class ApplicationAttempt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ListingId { get; set; }
    public Guid WorkspaceId { get; set; }

    /// <summary>auto; old rows may still say review because review mode was removed.</summary>
    public string Mode { get; set; } = "auto";

    /// <summary>queued, opening, needs_user, needs_input, submitting, submitted, failed or cancelled.</summary>
    public string Status { get; set; } = "queued";
    public string CurrentUrl { get; set; } = "";
    public string PageTitle { get; set; } = "";
    public string Note { get; set; } = "";
    public string Error { get; set; } = "";
    public string EvidenceJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>A form question the automation could not answer from saved candidate facts.</summary>
public sealed class ApplicationQuestion
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AttemptId { get; set; }
    public Guid ListingId { get; set; }
    public string FieldKey { get; set; } = "";
    public string Label { get; set; } = "";
    public string FieldType { get; set; } = "text";
    public string OptionsJson { get; set; } = "[]";
    public string Answer { get; set; } = "";
    public bool Answered { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? AnsweredAt { get; set; }
}

/// <summary>A queued run of application attempts for one workspace, one listing at a time.</summary>
public sealed class ApplicationBatch
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }

    /// <summary>auto (review mode was removed).</summary>
    public string Mode { get; set; } = "auto";

    /// <summary>selected, strong or all.</summary>
    public string Scope { get; set; } = "selected";

    /// <summary>queued, running, paused, completed, failed or cancelled.</summary>
    public string Status { get; set; } = "queued";
    public string Note { get; set; } = "";
    public string Error { get; set; } = "";
    public int TotalCount { get; set; }
    public Guid? CurrentListingId { get; set; }
    public Guid? CurrentAttemptId { get; set; }
    public string CurrentTitle { get; set; } = "";
    public string CurrentCompany { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>One listing waiting in an application batch.</summary>
public sealed class ApplicationBatchItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid BatchId { get; set; }
    public Guid ListingId { get; set; }
    public int Position { get; set; }

    /// <summary>queued, running, prepared, submitted, needs_user, failed, skipped or cancelled.</summary>
    public string Status { get; set; } = "queued";
    public Guid? AttemptId { get; set; }
    public string Title { get; set; } = "";
    public string Company { get; set; } = "";
    public string Error { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>A person to contact about a listing and the outreach note.</summary>
public sealed class Contact
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid ListingId { get; set; }
    public string Name { get; set; } = "";
    public string Role { get; set; } = "";
    public string ProfileUrl { get; set; } = "";
    public string Source { get; set; } = "posting";
    public string Note { get; set; } = "";

    /// <summary>found, drafted, approved, sent, skipped or failed.</summary>
    public string Status { get; set; } = "found";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SentAt { get; set; }
}

/// <summary>
/// Measured outcome of one JobSpy search term for a workspace: how often it ran and how many
/// listings it found, scored and produced as strong matches. The planner reuses proven terms
/// and skips terms that keep producing nothing good.
/// </summary>
public sealed class ScanTermStat
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public string Term { get; set; } = "";
    public string TermKey { get; set; } = "";
    public int Runs { get; set; }
    public int Found { get; set; }
    public int NewCount { get; set; }
    public int Strong { get; set; }
    public int Scored { get; set; }
    public int ScoreSum { get; set; }
    public int LastFound { get; set; }
    public int LastStrong { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
}

/// <summary>
/// Company logo learned from a board page so every listing of the same company (on any board)
/// can show the same picture without reading that company page again.
/// </summary>
public sealed class CompanyLogo
{
    /// <summary>Normalized company name used to match listings across boards.</summary>
    public string Key { get; set; } = "";
    public string Company { get; set; } = "";
    public string LogoUrl { get; set; } = "";
    public string Source { get; set; } = "";
    public DateTimeOffset CheckedAt { get; set; }
}
