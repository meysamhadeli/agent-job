using System.Text.RegularExpressions;
using AgentJob.Api.Features.Common;

namespace AgentJob.Api.Features.Workspaces;

/// <summary>One elimination rule and what a listing that never mentions it means.</summary>
public sealed record HardRule(int N, string Rule, string IfNotStated, IReadOnlyList<string> Keywords);

/// <summary>
/// Elimination rules are stored as text, one rule per line, prefixed with what a listing
/// that never states the rule means: "Accept if not stated", "Reject if not stated" or
/// "Hold if not stated" (the default).
/// </summary>
public static partial class HardRuleParser
{
    public const int MaxRules = 12;
    public const int MaxRuleLength = 400;

    public static readonly IReadOnlyList<string> Choices =
        ["Accept if not stated", "Reject if not stated", "Hold if not stated"];

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "role", "job", "position", "must", "stated", "accept", "reject", "hold", "if", "not",
        "or", "and", "is", "in", "be", "at", "of", "to", "for", "with", "within", "a", "an", "this",
        "that", "listing", "candidate", "applicant", "work", "working", "based", "require", "required",
        "requires", "has", "have", "can", "will", "from", "on", "by", "as", "it", "their", "your",
        "our", "only", "all", "any", "no", "least", "more", "than", "under", "over", "between",
        "company", "employer", "offer", "offers", "allow", "allows", "allowed", "possible", "able",
        "need", "needs", "needed", "considered", "consider", "accepted", "rejected", "held", "mention",
        "mentions", "mentioned", "provided", "provides", "provide", "available", "availability",
        "location", "salary", "pay", "experience", "years", "year", "des", "der", "die", "das", "und",
        "oder", "ist", "im", "in", "mit", "für", "von", "zu", "den", "dem", "ein", "eine", "einen",
    };

    // Common requirement words worth checking even when they are not capitalized.
    private static readonly HashSet<string> KeywordWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "remote", "hybrid", "onsite", "on-site", "english", "german", "deutsch", "deutschland",
        "visa", "relocation", "fulltime", "parttime", "contract", "permanent", "junior", "senior",
        "lead", "intern", "immediate", "degree", "master", "bachelor", "fluent", "native", "travel",
        "shift", "weekend", "night", "clearance", "citizenship", "residency", "authorized",
        "authorization", "sponsorship", "startup", "relocate", "office", "homeoffice", "teletrab",
    };

    [GeneratedRegex(@"^(?:[-*•]|\d+[.)])\s+")]
    private static partial Regex BulletPrefix();

    [GeneratedRegex(@"^(accept|reject|hold) if not stated\s*:\s*", RegexOptions.IgnoreCase)]
    private static partial Regex ChoicePrefix();

    [GeneratedRegex(@"\[([^\]]+)\]")]
    private static partial Regex BracketGroup();

    [GeneratedRegex("\"([^\"]+)\"|'([^']+)'|`([^`]+)`")]
    private static partial Regex QuotedGroup();

    [GeneratedRegex(@"[A-Za-zÀ-ÿ0-9][A-Za-zÀ-ÿ0-9+#.\-]*")]
    private static partial Regex TokenPattern();

    /// <summary>Parses the rule text leniently; never throws.</summary>
    public static List<HardRule> Parse(string? text)
    {
        var rules = new List<HardRule>();
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var line = BulletPrefix().Replace(raw.Trim(), "").Trim();
            if (line.Length == 0) continue;
            var match = ChoicePrefix().Match(line);
            var ifNotStated = match.Success ? match.Groups[1].Value.ToLowerInvariant() : "hold";
            var ruleText = (match.Success ? line[match.Groups[0].Length..] : line).Trim();
            if (ruleText.Length == 0) continue;
            if (ruleText.Length > MaxRuleLength) ruleText = ruleText[..MaxRuleLength].TrimEnd();
            rules.Add(new HardRule(rules.Count + 1, ruleText, ifNotStated, KeywordsFor(ruleText)));
            if (rules.Count >= MaxRules) break;
        }
        return rules;
    }

    /// <summary>Canonical text with an explicit choice on every line.</summary>
    public static string Format(IEnumerable<HardRule> rules) =>
        string.Join('\n', rules.Select(rule => $"{ChoiceLabel(rule.IfNotStated)}: {rule.Rule.Trim()}"));

    /// <summary>Normalizes rule text for saving, rejecting too many or too long rules.</summary>
    public static string NormalizeStrict(string? text)
    {
        var lines = (text ?? "").Split('\n')
            .Select(raw => BulletPrefix().Replace(raw.Trim(), "").Trim())
            .Where(line => line.Length > 0)
            .Select(line =>
            {
                var match = ChoicePrefix().Match(line);
                var ruleText = (match.Success ? line[match.Groups[0].Length..] : line).Trim();
                return (Match: match, Text: ruleText);
            })
            .Where(item => item.Text.Length > 0)
            .ToList();
        if (lines.Count > MaxRules)
            throw new ValidationProblemException($"Elimination rules: at most {MaxRules} rules, one per line.");
        for (var index = 0; index < lines.Count; index++)
        {
            if (lines[index].Text.Length > MaxRuleLength)
                throw new ValidationProblemException(
                    $"Elimination rule {index + 1}: at most {MaxRuleLength} characters; split it.");
        }
        return Format(Parse(text));
    }

    private static string ChoiceLabel(string? ifNotStated) => ifNotStated?.ToLowerInvariant() switch
    {
        "accept" => Choices[0],
        "reject" => Choices[1],
        _ => Choices[2],
    };

    /// <summary>
    /// Keywords a deterministic check can look for: bracketed lists and quoted phrases are
    /// exact, plus numbers, acronyms, proper nouns and common requirement words.
    /// </summary>
    private static List<string> KeywordsFor(string ruleText)
    {
        var keywords = new List<string>();
        void Add(string? value)
        {
            var cleaned = (value ?? "").Trim().TrimEnd('.', ',', ';', ':');
            if (cleaned.Length is < 2 or > 80) return;
            if (StopWords.Contains(cleaned)) return;
            if (keywords.Any(existing => string.Equals(existing, cleaned, StringComparison.OrdinalIgnoreCase))) return;
            if (keywords.Count < 20) keywords.Add(cleaned);
        }

        foreach (Match group in BracketGroup().Matches(ruleText))
            foreach (var part in group.Groups[1].Value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries))
                Add(part);
        foreach (Match group in QuotedGroup().Matches(ruleText))
            Add(group.Groups[1].Value + group.Groups[2].Value + group.Groups[3].Value);

        var remainder = BracketGroup().Replace(ruleText, " ");
        remainder = QuotedGroup().Replace(remainder, " ");
        var tokens = TokenPattern().Matches(remainder);
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index].Value;
            var lower = token.ToLowerInvariant();
            if (StopWords.Contains(lower)) continue;
            var isNumber = token.Any(char.IsDigit) && token.Length >= 2;
            var isAcronym = token.Length is >= 2 and <= 6 && token.All(ch => char.IsUpper(ch) || char.IsDigit(ch) || ch is '#' or '+' or '.');
            var isProper = index > 0 && char.IsUpper(token[0]);
            if (isNumber || isAcronym || isProper || KeywordWords.Contains(lower)) Add(token);
        }
        return keywords;
    }
}
