using AgentJob.Api.Features.Workspaces;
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
    public void Dash_separated_keywords_are_alternatives()
    {
        // A dash means OR: every piece is its own board search, never one combined query.
        var keywords = SearchQueryPlanner.SplitKeywords(["C#-.NET", "TypeScript-React"]);

        Assert.Equal(["C#", ".NET", "TypeScript", "React"], keywords);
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
        Assert.Equal(20, SourceOptions.MaxTerms);
        Assert.True(plan.Queries.Count <= SourceOptions.MaxTerms);
        Assert.Equal(plan.Queries.Count, plan.Queries.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void Compose_fills_up_to_twenty_terms()
    {
        var primary = new[] { "C#", ".NET", "AI Engineer" };
        var preferred = Enumerable.Range(1, 12).Select(n => $"AI role {n}").ToList();
        var fallback = Enumerable.Range(1, 14).Select(n => $"C# variant {n}").ToList();

        var terms = SearchQueryPlanner.Compose(primary, preferred, fallback, SourceOptions.MaxTerms);

        Assert.Equal(20, terms.Count);
        Assert.Equal(["C#", ".NET", "AI Engineer"], terms.Take(3));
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

    [Fact]
    public void Description_yields_role_phrases_and_skill_keywords()
    {
        var keywords = SearchQueryPlanner.KeywordsFromDescription(
            "Senior .NET backend developer building AI features with C# and Azure, hybrid in Berlin");

        Assert.Contains(".NET backend developer", keywords);
        Assert.Contains(".NET", keywords);
        Assert.Contains("C#", keywords);
        Assert.Contains("Azure", keywords);
        Assert.DoesNotContain(keywords, keyword => keyword.Contains("Senior", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Description_drives_the_plan_when_no_terms_are_set()
    {
        var plan = SearchQueryPlanner.Build(
            goal: "Find C# and .NET roles",
            terms: [],
            roles: ["Developer"],
            location: "Germany",
            country: "DE",
            description: "I want a backend developer role working with C# and .NET");

        Assert.Contains("backend developer", plan.Keywords, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("C#", plan.Keywords);
        Assert.DoesNotContain("Developer", plan.Keywords);
        Assert.Equal(plan.Keywords, plan.Queries.Take(plan.Keywords.Count));
    }

    [Fact]
    public void Description_keywords_are_added_next_to_explicit_terms()
    {
        var plan = SearchQueryPlanner.Build(
            goal: "",
            terms: ["C#"],
            roles: [],
            location: "London",
            country: "GB",
            description: "Backend developer with Docker experience");

        Assert.Equal("C#", plan.Keywords[0]);
        Assert.Contains("Backend developer", plan.Keywords);
        Assert.Contains("Docker", plan.Keywords);
    }

    [Fact]
    public void German_description_role_titles_stay_in_german()
    {
        var keywords = SearchQueryPlanner.KeywordsFromDescription(
            "Ich suche eine Stelle als Backend Entwickler mit C# und .NET in M\u00fcnchen");

        Assert.Contains("Backend Entwickler", keywords);
        Assert.Contains("C#", keywords);
        Assert.Contains(".NET", keywords);
    }

    [Fact]
    public void Exclude_description_yields_keywords_without_negation_words()
    {
        var keywords = SearchQueryPlanner.ExcludeKeywordsFromDescription(
            "No PHP or Salesforce roles, avoid consulting agencies, no on-site only jobs");

        Assert.Contains("PHP", keywords);
        Assert.Contains("Salesforce", keywords);
        Assert.Contains("consulting agencies", keywords);
        Assert.DoesNotContain(keywords, keyword => keyword.StartsWith("no ", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("on-site", keywords);
        Assert.DoesNotContain("remote", keywords);
    }

    [Fact]
    public void Exclude_description_handles_german_negation()
    {
        var keywords = SearchQueryPlanner.ExcludeKeywordsFromDescription(
            "Keine PHP Stellen und keine Salesforce Projekte, ohne Beratung");

        Assert.Contains("PHP", keywords);
        Assert.Contains("Salesforce", keywords);
        Assert.Contains("Beratung", keywords);
    }

    [Fact]
    public void Exclude_description_is_empty_for_blank_text()
    {
        Assert.Empty(SearchQueryPlanner.ExcludeKeywordsFromDescription("   "));
        Assert.Empty(SearchQueryPlanner.ExcludeKeywordsFromDescription(null));
    }

    [Fact]
    public void Intent_keywords_merge_the_keywords_and_the_description()
    {
        var keywords = SearchQueryPlanner.IntentKeywords(
            goal: "",
            terms: ["C#", ".NET"],
            roles: ["Developer"],
            description: "Backend developer with Docker");

        Assert.Equal("C#", keywords[0]);
        Assert.Contains(".NET", keywords);
        Assert.Contains("Backend developer", keywords);
        Assert.Contains("Docker", keywords);
    }

    [Fact]
    public void Intent_keywords_fall_back_to_the_profile_roles_when_both_boxes_are_empty()
    {
        var keywords = SearchQueryPlanner.IntentKeywords("Find C# roles", [], ["C# Developer"], "");

        Assert.Equal(["C# Developer"], keywords);
    }
}
