using AgentJob.Api.Features.Profiles;
using AgentJob.Api.Features.Scans;

namespace AgentJob.Tests;

public class SearchSkillsTests
{
    [Fact]
    public void Builtin_skills_cover_the_common_boards_and_the_generic_base()
    {
        var defaults = SearchSkills.Defaults();
        var names = defaults.Select(skill => skill.Name).ToList();

        Assert.Equal("generic", names[0]);
        Assert.Contains("linkedin", names);
        Assert.Contains("indeed", names);
        Assert.Contains("glassdoor", names);
        Assert.Contains("zip_recruiter", names);
        Assert.Contains("regional", names);
        Assert.DoesNotContain("stepstone", names);
        Assert.DoesNotContain("xing", names);
        Assert.All(defaults, skill => Assert.False(string.IsNullOrWhiteSpace(skill.Guidance)));
        var allowed = SourceOptions.BoardsAllowed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.All(defaults, skill => Assert.All(skill.Boards, board => Assert.Contains(board, allowed)));
    }

    [Fact]
    public void Skill_markdown_round_trips_through_the_parser()
    {
        var skill = new SearchSkill("glassdoor", "Glassdoor (via JobSpy)", ["glassdoor"], "Use German job titles.");

        var parsed = SearchSkills.ParseFile(SearchSkills.ToSkillMarkdown(skill));

        Assert.NotNull(parsed);
        Assert.Equal(skill.Name, parsed!.Name);
        Assert.Equal(skill.Label, parsed.Label);
        Assert.Equal(["glassdoor"], parsed.Boards);
        Assert.Equal(skill.Guidance, parsed.Guidance);
    }

    [Fact]
    public void Skill_without_boards_is_rejected_unless_it_is_the_generic_base()
    {
        var body = "---\nname: custom\nlabel: Custom\nboards: \n---\n\nGuidance text.";

        Assert.Null(SearchSkills.ParseFile(body));
        Assert.NotNull(SearchSkills.ParseFile(body.Replace("name: custom", "name: generic")));
    }

    [Fact]
    public void Skill_matches_only_its_own_boards()
    {
        var skill = new SearchSkill("glassdoor", "Glassdoor (via JobSpy)", ["glassdoor"], "US board.");

        Assert.True(skill.AppliesTo("glassdoor"));
        Assert.True(skill.AppliesTo("GLASSDOOR"));
        Assert.False(skill.AppliesTo("linkedin"));
        Assert.True(new SearchSkill("generic", "Generic", [], "Shared.").AppliesTo("anything"));
    }

    [Fact]
    public void Skills_load_from_disk_seed_defaults_and_append_lessons_once()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"autojob-search-skills-{Guid.NewGuid():N}");
        try
        {
            SearchSkills.Configure(folder);
            var files = Directory.GetFiles(Path.Combine(folder, "search-skills"), "*.md").Select(Path.GetFileName).ToList();
            Assert.Contains("generic.md", files);
            Assert.Contains("linkedin.md", files);
            Assert.DoesNotContain("stepstone.md", files);
            Assert.DoesNotContain("xing.md", files);

            var context = SearchSkills.Resolve(["linkedin"]);
            Assert.Contains("Generic job search", context);
            Assert.Contains("LinkedIn (via JobSpy)", context);
            Assert.DoesNotContain("StepStone", context);
            Assert.Equal(["generic", "linkedin"], SearchSkills.ResolveNames(["linkedin"]));

            var first = SearchSkills.AppendGenericLessons(["German postings respond best to Softwareentwickler queries."]);
            var second = SearchSkills.AppendGenericLessons(["German postings respond best to Softwareentwickler queries."]);
            Assert.Equal(1, first);
            Assert.Equal(0, second);
            Assert.Contains("Softwareentwickler queries", SearchSkills.Resolve(["linkedin"]));

            // The markdown file on disk is what the next process reads.
            var onDisk = File.ReadAllText(Path.Combine(folder, "search-skills", "generic.md"));
            Assert.Contains("## Learned lessons", onDisk);
            Assert.Contains("- German postings respond best to Softwareentwickler queries.", onDisk);
        }
        finally
        {
            SearchSkills.Configure(null);
            try { Directory.Delete(folder, recursive: true); } catch { /* best effort */ }
        }
    }
}
