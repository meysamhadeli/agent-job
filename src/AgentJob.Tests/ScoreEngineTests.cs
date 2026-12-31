using AgentJob.Api.Features.Workspaces;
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
        string? currency = null,
        string company = "ACME") =>
        new(title, company, location, description, isRemote, "fulltime", jobLevel, posted ?? Today, min, max, currency);

    [Fact]
    public void Keyword_filter_keeps_a_posting_that_names_any_word_of_the_keyword()
    {
        // Keywords are alternatives (OR): "C# .NET" must keep an ad that only says C# and one that
        // only says .NET, while an ad that names neither stays out.
        string[] keywords = ["C# .NET"];
        static ListingText Ad(string title, string description) =>
            new(title, "ACME", "Berlin, Germany", description, false, "fulltime", null, Today, null, null);
        var onlyCSharp = Ad("Senior C# Developer", "Backend services in C#.");
        var onlyDotnet = Ad("Senior .NET Entwickler", "Web APIs with .NET 9.");
        var unrelated = Ad("Sales Manager", "You sell our products.");

        Assert.True(ScoreEngine.MatchesTitleOrDescription(onlyCSharp, keywords));
        Assert.True(ScoreEngine.MatchesTitleOrDescription(onlyDotnet, keywords));
        Assert.False(ScoreEngine.MatchesTitleOrDescription(unrelated, keywords));
    }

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
        Assert.Contains("asks for none of the skills", skills.Note);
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
    public void Job_skills_line_measures_the_asks_of_the_posting_and_names_the_missing_ones()
    {
        // The number is coverage of what the ad asks for: a skill the candidate lists that the ad
        // never mentions must not hold the line back, and one it asks for that the candidate does
        // not list must never read as full marks.
        var profile = Profile().Normalized();
        var covered = _engine.Score(Listing(description: "We build APIs with C#."), profile, Today);
        var lacking = _engine.Score(Listing(description: "You bring C# and Kubernetes and Terraform."), profile, Today);

        Assert.Equal(1.0, covered.Lines.Single(line => line.Key == "skills").Ratio);
        Assert.Contains("you have all of them", covered.Lines.Single(line => line.Key == "skills").Note);

        var skills = lacking.Lines.Single(line => line.Key == "skills");
        Assert.True(skills.Ratio < 1.0, $"ratio was {skills.Ratio}");
        Assert.Contains("missing", skills.Note);
        Assert.Contains("Kubernetes", skills.Note);
        Assert.True(lacking.Total < covered.Total, $"{lacking.Total} vs {covered.Total}");
    }

    [Fact]
    public void Search_keyword_line_counts_found_keywords_regardless_of_where_they_appear()
    {
        // "2 of 2 search keywords found" must read 20 / 20 on the bar; where a keyword appeared is
        // still spelled out in the note.
        var profile = Profile().Normalized();
        var context = new ScoreContext(Keywords: ["C#", ".NET"]);
        var inTitle = _engine.Score(Listing(title: "C# .NET Developer"), profile, Today, context);
        var inDescription = _engine.Score(Listing(title: "Backend Developer", description: "C# und .NET"), profile, Today, context);

        Assert.Equal(1.0, inTitle.Lines.Single(line => line.Key == "keywords").Ratio);
        var split = inDescription.Lines.Single(line => line.Key == "keywords");
        Assert.Equal(1.0, split.Ratio);
        Assert.Contains("2 in the description", split.Note);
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
    public void Excluded_description_keywords_drop_listing_to_zero()
    {
        var profile = (Profile() with { ExcludeDescription = "No PHP or Salesforce, avoid consulting agencies" }).Normalized();

        var php = _engine.Score(Listing(description: "C# role with some PHP maintenance"), profile, Today);
        var agency = _engine.Score(Listing(description: "C# developer at a consulting agency"), profile, Today);
        var clean = _engine.Score(Listing(description: "C# developer building .NET services"), profile, Today);

        Assert.True(php.Excluded);
        Assert.True(agency.Excluded);
        Assert.False(clean.Excluded);
    }

    [Fact]
    public void Seniority_exclusions_only_drop_listings_whose_title_or_level_says_so()
    {
        var profile = (Profile() with { ExcludeDescription = "No junior or internship roles" }).Normalized();

        var seniorMentoring = _engine.Score(
            Listing(title: "Senior MES Engineer", description: "You mentor junior engineers."), profile, Today);
        var juniorTitle = _engine.Score(Listing(title: "Junior MES Engineer", description: "C#, .NET and SQL."), profile, Today);
        var juniorLevel = _engine.Score(Listing(title: "MES Engineer", jobLevel: "Junior", description: "C#, .NET and SQL."), profile, Today);

        Assert.False(seniorMentoring.Excluded);
        Assert.True(juniorTitle.Excluded);
        Assert.Equal("junior", juniorTitle.ExcludedBy);
        Assert.True(juniorLevel.Excluded);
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
    public void Keyword_line_reports_where_a_found_keyword_appeared()
    {
        // A found keyword counts as found wherever it shows up, so "1 of 1 found" is 20 / 20 both
        // ways; the note still says whether it sat in the title or only in the posting text.
        var profile = Profile().Normalized();
        var context = new ScoreContext(Keywords: ["Docker"]);
        var inTitle = _engine.Score(Listing(title: "Docker Developer"), profile, Today, context);
        var inDescription = _engine.Score(Listing(title: "C# .NET Developer", description: "We build with C#, .NET and Docker."), profile, Today, context);

        Assert.Equal(1.0, inTitle.Lines.Single(line => line.Key == "keywords").Ratio);
        Assert.Equal(1.0, inDescription.Lines.Single(line => line.Key == "keywords").Ratio);
        Assert.Contains("1 in the title", inTitle.Lines.Single(line => line.Key == "keywords").Note);
        Assert.Contains("1 in the description", inDescription.Lines.Single(line => line.Key == "keywords").Note);
    }

    [Fact]
    public void Company_and_location_do_not_count_as_title_or_description_matches()
    {
        var profile = Profile().Normalized();
        var context = new ScoreContext(Keywords: ["Berlin", "Contoso"]);
        var listing = Listing(title: "C# .NET Developer", location: "Berlin, Germany", company: "Contoso");

        var result = _engine.Score(listing, profile, Today, context);

        var keywords = result.Lines.Single(line => line.Key == "keywords");
        Assert.Equal(0, keywords.Ratio);
        Assert.Contains("title or description", keywords.Note);
    }

    [Fact]
    public void Unread_posting_text_is_noted_when_keywords_do_not_match()
    {
        var profile = Profile().Normalized();
        var context = new ScoreContext(Keywords: ["Docker"]);
        var listing = Listing(title: "C# .NET Developer", description: null);

        var result = _engine.Score(listing, profile, Today, context);

        Assert.Contains("not been read yet", result.Lines.Single(line => line.Key == "keywords").Note);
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
        Assert.Contains("from the resume text", skills.Note);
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
