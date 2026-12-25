using AgentJob.Api.Data;
using AgentJob.Api.Features.Scans;

namespace AgentJob.Tests;

public class SearchTermStatsTests
{
    private static readonly DateOnly Today = new(2026, 12, 22);
    private static DateTimeOffset Recent => new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private static ScanTermStat Stat(string term, int runs, int strong, int scored = 0, int scoreSum = 0, DateTimeOffset? lastRun = null) => new()
    {
        WorkspaceId = Guid.NewGuid(),
        Term = term,
        TermKey = SearchTermStats.Key(term),
        Runs = runs,
        Strong = strong,
        Scored = scored,
        ScoreSum = scoreSum,
        LastRunAt = lastRun ?? Recent,
    };

    [Fact]
    public void Top_terms_rank_by_strong_matches_then_average_score()
    {
        var stats = new[]
        {
            Stat("C#", runs: 3, strong: 2, scored: 4, scoreSum: 300),
            Stat("AI Engineer", runs: 2, strong: 4, scored: 4, scoreSum: 340),
            Stat("SQL Developer", runs: 2, strong: 2, scored: 4, scoreSum: 360),
            Stat("PHP", runs: 3, strong: 0),
        };

        var top = SearchTermStats.TopTerms(stats, Today);

        Assert.Equal(["AI Engineer", "SQL Developer", "C#"], top);
    }

    [Fact]
    public void Top_terms_caps_the_list_and_ignores_stale_or_empty_stats()
    {
        var stats = new[]
        {
            Stat("One", runs: 2, strong: 3),
            Stat("Two", runs: 2, strong: 2),
            Stat("Three", runs: 2, strong: 1, scored: 2, scoreSum: 160),
            Stat("Four", runs: 2, strong: 1, scored: 2, scoreSum: 140),
            Stat("Stale", runs: 5, strong: 9, lastRun: new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero)),
            Stat("Never ran", runs: 0, strong: 0),
        };

        var top = SearchTermStats.TopTerms(stats, Today);

        Assert.Equal(["One", "Two", "Three"], top);
    }

    [Fact]
    public void Avoided_terms_are_those_with_repeated_runs_and_no_strong_match()
    {
        var stale = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var stats = new[]
        {
            Stat("Softwareentwickler", runs: 3, strong: 0),
            Stat("C# Entwickler", runs: 2, strong: 0),
            Stat("AI Engineer", runs: 5, strong: 1),
            Stat("Old Term", runs: 9, strong: 0, lastRun: stale),
        };

        var avoided = SearchTermStats.AvoidTerms(stats, Today);

        Assert.Equal(["Softwareentwickler"], avoided.OrderBy(term => term).ToList());
    }

    [Fact]
    public void Apply_folds_the_outcome_into_the_existing_row()
    {
        var stat = Stat("C#", runs: 2, strong: 3, scored: 6, scoreSum: 420);
        var outcome = new ScanTermOutcome(Found: 5, New: 4, Strong: 2, Scored: 4, ScoreSum: 300);

        SearchTermStats.Apply(stat, "  C# ", outcome, Recent);

        Assert.Equal("C#", stat.Term);
        Assert.Equal("c#", stat.TermKey);
        Assert.Equal(3, stat.Runs);
        Assert.Equal(5, stat.Strong);
        Assert.Equal(10, stat.Scored);
        Assert.Equal(720, stat.ScoreSum);
        Assert.Equal(5, stat.LastFound);
        Assert.Equal(2, stat.LastStrong);
        Assert.Equal(Recent, stat.LastRunAt);
    }

    [Fact]
    public void Apply_creates_the_row_cleanly_when_totals_are_zero()
    {
        var stat = new ScanTermStat();
        var outcome = new ScanTermOutcome(Found: 0, New: 0, Strong: 0, Scored: 0, ScoreSum: 0);

        SearchTermStats.Apply(stat, "PHP", outcome, Recent);

        Assert.Equal("PHP", stat.Term);
        Assert.Equal("php", stat.TermKey);
        Assert.Equal(1, stat.Runs);
        Assert.Equal(0, stat.Strong);
    }

    [Fact]
    public void Keys_are_trimmed_and_case_insensitive()
    {
        Assert.Equal("c# entwickler", SearchTermStats.Key("  C# Entwickler "));
        Assert.Equal("", SearchTermStats.Key(null));
    }
}
