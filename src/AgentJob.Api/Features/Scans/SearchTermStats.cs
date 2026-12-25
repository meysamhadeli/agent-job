using AgentJob.Api.Data;

namespace AgentJob.Api.Features.Scans;

/// <summary>One scan's measured outcome for a single search term.</summary>
public sealed record ScanTermOutcome(int Found, int New, int Strong, int Scored, int ScoreSum);

/// <summary>
/// Pure logic behind the search term feedback loop: rank terms by measured strong matches,
/// skip terms that keep producing nothing good, and fold a scan outcome into a stat row.
/// </summary>
public static class SearchTermStats
{
    /// <summary>Runs a term needs without a single strong match before the planner skips it.</summary>
    public const int MinRunsToAvoid = 3;

    /// <summary>How many proven terms the planner puts ahead of guesses and expansions.</summary>
    public const int MaxProven = 3;

    /// <summary>Stats older than this are ignored so a changed market or CV starts fresh.</summary>
    public const int FreshDays = 60;

    public static string Key(string? term) => (term ?? "").Trim().ToLowerInvariant();

    /// <summary>Best performing terms recently: most strong matches first, then higher average score.</summary>
    public static List<string> TopTerms(IEnumerable<ScanTermStat> stats, DateOnly today, int max = MaxProven)
    {
        var cutoff = today.AddDays(-FreshDays);
        return stats
            .Where(stat => stat.Runs > 0 && stat.Strong > 0 && IsFresh(stat, cutoff))
            .OrderByDescending(stat => stat.Strong)
            .ThenByDescending(stat => stat.Scored > 0 ? (double)stat.ScoreSum / stat.Scored : 0)
            .ThenByDescending(stat => stat.Runs)
            .ThenBy(stat => stat.Term, StringComparer.OrdinalIgnoreCase)
            .Select(stat => stat.Term)
            .Take(Math.Max(0, max))
            .ToList();
    }

    /// <summary>Terms that ran at least <see cref="MinRunsToAvoid"/> times recently without one strong match.</summary>
    public static HashSet<string> AvoidTerms(IEnumerable<ScanTermStat> stats, DateOnly today)
    {
        var cutoff = today.AddDays(-FreshDays);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var stat in stats)
        {
            if (stat.Runs < MinRunsToAvoid || stat.Strong > 0) continue;
            if (!IsFresh(stat, cutoff)) continue;
            if (stat.Term.Trim().Length > 0) result.Add(stat.Term.Trim());
        }
        return result;
    }

    /// <summary>Folds one finished scan outcome for a term into an existing or fresh stat row.</summary>
    public static void Apply(ScanTermStat stat, string term, ScanTermOutcome outcome, DateTimeOffset at)
    {
        stat.Term = term.Trim();
        stat.TermKey = Key(term);
        stat.Runs++;
        stat.Found += outcome.Found;
        stat.NewCount += outcome.New;
        stat.Strong += outcome.Strong;
        stat.Scored += outcome.Scored;
        stat.ScoreSum += outcome.ScoreSum;
        stat.LastFound = outcome.Found;
        stat.LastStrong = outcome.Strong;
        stat.LastRunAt = at;
    }

    private static bool IsFresh(ScanTermStat stat, DateOnly cutoff) =>
        stat.LastRunAt is { } last && DateOnly.FromDateTime(last.UtcDateTime) >= cutoff;
}
