using AgentJob.Api.Data;
using AgentJob.Api.Features.Dtos;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Listings;
using AgentJob.Api.Features.Workspaces;
using AgentJob.Api.Features.Scoring;

namespace AgentJob.Tests;

public class HardRuleTests
{
    private static readonly DateOnly Today = new(2026, 12, 22);
    private readonly ScoreEngine _engine = new();

    private static SearchProfile Profile(string hardRules = "") => new SearchProfile
    {
        Roles = ["C# Developer"],
        Skills = ["C#", ".NET"],
        Locations = ["Germany"],
        HardRules = hardRules,
        MinScore = 70,
    }.Normalized();

    private static ListingText Listing(
        string location = "Berlin, Germany",
        string description = "C# and .NET role. Salary 80000 EUR. Hybrid work.",
        bool isRemote = false) =>
        new("C# Developer", "ACME", location, description, isRemote, "fulltime", "Senior", Today, null, null, "EUR");

    [Fact]
    public void Parse_defaults_to_hold_and_canonicalizes_prefixes()
    {
        var parsed = HardRuleParser.Parse("Reject if not stated: Germany or remote [germany, remote]\n- Needs degree");

        Assert.Equal(2, parsed.Count);
        Assert.Equal("reject", parsed[0].IfNotStated);
        Assert.Equal("Germany or remote [germany, remote]", parsed[0].Rule);
        Assert.Equal("hold", parsed[1].IfNotStated);
        Assert.Equal("Needs degree", parsed[1].Rule);
        Assert.Equal(
            "Reject if not stated: Germany or remote [germany, remote]\nHold if not stated: Needs degree",
            HardRuleParser.Format(parsed));
    }

    [Fact]
    public void Normalize_strict_rejects_too_many_or_too_long_rules()
    {
        var many = string.Join('\n', Enumerable.Range(0, 13).Select(index => $"Rule {index}")) ;
        var longRule = new string('x', HardRuleParser.MaxRuleLength + 1);

        Assert.Throws<ValidationProblemException>(() => HardRuleParser.NormalizeStrict(many));
        Assert.Throws<ValidationProblemException>(() => HardRuleParser.NormalizeStrict(longRule));
        Assert.Equal(
            "Hold if not stated: Needs degree",
            HardRuleParser.NormalizeStrict("- Needs degree"));
    }

    [Fact]
    public void Keywords_include_brackets_quotes_numbers_and_proper_nouns()
    {
        var parsed = HardRuleParser.Parse(
            "Accept if not stated: Role is Berlin based or \"full time\", pays 70000 EUR [germany]");

        var keywords = parsed.Single().Keywords;
        Assert.Contains("germany", keywords);
        Assert.Contains("full time", keywords);
        Assert.Contains("70000", keywords);
        Assert.Contains("Berlin", keywords);
    }

    [Fact]
    public void Reject_rule_that_is_not_mentioned_is_mismatch()
    {
        var profile = Profile("Reject if not stated: Role is in Austria or Switzerland [austria, switzerland]");
        var result = _engine.Score(Listing(), profile, Today);

        Assert.Equal("mismatch", result.Eligibility);
        Assert.NotNull(result.EligibilityReason);
        Assert.Contains("Not stated", result.EligibilityReason);
        var rule = Assert.Single(result.RuleResults!);
        Assert.Equal("unknown", rule.Result);
        Assert.Equal("reject", rule.IfNotStated);
    }

    [Fact]
    public void Reject_rule_that_matches_keyword_is_verified()
    {
        var profile = Profile("Reject if not stated: Role is in Germany or remote [germany, remote]");
        var result = _engine.Score(Listing(), profile, Today);

        Assert.Equal("verified", result.Eligibility);
        Assert.Null(result.EligibilityReason);
        Assert.Equal("pass", Assert.Single(result.RuleResults!).Result);
    }

    [Fact]
    public void Hold_rule_that_is_not_mentioned_is_unverified()
    {
        var profile = Profile("Hold if not stated: Role offers visa sponsorship [visa, sponsorship]");
        var result = _engine.Score(Listing(), profile, Today);

        Assert.Equal("unverified", result.Eligibility);
        Assert.Contains("Not stated", result.EligibilityReason);
    }

    [Fact]
    public void Accept_rule_that_is_not_mentioned_stays_verified()
    {
        var profile = Profile("Accept if not stated: Role requires a driver license [driver license]");
        var result = _engine.Score(Listing(), profile, Today);

        Assert.Equal("verified", result.Eligibility);
        Assert.Null(result.EligibilityReason);
    }

    [Fact]
    public void No_rules_leaves_eligibility_empty()
    {
        var result = _engine.Score(Listing(), Profile(), Today);

        Assert.Equal("", result.Eligibility);
        Assert.Empty(result.RuleResults!);
    }

    [Fact]
    public void StoreScore_persists_eligibility_and_rule_results()
    {
        var listing = new Listing();
        var profile = Profile("Reject if not stated: Role is in Germany [germany]");
        var result = _engine.Score(Listing(), profile, Today);

        ListingMapping.StoreScore(listing, result);

        Assert.Equal("verified", listing.Eligibility);
        Assert.Null(listing.EligibilityReason);
        Assert.Contains("\"result\":\"pass\"", listing.RuleResultsJson);
        Assert.NotEmpty(DtoMapper.MapRuleResults(listing.RuleResultsJson));
    }

    [Fact]
    public void Save_min_score_and_hard_rules_survive_profile_normalization()
    {
        var profile = new SearchProfile
        {
            HardRules = "reject if not stated: Germany [germany]",
            SaveMinScore = 150,
        }.Normalized();

        Assert.Equal("Reject if not stated: Germany [germany]", profile.HardRules);
        Assert.Equal(100, profile.SaveMinScore);

        Assert.Null((new SearchProfile { SaveMinScore = 0 }).Normalized().SaveMinScore);
        Assert.Null((new SearchProfile()).Normalized().SaveMinScore);
    }

    [Fact]
    public void Only_crawler_boards_are_allowed_and_indeed_and_linkedin_are_the_default()
    {
        string[] crawlerBoards = ["linkedin", "indeed", "xing", "bayt", "naukri", "bdjobs", "hellowork", "seek"];
        Assert.Equal(crawlerBoards.OrderBy(board => board), SourceOptions.BoardsAllowed.OrderBy(board => board));

        var defaults = new SourceOptions().Normalized();
        Assert.Equal(["linkedin", "indeed"], defaults.Boards);
        Assert.Equal(1000, defaults.ResultsPerTerm);
        Assert.Equal(2000, new SourceOptions { ResultsPerTerm = 5000 }.Normalized().ResultsPerTerm);
        // LinkedIn previews carry no logo or description: the default reads the maximum of pages.
        Assert.Equal(100, defaults.MaxDetailsPerRun);

        var options = new SourceOptions { Boards = ["linkedin", "XING", "stepstone", "workable", "himalayas", "indeed"] }.Normalized();
        Assert.Equal(["linkedin", "xing", "indeed"], options.Boards);

        var none = new SourceOptions { Boards = ["stepstone", "workable"] }.Normalized();
        Assert.Equal(["linkedin", "indeed"], none.Boards);
    }

    [Fact]
    public void Full_descriptions_are_always_read_and_cannot_be_turned_off()
    {
        Assert.True(new SourceOptions().Normalized().FetchDescriptions);
        Assert.True(new SourceOptions { FetchDescriptions = false }.Normalized().FetchDescriptions);
    }
}
