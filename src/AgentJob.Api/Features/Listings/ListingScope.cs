using AgentJob.Api.Data;
using AgentJob.Api.Features.Workspaces;

namespace AgentJob.Api.Features.Listings;

/// <summary>
/// The listings a workspace currently tracks, taken from the workspace settings: only
/// boards that are enabled and only postings inside the "posted within" window. A listing
/// from a board that was turned off, or older than the window, drops out of the tracked
/// counts and the feed until the current settings find it again in a scan.
/// </summary>
public static class ListingScope
{
    public static IQueryable<Listing> ForWorkspace(this IQueryable<Listing> source, SourceOptions options, DateTimeOffset now)
    {
        var boards = Boards(options);
        if (boards is not null)
            source = source.Where(listing => boards.Contains(listing.Source.ToLower()));
        var cutoff = PostedCutoff(options, now);
        if (cutoff is not null)
            source = source.Where(listing => listing.PostedDate == null || listing.PostedDate >= cutoff);
        return source;
    }

    public static bool IsTracked(string? source, DateOnly? postedDate, SourceOptions options, DateTimeOffset now)
    {
        var boards = Boards(options);
        if (boards is not null && !boards.Contains((source ?? "").Trim().ToLowerInvariant())) return false;
        var cutoff = PostedCutoff(options, now);
        return cutoff is null || postedDate is null || postedDate >= cutoff;
    }

    private static List<string>? Boards(SourceOptions options)
    {
        var boards = options.Boards
            .Where(board => !string.IsNullOrWhiteSpace(board))
            .Select(board => board.Trim().ToLowerInvariant())
            .Distinct()
            .ToList();
        return boards.Count == 0 ? null : boards;
    }

    private static DateOnly? PostedCutoff(SourceOptions options, DateTimeOffset now) =>
        options.HoursOld is > 0
            ? DateOnly.FromDateTime(now.UtcDateTime.AddHours(-options.HoursOld.Value))
            : null;
}
