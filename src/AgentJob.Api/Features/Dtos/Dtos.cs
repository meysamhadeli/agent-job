using System.Text.Json;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Applications;
using AgentJob.Api.Features.Assistant;
using AgentJob.Api.Features.Workspaces;
using AgentJob.Api.Features.Scoring;

namespace AgentJob.Api.Features.Dtos;

public sealed record ScanIssueDto(
    string Severity,
    string? Board,
    string? Term,
    string Message,
    DateTimeOffset? RetryAt = null,
    int? RetrySeconds = null);

public sealed record ScoreLineDto(string Key, string Label, int Weight, double Ratio, string? Note);

public sealed record RuleResultDto(int Rule, string Text, string IfNotStated, string Result, string Evidence);

public sealed record AiEvaluationDto(
    string Verdict,
    int Score,
    string Summary,
    IReadOnlyList<string> RedFlags,
    IReadOnlyList<string> Gaps,
    IReadOnlyList<string> Questions,
    string Recommendation,
    DateTimeOffset? EvaluatedAt);

public sealed record ScanRunDto(
    Guid Id,
    Guid WorkspaceId,
    string Trigger,
    string Status,
    string Stage,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    int FoundCount,
    int NewCount,
    int StrongMatchCount,
    int DroppedCount,
    int MergedCount,
    int RequestsCount,
    IReadOnlyList<string> Terms,
    IReadOnlyList<ScanIssueDto> Issues,
    string? Error);

public sealed record ListingStatsDto(
    int Total,
    int StrongMatches,
    int New,
    int Shortlisted,
    int Applied,
    int Interview,
    int Rejected,
    int Dismissed);

public sealed record ListingCountsDto(
    int Total,
    int New,
    int Shortlisted,
    int Applied,
    int Interview,
    int Rejected,
    int Dismissed,
    int StrongMatches);

public sealed record ListingSummaryDto(
    Guid Id,
    Guid WorkspaceId,
    string Source,
    string Title,
    string Company,
    string Location,
    string? CompanyLogo,
    string JobUrl,
    string? DirectUrl,
    DateOnly? PostedDate,
    bool IsRemote,
    string? JobType,
    string? JobLevel,
    decimal? SalaryMin,
    decimal? SalaryMax,
    string? SalaryCurrency,
    string? SalaryInterval,
    int Score,
    bool Excluded,
    string? ExcludedBy,
    string Eligibility,
    string? EligibilityReason,
    string Liveness,
    string? LivenessReason,
    DateTimeOffset? LivenessCheckedAt,
    string Status,
    bool Starred,
    bool HasDescription,
    bool HasCoverLetter,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    string? WorkFromHomeType,
    string? PostedText,
    string? ApplicantsText,
    int? ApplicantsCount,
    string? ListingType,
    bool? EasyApply = null);

public sealed record ListingDetailDto(
    Guid Id,
    Guid WorkspaceId,
    string Source,
    string ExternalId,
    string Title,
    string Company,
    string Location,
    string? CompanyLogo,
    string JobUrl,
    string? DirectUrl,
    string Ats,
    DateOnly? PostedDate,
    bool IsRemote,
    string? JobType,
    string? JobLevel,
    string? WorkFromHomeType,
    decimal? SalaryMin,
    decimal? SalaryMax,
    string? SalaryCurrency,
    string? SalaryInterval,
    string Description,
    string? Emails,
    string? Skills,
    string? CompanyUrl,
    string? CompanyIndustry,
    string? JobFunction,
    string? ExperienceRange,
    string? CompanyRating,
    int? CompanyReviewsCount,
    string? CompanyNumEmployees,
    string? CompanyRevenue,
    string? CompanyAddresses,
    string? CompanyDescription,
    int Score,
    bool Excluded,
    string? ExcludedBy,
    string Eligibility,
    string? EligibilityReason,
    string Liveness,
    string? LivenessReason,
    DateTimeOffset? LivenessCheckedAt,
    IReadOnlyList<ScoreLineDto> ScoreLines,
    IReadOnlyList<RuleResultDto> RuleResults,
    AiEvaluationDto? AiEvaluation,
    string Status,
    bool Starred,
    string Notes,
    string CoverLetter,
    DateTimeOffset? CoverLetterUpdatedAt,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    Guid? FirstRunId,
    string? PostedText,
    string? ApplicantsText,
    int? ApplicantsCount,
    int? VacancyCount,
    string? ListingType,
    bool? EasyApply = null);

public sealed record ListingPageDto(IReadOnlyList<ListingSummaryDto> Items, int Total, ListingCountsDto Counts, ApplicationStateCountsDto ApplicationCounts);

public sealed record ApplicationStateCountsDto(
    int All,
    int ToApply,
    int Running,
    int NeedsYou,
    int Applied,
    int Failed,
    int Cancelled);

public sealed record WorkspaceSummaryDto(
    Guid Id,
    string Title,
    string Goal,
    int TotalListings,
    int StrongMatches,
    int NewListings,
    int Shortlisted,
    int Applied,
    int Interview,
    int Rejected,
    int Dismissed,
    int IntervalMinutes,
    bool ScheduleEnabled,
    DateTimeOffset? LastScanAt,
    DateTimeOffset? NextScanAt,
    bool Scanning,
    string? LastRunStatus,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record WorkspaceDetailDto(
    Guid Id,
    string Title,
    string Goal,
    SearchProfile Profile,
    SourceOptions SourceOptions,
    string? CvFileName,
    int CvTextLength,
    string CvText,
    int IntervalMinutes,
    bool ScheduleEnabled,
    DateTimeOffset? LastScanAt,
    DateTimeOffset? NextScanAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    ListingStatsDto Stats,
    ScanRunDto? ActiveRun,
    ScanRunDto? LastRun,
    string ResumeText = "",
    bool Polishing = false,
    int PolishRemaining = 0,
    int RemainingSearches = 0,
    bool PolishStopped = false);

public sealed record CreateWorkspaceRequest(
    string? Title,
    string? Goal,
    SearchProfile? Profile,
    SourceOptions? SourceOptions,
    int? IntervalMinutes,
    bool? ScheduleEnabled,
    string? ResumeText = null);

public sealed record UpdateWorkspaceRequest(
    string? Title,
    string? Goal,
    SearchProfile? Profile,
    SourceOptions? SourceOptions,
    int? IntervalMinutes,
    bool? ScheduleEnabled,
    string? ResumeText = null);

public sealed record UpdateListingRequest(string? Status, bool? Starred, string? Notes, string? CoverLetter);

public sealed record GenerateCoverLetterResponseDto(ListingDetailDto Listing, string Message);

public sealed record AiEvaluationResponseDto(ListingDetailDto Listing, string Message);

public sealed record CoverLetterFileDto(string FileName, byte[] Content);

public sealed record CvUploadDto(string FileName, int Characters, IReadOnlyList<string> SuggestedSkills, string Preview);

public sealed record AutofillMarkAppliedRequest(string? Url, string? Status = null);

public sealed record AutofillMarkAppliedResultDto(
    bool Found,
    Guid? ListingId,
    Guid? WorkspaceId,
    string? Title,
    string? Company,
    string? Status,
    string Message);

public sealed record RefreshLogosResponseDto(int Updated);

public sealed record StartScanResponseDto(ScanRunDto Run);

public sealed record ScanTaskDto(
    Guid Id,
    string Term,
    string Board,
    string Status,
    int NextOffset,
    int Attempts,
    string? LastError,
    DateTimeOffset? NextAttemptAt,
    DateTimeOffset UpdatedAt);

/// <summary>A failed search waiting in the queue, with the run that can resume it.</summary>
public sealed record SearchQueueItemDto(
    Guid Id,
    Guid RunId,
    string Term,
    string Board,
    int NextOffset,
    int Attempts,
    string? LastError,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Free-text "describe the job you want" input for previewing search terms. With Exclude set, the
/// description is read as "describe what you don't want" and returns exclusion keywords instead.
/// </summary>
public sealed record SuggestSearchTermsRequest(
    string? Description,
    string? Location = null,
    string? Country = null,
    bool Exclude = false,
    string? ResumeText = null);

public sealed record SuggestSearchTermsResponseDto(IReadOnlyList<string> Keywords, IReadOnlyList<string> Terms, bool AiUsed);

/// <summary>
/// Asks for a drafted free-text search brief based on the candidate's CV. <paramref name="Description"/>
/// is the text already in the box (refined instead of replaced), and <paramref name="WantDescription"/>
/// is the "job you want" text that gives the exclusion draft something to mirror. With
/// <paramref name="Exclude"/> set the "describe what you don't want" brief is written.
/// </summary>
public sealed record DraftDescriptionRequest(
    bool Exclude = false,
    string? Description = null,
    string? WantDescription = null,
    string? Location = null,
    string? Country = null,
    string? ResumeText = null,
    IReadOnlyList<string>? Terms = null,
    IReadOnlyList<string>? Boards = null,
    int? HoursOld = null,
    bool? RemoteOnly = null,
    string? JobType = null,
    IReadOnlyList<string>? ExcludeKeywords = null,
    string? ExcludeDescription = null,
    string? Seniority = null,
    IReadOnlyList<string>? WorkModes = null);

public sealed record DraftDescriptionResponseDto(string Description, bool AiUsed);

public sealed record ScanBoardRequest(string Board);

public sealed record RescoreResponseDto(int Total, int StrongMatches);

public static class DtoMapper
{
    public static ScanTaskDto MapTask(ScanTask task) => new(
        task.Id, task.Term, task.Board, task.Status, task.NextOffset, task.Attempts,
        task.LastError, task.NextAttemptAt, task.UpdatedAt);

    public static SearchQueueItemDto MapQueueItem(ScanTask task) => new(
        task.Id, task.RunId, task.Term, task.Board, task.NextOffset, task.Attempts, task.LastError, task.UpdatedAt);

    public static ScanRunDto MapRun(ScanRun run)
    {
        var terms = WorkspaceJson.ReadList<string>(run.TermsJson);
        var issues = WorkspaceJson.ReadList<ScanIssueDto>(run.IssuesJson);
        return new ScanRunDto(
            run.Id, run.WorkspaceId, run.Trigger, run.Status, run.Stage, run.StartedAt, run.FinishedAt,
            run.FoundCount, run.NewCount, run.StrongMatchCount, run.DroppedCount, run.MergedCount, run.RequestsCount, terms, issues, run.Error);
    }

    public static IReadOnlyList<ScoreLineDto> MapScoreLines(string scoreJson) =>
        WorkspaceJson.ReadList<ScoreLine>(scoreJson)
            // Every weighted line is shown, seniority included: the points in the box add up to
            // the ring, so no line can silently move the score.
            .Select(line => new ScoreLineDto(line.Key, line.Label, line.Weight, line.Ratio, line.Note))
            .ToList();

    public static ListingSummaryDto MapSummary(Listing listing) => new(
        listing.Id, listing.WorkspaceId, listing.Source, listing.Title, listing.Company, listing.Location,
        listing.CompanyLogo, listing.JobUrl, listing.DirectUrl, listing.PostedDate, listing.IsRemote, listing.JobType,
        listing.JobLevel, listing.SalaryMin, listing.SalaryMax, listing.SalaryCurrency, listing.SalaryInterval,
        listing.Score, listing.Excluded, listing.ExcludedBy, listing.Eligibility, listing.EligibilityReason,
        listing.Liveness, listing.LivenessReason, listing.LivenessCheckedAt,
        listing.Status, listing.Starred,
        !string.IsNullOrWhiteSpace(listing.Description), !string.IsNullOrWhiteSpace(listing.CoverLetter),
        listing.FirstSeenAt, listing.LastSeenAt,
        listing.WorkFromHomeType, listing.PostedText, listing.ApplicantsText, listing.ApplicantsCount, listing.ListingType, listing.EasyApply);

    public static IReadOnlyList<RuleResultDto> MapRuleResults(string ruleResultsJson) =>
        WorkspaceJson.ReadList<RuleResult>(ruleResultsJson)
            .Select(rule => new RuleResultDto(rule.Rule, rule.Text, rule.IfNotStated, rule.Result, rule.Evidence))
            .ToList();

    public static ListingDetailDto MapDetail(Listing listing)
    {
        var raw = listing.RawJson;
        return new ListingDetailDto(
            listing.Id, listing.WorkspaceId, listing.Source, listing.ExternalId, listing.Title, listing.Company,
            listing.Location, listing.CompanyLogo, listing.JobUrl, listing.DirectUrl,
            AtsDetector.DetectForListing(listing.DirectUrl, listing.JobUrl), listing.PostedDate, listing.IsRemote,
            listing.JobType, listing.JobLevel, listing.WorkFromHomeType, listing.SalaryMin, listing.SalaryMax,
            listing.SalaryCurrency, listing.SalaryInterval, listing.Description, listing.Emails, listing.Skills,
            listing.CompanyUrl, listing.CompanyIndustry,
            listing.JobFunction ?? RawText(raw, "job_function"),
            listing.ExperienceRange ?? RawText(raw, "experience_range"),
            listing.CompanyRating is decimal rating
                ? rating.ToString(global::System.Globalization.CultureInfo.InvariantCulture)
                : RawText(raw, "company_rating"),
            listing.CompanyReviewsCount ?? RawInt(raw, "company_reviews_count"),
            listing.CompanyNumEmployees ?? RawText(raw, "company_num_employees"),
            listing.CompanyRevenue ?? RawText(raw, "company_revenue"),
            listing.CompanyAddresses ?? RawText(raw, "company_addresses"),
            listing.CompanyDescription ?? RawText(raw, "company_description"),
            listing.Score, listing.Excluded, listing.ExcludedBy,
            listing.Eligibility, listing.EligibilityReason, listing.Liveness, listing.LivenessReason,
            listing.LivenessCheckedAt, MapScoreLines(listing.ScoreJson),
            MapRuleResults(listing.RuleResultsJson), MapAiEvaluation(listing), listing.Status, listing.Starred,
            listing.Notes, listing.CoverLetter,
            listing.CoverLetterUpdatedAt, listing.FirstSeenAt, listing.LastSeenAt, listing.FirstRunId,
            listing.PostedText, listing.ApplicantsText, listing.ApplicantsCount, listing.VacancyCount, listing.ListingType, listing.EasyApply);
    }

    /// <summary>Reads a scalar value from the stored raw JSON, tolerating missing or odd types.</summary>
    private static string? RawText(string? rawJson, string name)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(rawJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!document.RootElement.TryGetProperty(name, out var value)) return null;
            var text = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null,
            };
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int? RawInt(string? rawJson, string name)
    {
        var text = RawText(rawJson, name);
        if (text is null) return null;
        if (int.TryParse(text, out var direct)) return direct;
        return double.TryParse(text, global::System.Globalization.NumberStyles.Float, global::System.Globalization.CultureInfo.InvariantCulture, out var number)
            ? (int)Math.Round(number)
            : null;
    }

    public static AiEvaluationDto? MapAiEvaluation(Listing listing)
    {
        if (string.IsNullOrWhiteSpace(listing.AiEvaluationJson) || listing.AiEvaluationJson.Trim() == "{}")
            return null;
        try
        {
            var evaluation = JsonSerializer.Deserialize<ListingAiEvaluation>(listing.AiEvaluationJson, WorkspaceJson.Options);
            if (evaluation is null || string.IsNullOrWhiteSpace(evaluation.Verdict)) return null;
            return new AiEvaluationDto(
                evaluation.Verdict,
                evaluation.Score,
                evaluation.Summary,
                evaluation.RedFlags ?? [],
                evaluation.Gaps ?? [],
                evaluation.Questions ?? [],
                evaluation.Recommendation,
                listing.AiEvaluatedAt);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static ScanIssueDto MapIssue(ScanIssue issue) =>
        new(issue.Severity, issue.Board, issue.Term, issue.Message, issue.RetryAt, issue.RetrySeconds);
}

public sealed record ScanIssue(
    string Severity,
    string? Board,
    string? Term,
    string Message,
    DateTimeOffset? RetryAt = null,
    int? RetrySeconds = null);
