using System.Text.RegularExpressions;
using AgentJob.Api.Features.Cv;
using AgentJob.Api.Features.Profiles;
using AgentJob.Api.Features.Scoring;

namespace AgentJob.Api.Features.Scans;

/// <summary>
/// The keywords the user typed and the JobSpy search terms derived from them.
/// Primary terms are the keywords themselves; expansions add combined, local-language and
/// CV-skill queries so one keyword list finds postings that word the job differently.
/// </summary>
public sealed record SearchPlan(
    IReadOnlyList<string> Keywords,
    IReadOnlyList<string> Primary,
    IReadOnlyList<string> Expansions)
{
    /// <summary>All search terms for a scan without AI suggestions.</summary>
    public IReadOnlyList<string> Queries => SearchQueryPlanner.Compose(Primary, [], Expansions, SourceOptions.MaxTerms);
}

/// <summary>Turns the user's keywords (for example "C#, .NET, AI engineering" in Germany) into JobSpy search terms.</summary>
public static partial class SearchQueryPlanner
{
    private static readonly char[] ListSeparators = [',', ';', '|', '/', '\n', '\r'];

    private static readonly HashSet<string> RoleWords = new(StringComparer.Ordinal)
    {
        "developer", "entwickler", "entwicklerin", "engineer", "engineering", "ingenieur", "architect",
        "architekt", "architektur", "consultant", "berater", "beratung", "scientist", "wissenschaftler",
        "manager", "specialist", "spezialist", "analyst", "designer", "administrator", "devops", "tester",
    };

    private static readonly HashSet<string> GermanRoleWords = new(StringComparer.Ordinal)
    {
        "entwickler", "entwicklerin", "ingenieur", "architekt", "berater", "beratung", "spezialist",
        "wissenschaftler",
    };

    private static readonly HashSet<string> AiTokens = new(StringComparer.Ordinal)
    {
        "ai", "ki", "ml", "llm", "llms", "genai", "artificial", "intelligence", "machine", "learning",
        "kunstliche", "intelligenz", "data", "scientist",
    };

    private static readonly HashSet<string> DotnetTokens = new(StringComparer.Ordinal)
    {
        "csharp", "dotnet", "aspnetcore", "aspnet", "net", "backend", "fullstack",
    };

    private static readonly string[] GermanLocationHints =
    [
        "germany", "deutschland", "berlin", "munich", "münchen", "hamburg", "cologne", "köln", "frankfurt",
        "stuttgart", "düsseldorf", "dusseldorf", "leipzig", "dresden", "hannover", "nuremberg", "nürnberg",
        "austria", "österreich", "vienna", "wien", "switzerland", "schweiz", "zurich", "zürich",
    ];

    /// <summary>The keyword list behind a search: explicit terms, else profile roles, else the workspace goal.</summary>
    public static List<string> ResolveKeywords(string? goal, IReadOnlyList<string> terms, IReadOnlyList<string> roles)
    {
        var source = terms.Count > 0
            ? terms
            : roles.Count > 0
                ? roles
                : string.IsNullOrWhiteSpace(goal) ? [] : [goal!];
        return SplitKeywords(source).Take(SourceOptions.MaxTerms).ToList();
    }

    /// <summary>Splits comma/semicolon/slash separated input into single clean keywords.</summary>
    public static List<string> SplitKeywords(IEnumerable<string>? values)
    {
        var result = new List<string>();
        foreach (var raw in values ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            foreach (var piece in raw.Split(ListSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var cleaned = WhitespaceRegex().Replace(piece, " ").Trim();
                if (cleaned.Length == 0 || cleaned.Length > 80) continue;
                if (result.Contains(cleaned, StringComparer.OrdinalIgnoreCase)) continue;
                result.Add(cleaned);
                if (result.Count >= 40) return result;
            }
        }
        return result;
    }

    /// <summary>Builds the search plan from the keywords, the target country/language and the CV.</summary>
    public static SearchPlan Build(
        string? goal,
        IReadOnlyList<string> terms,
        IReadOnlyList<string> roles,
        string? location,
        string? country,
        string? resumeText = null)
    {
        var keywords = ResolveKeywords(goal, terms, roles);
        if (keywords.Count == 0) return new SearchPlan(keywords, keywords, []);

        var german = IsGermanTarget(location, country);
        var expansions = new List<string>();

        // Combined keyword searches: "C# .NET", ".NET AI engineering".
        for (var i = 0; i + 1 < keywords.Count && expansions.Count < 4; i++)
        {
            if (ContainsRoleWord(keywords[i]) || ContainsRoleWord(keywords[i + 1])) continue;
            Add(expansions, $"{keywords[i]} {keywords[i + 1]}");
        }

        // Local-language and translated job-title variants of the keywords, added round-robin so
        // every keyword gets its main variant before any keyword gets a second one.
        var variants = keywords.Take(4).Select(keyword => RoleVariants(keyword, german).ToList()).ToList();
        for (var round = 0; round < 2; round++)
            foreach (var list in variants)
                if (round < list.Count)
                    Add(expansions, list[round]);

        // Resume skills that are not keywords yet, paired with the first keyword.
        if (!string.IsNullOrWhiteSpace(resumeText))
        {
            var resumeSkills = CvTextExtractor.SuggestSkills(resumeText)
                .Where(skill => skill.Length >= 2 && !keywords.Any(keyword => keyword.Contains(skill, StringComparison.OrdinalIgnoreCase)))
                .Take(2);
            foreach (var skill in resumeSkills)
                Add(expansions, $"{keywords[0]} {skill}");
        }

        return new SearchPlan(keywords, keywords, expansions);
    }

    /// <summary>Simple language detection for role-noun localisation: German for DE/AT/CH or German city names.</summary>
    public static bool IsGermanTarget(string? location, string? country)
    {
        var code = (country ?? "").Trim().ToUpperInvariant();
        if (code is "DE" or "AT" or "CH") return true;
        if (string.IsNullOrWhiteSpace(location)) return false;
        var text = ScoreEngine.NormalizeText(location);
        return GermanLocationHints.Any(hint => text.Contains(ScoreEngine.NormalizeText(hint), StringComparison.Ordinal));
    }

    /// <summary>Adds terms in order (primary, preferred extras, fallback extras) and dedupes case-insensitively.</summary>
    public static IReadOnlyList<string> Compose(
        IReadOnlyList<string> primary,
        IReadOnlyList<string> preferred,
        IReadOnlyList<string> fallback,
        int max)
    {
        var result = new List<string>();
        foreach (var item in primary.Concat(preferred).Concat(fallback))
        {
            var cleaned = WhitespaceRegex().Replace((item ?? "").Trim(), " ");
            if (cleaned.Length < 2 || cleaned.Length > 80) continue;
            if (!cleaned.Any(char.IsLetterOrDigit)) continue;
            if (result.Contains(cleaned, StringComparer.OrdinalIgnoreCase)) continue;
            result.Add(cleaned);
            if (result.Count >= max) break;
        }
        return result;
    }

    private static IEnumerable<string> RoleVariants(string keyword, bool german)
    {
        if (IsAiKeyword(keyword))
        {
            yield return german ? "KI Entwickler" : "AI Engineer";
            yield return "AI Engineer";
            yield return "Machine Learning Engineer";
            if (german) yield return "Künstliche Intelligenz";
            yield break;
        }
        if (ContainsRoleWord(keyword))
        {
            // Swap the role word to the other language: German titles for German targets, English titles otherwise.
            var germanTitle = ScoreEngine.Tokens(keyword).Any(GermanRoleWords.Contains);
            var swapped = german
                ? SwapRoleWord(keyword, germanTitle ? "Developer" : "Entwickler")
                : SwapRoleWord(keyword, "Developer");
            if (!string.Equals(swapped, keyword, StringComparison.OrdinalIgnoreCase)) yield return swapped;
            yield break;
        }
        if (IsDotnetKeyword(keyword))
        {
            yield return german ? $"{keyword} Entwickler" : $"{keyword} Developer";
            yield return german ? "Softwareentwickler" : "Software Developer";
            yield return german ? "Backend Entwickler" : "Backend Developer";
            yield break;
        }
        yield return german ? $"{keyword} Entwickler" : $"{keyword} Developer";
        yield return german ? $"{keyword} Developer" : $"{keyword} Engineer";
    }

    private static bool IsAiKeyword(string keyword) =>
        ScoreEngine.Tokens(keyword).Any(AiTokens.Contains);

    private static bool IsDotnetKeyword(string keyword) =>
        ScoreEngine.Tokens(keyword).Any(DotnetTokens.Contains);

    private static bool ContainsRoleWord(string keyword) =>
        ScoreEngine.Tokens(keyword).Any(RoleWords.Contains);

    private static string SwapRoleWord(string keyword, string replacement)
    {
        var words = keyword.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var swapped = words.Select(word => RoleWords.Contains(ScoreEngine.NormalizeText(word).Trim()) ? replacement : word);
        return string.Join(' ', swapped);
    }

    private static void Add(List<string> list, string value)
    {
        var cleaned = WhitespaceRegex().Replace(value.Trim(), " ");
        if (cleaned.Length < 2 || cleaned.Length > 80) return;
        if (list.Contains(cleaned, StringComparer.OrdinalIgnoreCase)) return;
        list.Add(cleaned);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
