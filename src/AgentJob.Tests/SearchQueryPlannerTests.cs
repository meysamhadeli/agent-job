using AgentJob.Api.Features.Profiles;
using AgentJob.Api.Features.Scans;

namespace AgentJob.Tests;

public class SearchQueryPlannerTests
{
    [Fact]
    public void Keywords_are_split_from_comma_semicolon_and_slash_lists()
    {
        var keywords = SearchQueryPlanner.SplitKeywords(["C#/.NET", "AI engineering; Machine Learning", " C# "]);

        Assert.Equal(["C#", ".NET", "AI engineering", "Machine Learning"], keywords);
    }

    [Fact]
    public void German_keywords_expand_into_local_language_and_combined_queries()
    {
        var plan = SearchQueryPlanner.Build(
            goal: "",
            terms: ["C#", ".NET", "AI engineering"],
            roles: [],
            location: "Germany",
            country: "DE");

        Assert.Equal(["C#", ".NET", "AI engineering"], plan.Keywords);
        Assert.StartsWith("C#", plan.Queries[0]);
        Assert.Equal([".NET", "AI engineering"], plan.Queries.Skip(1).Take(2));
        Assert.Contains("C# .NET", plan.Queries);
        Assert.Contains("C# Entwickler", plan.Queries);
        Assert.Contains("KI Entwickler", plan.Queries);
        Assert.Contains("AI Engineer", plan.Queries);
        Assert.True(plan.Queries.Count <= SourceOptions.MaxTerms);
        Assert.Equal(plan.Queries.Count, plan.Queries.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void English_target_does_not_add_german_job_titles()
    {
        var plan = SearchQueryPlanner.Build(
            goal: "",
            terms: ["C#"],
            roles: [],
            location: "London",
            country: "GB");

        Assert.Contains("C# Developer", plan.Queries);
        Assert.DoesNotContain(plan.Queries, query => query.Contains("Entwickler", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Resume_skills_become_extra_queries_next_to_the_first_keyword()
    {
        var plan = SearchQueryPlanner.Build(
            goal: "",
            terms: ["C#"],
            roles: [],
            location: "Berlin, Germany",
            country: "DE",
            resumeText: "Erfahrung mit Docker und Kubernetes.");

        Assert.Contains("C# Docker", plan.Queries);
        Assert.Contains("C# Kubernetes", plan.Queries);
    }

    [Fact]
    public void Role_words_are_translated_for_the_target_language()
    {
        var plan = SearchQueryPlanner.Build(
            goal: "",
            terms: ["C# Entwickler"],
            roles: [],
            location: "Germany",
            country: "DE");

        Assert.Contains("C# Developer", plan.Queries);
    }

    [Fact]
    public void Compose_keeps_order_dedupes_and_caps_the_list()
    {
        var queries = SearchQueryPlanner.Compose(
            primary: ["C#", ".NET"],
            preferred: ["C#", "AI Engineer"],
            fallback: ["AI Engineer", "C# Entwickler", "Ki Entwickler"],
            max: 4);

        Assert.Equal(["C#", ".NET", "AI Engineer", "C# Entwickler"], queries);
    }

    [Fact]
    public void No_terms_roles_or_goal_produce_an_empty_plan()
    {
        var plan = SearchQueryPlanner.Build("", [], [], "Germany", "DE");

        Assert.Empty(plan.Keywords);
        Assert.Empty(plan.Queries);
    }

    [Fact]
    public void Goals_are_used_when_no_terms_or_roles_exist()
    {
        var plan = SearchQueryPlanner.Build("C# .NET Entwickler", [], [], "Germany", "DE");

        Assert.Equal(["C# .NET Entwickler"], plan.Keywords);
        Assert.Contains("C# .NET Entwickler", plan.Queries);
    }
}
