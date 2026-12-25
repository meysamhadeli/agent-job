namespace AgentJob.Api.Features.Listings;

public static class ListingStatuses
{
    public const string New = "new";
    public const string Shortlisted = "shortlisted";
    public const string Applied = "applied";
    public const string Interview = "interview";
    public const string Rejected = "rejected";
    public const string Dismissed = "dismissed";

    public static readonly string[] All = [New, Shortlisted, Applied, Interview, Rejected, Dismissed];

    public static bool IsValid(string? status) =>
        !string.IsNullOrWhiteSpace(status) && All.Contains(status, StringComparer.OrdinalIgnoreCase);

    public static bool IsActive(string status) =>
        !string.Equals(status, Dismissed, StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(status, Rejected, StringComparison.OrdinalIgnoreCase);
}
