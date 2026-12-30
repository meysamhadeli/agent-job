using AgentJob.Api.Features.Workspaces;
using AgentJob.Api.Features.Scans;

namespace AgentJob.Tests;

public class SearchBriefDraftTests
{
    private static SearchProfile Profile(string seniority = "senior") => new SearchProfile
    {
        Roles = ["C# Developer", ".NET Developer"],
        Skills = ["C#", ".NET", "SQL"],
        Locations = ["Germany"],
        Country = "DE",
        WorkModes = ["remote", "hybrid"],
        Seniority = seniority,
        MinSalary = 70000,
        Currency = "EUR",
    }.Normalized();

    private static SourceOptions Options() => new SourceOptions
    {
        Boards = ["linkedin"],
        Terms = ["C#"],
        Location = "Berlin, Germany",
    }.Normalized();

    [Fact]
    public void Want_brief_combines_roles_skills_modes_and_location()
    {
        var brief = SearchBriefDraft.Want(Profile(), Options(), "", "Berlin, Germany");

        Assert.StartsWith("Senior ", brief);
        Assert.Contains("C# Developer or .NET Developer", brief);
        Assert.Contains("C#", brief);
        Assert.Contains("remote or hybrid", brief);
        Assert.Contains("Berlin, Germany", brief);
        Assert.Contains("70000 EUR", brief);
        Assert.EndsWith(".", brief);
    }

    [Fact]
    public void Want_brief_uses_cv_skills_when_profile_skills_are_empty()
    {
        var profile = (Profile() with { Skills = [] }).Normalized();
        var brief = SearchBriefDraft.Want(profile, Options(), "Experience with C#, ASP.NET Core and Azure.", "Berlin, Germany");

        Assert.Contains("ASP.NET Core", brief);
    }

    [Fact]
    public void Exclude_brief_mirrors_seniority_and_unwanted_work_modes()
    {
        var brief = SearchBriefDraft.Exclude(Profile(), Options(), "", "Berlin, Germany");

        Assert.Contains("No roles outside C# Developer or .NET Developer", brief);
        Assert.Contains("no junior or internship roles", brief);
        Assert.Contains("no on-site only jobs", brief);
        Assert.DoesNotContain("fully remote", brief);
    }

    [Fact]
    public void Exclude_brief_flags_remote_when_it_is_not_accepted()
    {
        var profile = (Profile() with { WorkModes = ["onsite"] }).Normalized();
        var brief = SearchBriefDraft.Exclude(profile, Options(), "", "Berlin, Germany");

        Assert.Contains("no fully remote jobs", brief);
        Assert.DoesNotContain("on-site only", brief);
    }

    [Fact]
    public void Drafts_are_empty_without_any_profile_facts()
    {
        var empty = new SearchProfile().Normalized();
        var options = new SourceOptions().Normalized();

        Assert.Equal("", SearchBriefDraft.Want(empty, options, "", ""));
        Assert.Equal("", SearchBriefDraft.Exclude(empty, options, "", ""));
    }
}
