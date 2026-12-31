using System.Text;
using System.Text.RegularExpressions;
using AgentJob.Api.Features.Cv;
using AgentJob.Api.Features.Workspaces;
using AgentJob.Api.Features.Scoring;

namespace AgentJob.Api.Features.Scans;

/// <summary>
/// The keywords the user typed and the board search terms derived from them.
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

/// <summary>Turns the user's keywords (for example "C#, .NET, AI engineering" in Germany) into board search terms.</summary>
public static partial class SearchQueryPlanner
{
    // A comma or a dash between keywords means they are alternatives: every piece becomes its own
    // board search, so "C#, .NET" searches C# and .NET separately instead of one combined query.
    private static readonly char[] ListSeparators = [',', ';', '|', '/', '-', '\n', '\r'];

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

    private static readonly HashSet<string> SeniorityWords = new(StringComparer.Ordinal)
    {
        "senior", "sr", "junior", "jr", "lead", "principal", "staff", "head", "mid", "middle",
        "intern", "internship", "trainee", "werkstudent", "praktikant", "experienced", "erfahren",
        "erfahrene", "erfahrener", "jung", "neue", "neuer",
    };

    private static readonly HashSet<string> DescriptionStopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "and", "or", "with", "without", "in", "for", "of", "to", "at", "on",
        "as", "by", "from", "that", "this", "these", "those", "which", "who", "is", "are", "be",
        "i", "im", "my", "me", "we", "our", "want", "wants", "looking", "look", "seek", "seeking",
        "search", "searching", "find", "finding", "role", "roles", "job", "jobs", "position", "work",
        "working", "stelle", "als", "und", "oder", "mit", "ohne", "ich", "suche", "mein", "meine",
        "eine", "einen", "einem", "der", "die", "das", "fuer", "für", "im", "in", "am", "bei",
        "remote", "hybrid", "onsite", "office", "homeoffice", "fulltime", "full-time", "parttime",
        "part-time", "company", "companies", "team", "teams", "level", "using", "use", "build", "building",
    };

    private static readonly char[] DescriptionSeparators = [',', ';', ':', '!', '?', '(', ')', '[', ']', '{', '}', '"', '“', '”', '/', '\\', '\n', '\r', '·', '•'];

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

    /// <summary>
    /// The intent behind a search: the typed search keywords merged with the keywords the
    /// "describe the job you want" text yields, so filling both boxes counts both. Profile roles
    /// and the workspace goal are the fallback when neither box is filled. The scan plan and the
    /// score engine both read this list, so the feed ranks by the same intent that was searched.
    /// </summary>
    public static List<string> IntentKeywords(
        string? goal,
        IReadOnlyList<string> terms,
        IReadOnlyList<string> roles,
        string? description = null)
    {
        var explicitTerms = SplitKeywords(terms);
        var descriptionKeywords = KeywordsFromDescription(description);
        return explicitTerms.Count > 0 || descriptionKeywords.Count > 0
            ? MergeKeywords(explicitTerms, descriptionKeywords)
            : ResolveKeywords(goal, [], roles);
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

    /// <summary>
    /// Keywords pulled out of a free-text "describe the job you want" paragraph: role phrases such as
    /// "Backend Developer" plus the skill names it mentions. Deterministic fallback for the AI planner.
    /// </summary>
    public static List<string> KeywordsFromDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return [];
        var cleaned = WhitespaceRegex().Replace(description, " ").Trim();
        if (cleaned.Length == 0) return [];

        var rolePhrases = new List<string>();
        var words = DescriptionWords(cleaned);
        for (var i = 0; i < words.Count; i++)
        {
            var normalized = ScoreEngine.NormalizeText(words[i]).Trim();
            if (!RoleWords.Contains(normalized)) continue;
            var phrase = new List<string>();
            for (var back = i - 1; back >= 0 && phrase.Count < 2; back--)
            {
                var token = words[back];
                var tokenNormalized = ScoreEngine.NormalizeText(token).Trim();
                if (tokenNormalized.Length < 2) break;
                if (DescriptionStopWords.Contains(tokenNormalized) || SeniorityWords.Contains(tokenNormalized)) break;
                phrase.Insert(0, token);
            }
            phrase.Add(words[i]);
            var joined = string.Join(' ', phrase).Trim();
            if (joined.Length >= 4 && joined.Length <= 60) Add(rolePhrases, joined);
        }

        var result = new List<string>();
        foreach (var phrase in rolePhrases) Add(result, phrase);
        foreach (var skill in CvTextExtractor.SuggestSkills(cleaned))
            if (skill.Length >= 2 && skill.Length <= 40) Add(result, skill);
        return result.Take(SourceOptions.MaxTerms).ToList();
    }

    private static readonly HashSet<string> ExcludeStopWords = new(StringComparer.Ordinal)
    {
        "no", "not", "without", "avoid", "avoiding", "exclude", "excluding", "never", "dont", "don't",
        "do", "does", "nor", "neither", "kein", "keine", "keinen", "keiner", "nicht", "ohne", "vermeiden",
        "ausser", "außer", "want", "wants", "looking", "look", "seek", "seeking", "roles", "role", "jobs",
        "job", "positions", "position", "stellen", "stelle", "companies", "company", "firmen", "firma",
        "only", "any", "all", "and", "or", "the", "a", "an", "for", "of", "in", "to", "at", "on",
        "with", "from", "is", "are", "be", "as", "by", "that", "this", "those", "these", "it", "them",
        "und", "oder", "mit", "der", "die", "das", "den", "dem", "im", "am", "bei", "fuer", "für",
        "remote", "hybrid", "onsite", "on-site", "office", "fulltime", "full-time", "parttime", "part-time",
        "project", "projects", "projekt", "projekte", "projekten", "area", "areas", "bereich", "bereiche",
        "field", "fields", "topic", "topics", "themen", "stuff", "things", "kind", "type", "types",
    };

    private static readonly string[] ExcludePhraseSeparators = [",", ";", "\n", "\r", "·", "•", "|"];

    /// <summary>
    /// Keywords pulled out of a free-text "describe what you don't want" paragraph: named skills
    /// plus the short phrases between commas and conjunctions, with the leading negation words
    /// stripped. Deterministic fallback for the AI planner and used whenever the listing is scored.
    /// </summary>
    public static List<string> ExcludeKeywordsFromDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return [];
        var cleaned = WhitespaceRegex().Replace(description, " ").Trim();
        if (cleaned.Length == 0) return [];
        var result = new List<string>();
        foreach (var skill in CvTextExtractor.SuggestSkills(cleaned))
            Add(result, skill);
        var split = ConjunctionRegex().Replace(cleaned, ",");
        foreach (var raw in split.Split(ExcludePhraseSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var words = WhitespaceRegex().Replace(raw, " ").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(word => word.Trim(',', ';', '.', '!', '?', ':', '"', '\'').Trim())
                .Where(word => word.Length > 0)
                .ToList();
            while (words.Count > 0 && ExcludeStopWords.Contains(words[0].ToLowerInvariant())) words.RemoveAt(0);
            while (words.Count > 0 && ExcludeStopWords.Contains(words[^1].ToLowerInvariant())) words.RemoveAt(words.Count - 1);
            if (words.Count == 0 || words.Count > 4) continue;
            var phrase = string.Join(' ', words);
            if (phrase.Length >= 2 && phrase.Length <= 60) Add(result, phrase);
        }
        return result.Where(item => item.Length >= 2).Take(SourceOptions.MaxTerms).ToList();
    }

    private static List<string> DescriptionWords(string description)
    {
        var builder = new StringBuilder(description);
        foreach (var ch in DescriptionSeparators) builder.Replace(ch, ' ');
        var words = new List<string>();
        foreach (var raw in builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            // Keep "C#", "C++" and ".NET" intact; strip surrounding punctuation only.
            var token = raw.TrimEnd('.', '-', '_', '\'', '’', '`', '´', '–', '—').TrimStart('-', '_', '\'', '’', '`', '´');
            if (token.Length == 0) continue;
            if (!token.Any(char.IsLetter)) continue;
            words.Add(token);
        }
        return words;
    }

    /// <summary>Builds the search plan from the keywords, the target country/language and the CV.</summary>
    public static SearchPlan Build(
        string? goal,
        IReadOnlyList<string> terms,
        IReadOnlyList<string> roles,
        string? location,
        string? country,
        string? resumeText = null,
        string? description = null)
    {
        // Explicit keywords win; a free-text description adds its own keywords; roles and the goal are the fallback.
        var keywords = IntentKeywords(goal, terms, roles, description);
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

    private static List<string> MergeKeywords(IReadOnlyList<string> first, IReadOnlyList<string> second)
    {
        var result = new List<string>();
        foreach (var keyword in first.Concat(second))
        {
            if (string.IsNullOrWhiteSpace(keyword)) continue;
            if (result.Contains(keyword, StringComparer.OrdinalIgnoreCase)) continue;
            result.Add(keyword);
            if (result.Count >= SourceOptions.MaxTerms) break;
        }
        return result;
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

    [GeneratedRegex(@"\s+(?:or|and|nor|oder|und|sowie)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex ConjunctionRegex();
}
