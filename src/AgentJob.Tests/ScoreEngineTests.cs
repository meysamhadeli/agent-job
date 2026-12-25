using AgentJob.Api.Features.Profiles;
using AgentJob.Api.Features.Scoring;

namespace AgentJob.Tests;

public class ScoreEngineTests
{
    private static readonly DateOnly Today = new(2026, 12, 22);
    private readonly ScoreEngine _engine = new();

    private static SearchProfile Profile() => new()
    {
        Roles = ["C# Developer", ".NET Developer"],
        Skills = ["C#", ".NET", "ASP.NET Core", "SQL"],
        Locations = ["Germany"],
        WorkModes = [],
        Seniority = "",
        MinSalary = null,
        Currency = "EUR",
        MinScore = 70,
    };

    private static ListingText Listing(
        string title = "C# .NET Developer",
        string? location = "Berlin, Germany",
        string? description = "We build with C#, .NET, ASP.NET Core and SQL.",
        DateOnly? posted = null,
        bool isRemote = false,
        string? jobLevel = null,
        decimal? min = null,
        decimal? max = null,
        string? currency = null) =>
        new(title, "ACME", location, description, isRemote, "fulltime", jobLevel, posted ?? Today, min, max, currency);

    [Fact]
    public void Perfect_listing_scores_high()
    {
        var result = _engine.Score(Listing(), Profile().Normalized(), Today);

        Assert.False(result.Excluded);
        Assert.True(result.Total >= 85, $"score was {result.Total}");
        var keys = result.Lines.Select(line => line.Key).ToList();
        Assert.Contains("role", keys);
        Assert.Contains("skills", keys);
        Assert.DoesNotContain("location", keys);
        Assert.DoesNotContain("freshness", keys);
    }

    [Fact]
    public void CSharp_and_Cplusplus_tokens_do_not_collide()
    {
        var cpp = Listing(title: "C++ Developer", description: "Modern C++ and systems work.");
        var result = _engine.Score(cpp, Profile().Normalized(), Today);

        var skills = result.Lines.Single(line => line.Key == "skills");
        Assert.Equal(0, skills.Ratio);
        Assert.Contains("None of the listed skills found", skills.Note);
    }

    [Fact]
    public void Dotnet_token_matches_even_without_leading_dot()
    {
        var listing = Listing(title: ".NET Developer", description: "C#, ASP.NET Core, SQL");
        var result = _engine.Score(listing, Profile().Normalized(), Today);

        var skills = result.Lines.Single(line => line.Key == "skills");
        Assert.Equal(1.0, skills.Ratio);
    }

    [Fact]
    public void Excluded_keyword_drops_listing_to_zero()
    {
        var profile = (Profile() with { ExcludeKeywords = ["PHP"] }).Normalized();
        var result = _engine.Score(Listing(description: "C# and PHP heritage"), profile, Today);

        Assert.True(result.Excluded);
        Assert.Equal("PHP", result.ExcludedBy);
        Assert.Equal(0, result.Total);
        Assert.Single(result.Lines);
        Assert.Equal("exclude", result.Lines[0].Key);
    }

    [Fact]
    public void Location_is_not_part_of_the_score_breakdown()
    {
        var profile = Profile().Normalized();
        var inside = _engine.Score(Listing(location: "Munich, Germany"), profile, Today);
        var outside = _engine.Score(Listing(location: "Paris, France"), profile, Today);

        Assert.Equal(inside.Total, outside.Total);
        Assert.DoesNotContain(inside.Lines, line => line.Key == "location");
        Assert.DoesNotContain(outside.Lines, line => line.Key == "location");
    }

    [Fact]
    public void Seniority_mismatch_lowers_score()
    {
        var profile = (Profile() with { Seniority = "senior" }).Normalized();
        var matching = _engine.Score(Listing(jobLevel: "Senior"), profile, Today);
        var junior = _engine.Score(Listing(jobLevel: "Junior"), profile, Today);

        Assert.True(matching.Total > junior.Total);
        Assert.Equal(1.0, matching.Lines.Single(line => line.Key == "seniority").Ratio);
    }

    [Fact]
    public void Salary_below_minimum_scores_zero_on_salary()
    {
        var profile = (Profile() with { MinSalary = 80000, Currency = "EUR" }).Normalized();
        var low = _engine.Score(Listing(max: 50000, currency: "EUR"), profile, Today);
        var high = _engine.Score(Listing(max: 90000, currency: "EUR"), profile, Today);

        Assert.Equal(0.0, low.Lines.Single(line => line.Key == "salary").Ratio);
        Assert.Equal(1.0, high.Lines.Single(line => line.Key == "salary").Ratio);
        Assert.True(high.Total > low.Total);
    }

    [Fact]
    public void Salary_currency_mismatch_is_noted()
    {
        var profile = (Profile() with { MinSalary = 80000, Currency = "EUR" }).Normalized();
        var result = _engine.Score(Listing(max: 100000, currency: "USD"), profile, Today);

        var salary = result.Lines.Single(line => line.Key == "salary");
        Assert.Equal(0.4, salary.Ratio);
        Assert.Contains("USD", salary.Note);
    }

    [Fact]
    public void Freshness_is_not_part_of_the_score_breakdown()
    {
        var profile = Profile().Normalized();
        var fresh = _engine.Score(Listing(posted: Today), profile, Today);
        var old = _engine.Score(Listing(posted: Today.AddDays(-90)), profile, Today);

        Assert.Equal(fresh.Total, old.Total);
        Assert.DoesNotContain(fresh.Lines, line => line.Key == "freshness");
        Assert.DoesNotContain(old.Lines, line => line.Key == "freshness");
    }

    [Fact]
    public void Empty_profile_does_not_divide_by_zero()
    {
        var result = _engine.Score(Listing(), new SearchProfile().Normalized(), Today);

        Assert.InRange(result.Total, 0, 100);
        Assert.Empty(result.Lines);
    }

    [Fact]
    public void Search_keywords_add_a_line_and_rank_matching_listings_higher()
    {
        var profile = Profile().Normalized();
        var context = new ScoreContext(Keywords: ["C#", ".NET", "AI engineering"]);
        var matching = Listing(title: "C# .NET AI Engineer", description: "AI engineering with C# and .NET.");
        var missing = Listing(title: "PHP Developer", description: "C# and .NET legacy work.");

        var matched = _engine.Score(matching, profile, Today, context);
        var missed = _engine.Score(missing, profile, Today, context);

        var keywords = matched.Lines.Single(line => line.Key == "keywords");
        Assert.Equal(1.0, keywords.Ratio);
        Assert.True(matched.Total > missed.Total, $"matched {matched.Total} vs missed {missed.Total}");
    }

    [Fact]
    public void Resume_skills_are_scored_when_the_profile_does_not_list_them()
    {
        var profile = (Profile() with { Skills = ["C#"] }).Normalized();
        var listing = Listing(title: "Platform Engineer", description: "Docker and Kubernetes.");
        var plain = _engine.Score(listing, profile, Today);
        var withCv = _engine.Score(listing, profile, Today, new ScoreContext(ResumeText: "Skills: Docker, Kubernetes"));

        Assert.Equal(0, plain.Lines.Single(line => line.Key == "skills").Ratio);
        var skills = withCv.Lines.Single(line => line.Key == "skills");
        Assert.True(skills.Ratio > 0);
        Assert.Contains("from the CV", skills.Note);
        Assert.True(withCv.Total > plain.Total, $"with CV {withCv.Total} vs plain {plain.Total}");
    }

    [Fact]
    public void Machine_learning_title_matches_the_ai_engineer_role()
    {
        var profile = (Profile() with { Roles = ["AI Engineer"], Skills = ["Python"] }).Normalized();
        var listing = Listing(title: "Machine Learning Engineer", description: "Künstliche Intelligenz und Python.");

        var result = _engine.Score(listing, profile, Today);

        Assert.Equal(1.0, result.Lines.Single(line => line.Key == "role").Ratio);
        Assert.Equal(1.0, result.Lines.Single(line => line.Key == "skills").Ratio);
    }

    [Fact]
    public void German_entwickler_title_matches_a_developer_role()
    {
        var listing = Listing(title: "Softwareentwickler C# (m/w/d)", description: "C#, .NET und SQL.");

        var result = _engine.Score(listing, Profile().Normalized(), Today);

        Assert.Equal(1.0, result.Lines.Single(line => line.Key == "role").Ratio);
        Assert.True(result.Total >= 80, $"score was {result.Total}");
    }
}
