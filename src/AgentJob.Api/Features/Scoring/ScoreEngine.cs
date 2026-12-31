using System.Globalization;
using System.Text;
using AgentJob.Api.Features.Cv;
using AgentJob.Api.Features.Workspaces;
using AgentJob.Api.Features.Scans;

namespace AgentJob.Api.Features.Scoring;

public sealed record ScoreLine(string Key, string Label, int Weight, double Ratio, string Note);

public sealed record ScoreResult(
    int Total,
    bool Excluded,
    string? ExcludedBy,
    IReadOnlyList<ScoreLine> Lines,
    string Eligibility = "",
    string? EligibilityReason = null,
    IReadOnlyList<RuleResult>? RuleResults = null);

/// <summary>One elimination rule answered per listing: pass, fail or unknown.</summary>
public sealed record RuleResult(int Rule, string Text, string IfNotStated, string Result, string Evidence);

public sealed record ListingText(
    string Title,
    string Company,
    string? Location,
    string? Description,
    bool IsRemote,
    string? JobType,
    string? JobLevel,
    DateOnly? PostedDate,
    decimal? SalaryMin,
    decimal? SalaryMax,
    string? SalaryCurrency = null,
    string? Skills = null);

/// <summary>
/// Extra candidate context for scoring: the CV text (its skills are scored as part of the
/// candidate skill set) and the keywords the user searched for (scored on their own line).
/// </summary>
public sealed record ScoreContext(
    string? ResumeText = null,
    IReadOnlyList<string>? Keywords = null,
    IReadOnlyList<string>? ResumeSkills = null);

/// <summary>
/// Deterministic fit score from 0 to 100 with a line per weighted criterion.
/// Skills, titles and keywords are matched on normalized word tokens so that
/// "C#", "C++" and ".NET" do not collide with unrelated words. Tokens are
/// also compared by their stem ("engineer" = "engineering") and common
/// synonyms ("AI" = "KI" = "machine learning") are normalized to one token.
/// </summary>
public sealed class ScoreEngine
{
    private const int RoleWeight = 25;
    private const int SkillWeight = 30;
    private const int KeywordWeight = 20;
    private const int SeniorityWeight = 10;
    private const int SalaryWeight = 10;

    private static readonly HashSet<string> GenericRoleTokens = new(StringComparer.Ordinal)
    {
        "senior", "junior", "lead", "principal", "staff", "engineer", "developer", "software",
        "softwareentwickler", "entwickler", "in", "mid", "level", "full", "stack", "fullstack",
        "architect", "consultant", "specialist", "expert", "f", "m", "x", "w", "d", "m/w/x",
    };

    private static readonly string[] RemoteKeywords =
        ["remote", "fully remote", "100% remote", "home office", "homeoffice", "home-office", "work from home", "mobiles arbeiten", "telearbeit"];

    private static readonly string[] HybridKeywords =
        ["hybrid", "hybrid working", "hybrides arbeiten", "partly remote", "partially remote", "hybrid remote"];

    private static readonly string[] OnsiteKeywords =
        ["on-site", "onsite", "on site", "vor ort", "vorort"];

    private static readonly Dictionary<string, int> LevelRanks = new(StringComparer.Ordinal)
    {
        ["intern"] = 0, ["internship"] = 0, ["trainee"] = 0, ["traineeship"] = 0, ["praktikum"] = 0,
        ["praktikant"] = 0, ["praktikantin"] = 0, ["werkstudent"] = 0, ["werkstudentin"] = 0,
        ["ausbildung"] = 0, ["azubi"] = 0,
        ["junior"] = 1, ["jr"] = 1, ["entry"] = 1, ["berufseinsteiger"] = 1, ["berufseinsteigerin"] = 1,
        ["associate"] = 2, ["mid"] = 2, ["middle"] = 2,
        ["senior"] = 3, ["sr"] = 3,
        ["lead"] = 4, ["principal"] = 4, ["staff"] = 4, ["teamleiter"] = 4, ["teamleiterin"] = 4,
        ["director"] = 5, ["head"] = 5, ["leiter"] = 5, ["leiterin"] = 5, ["executive"] = 5, ["c-level"] = 5,
    };

    /// <summary>
    /// Exclusion words about the level of the role. Job ads mention junior colleagues or
    /// internships in passing ("you mentor junior engineers"), so these only drop a listing
    /// whose own title or job level carries the word.
    /// </summary>
    private static readonly HashSet<string> TitleOnlyExclusions = new(StringComparer.Ordinal)
    {
        "intern", "internship", "internships", "junior", "jr", "entry", "trainee", "trainees",
        "werkstudent", "werkstudentin", "praktikant", "praktikantin", "praktikum", "ausbildung", "azubi",
    };

    public ScoreResult Score(ListingText listing, SearchProfile profile, DateOnly today, ScoreContext? context = null)
    {
        var title = Bag(listing.Title);
        // Title and posting text are what the fit is measured against; company and location only
        // count for the exclusion check below so a city or employer name never looks like a match.
        var descriptionText = string.Join(' ', listing.Description, listing.Skills);
        var description = Bag(descriptionText);
        var posting = Bag(string.Join(' ', listing.Title, listing.Description, listing.Skills));
        var text = Bag(string.Join(' ', listing.Title, listing.Company, listing.Location, listing.Description, listing.Skills));
        var titleAndLevel = Bag(string.Join(' ', listing.Title, listing.JobLevel));
        var ruleText = Tokens(string.Join(' ', listing.Title, listing.Company, listing.Location, listing.Description, listing.JobType, listing.JobLevel));
        var normalizedText = NormalizeText(string.Join(' ', listing.Title, listing.Company, listing.Description, listing.Skills));
        var lines = new List<ScoreLine>();

        // Hard rules: a disallowed keyword removes the listing. Keywords from the free-text
        // "describe what you don't want" field count the same way as explicit exclude keywords.
        var excludeKeywords = profile.ExcludeKeywords
            .Concat(SearchQueryPlanner.ExcludeKeywordsFromDescription(profile.ExcludeDescription))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var keyword in excludeKeywords)
        {
            var keywordTokens = Tokens(keyword);
            if (keywordTokens.Count == 0) continue;
            var haystack = keywordTokens.All(TitleOnlyExclusions.Contains) ? titleAndLevel : text;
            if (keywordTokens.All(haystack.Matches))
            {
                lines.Add(new ScoreLine("exclude", "Excluded", 0, 0, $"Contains excluded keyword \"{keyword}\""));
                return new ScoreResult(0, true, keyword, lines);
            }
        }

        var weighted = 0.0;
        var weights = 0;

        if (profile.Roles.Count > 0)
        {
            var (ratio, note) = MatchRoles(title, profile.Roles);
            lines.Add(new ScoreLine("role", "Title match", RoleWeight, ratio, note));
            weighted += RoleWeight * ratio;
            weights += RoleWeight;
        }

        var skills = EffectiveSkills(profile, context, out var resumeOnly);
        if (skills.Count > 0)
        {
            // The line measures coverage of the job's asks: every skill the posting names counts
            // once (profile skills, skills only the resume text names, plus the skills the shared
            // vocabulary finds in the posting) and the ratio is the share of them the candidate
            // covers. A profile skill the ad does not ask for costs nothing, so the number never
            // reads 30 / 30 while a needed skill is missing, nor 6 / 30 for an ad that asks for
            // C# when the candidate lists C#.
            var resumeSet = new HashSet<string>(resumeOnly, StringComparer.OrdinalIgnoreCase);
            var matchedProfileSkills = new List<string>();
            var matchedResumeSkills = new List<string>();
            foreach (var skill in skills)
            {
                if (!MatchesPhrase(posting, skill)) continue;
                if (resumeSet.Contains(skill)) matchedResumeSkills.Add(skill);
                else matchedProfileSkills.Add(skill);
            }
            // Skills the posting text asks for that the candidate does not list at all. The title is
            // left out on purpose: a term that only names the role is what Title match scores.
            var missing = new List<string>();
            foreach (var skill in CvTextExtractor.SuggestSkills(descriptionText))
            {
                if (skills.Any(known => CoversSkill(known, skill))) continue;
                if (missing.Contains(skill, StringComparer.OrdinalIgnoreCase)) continue;
                missing.Add(skill);
            }
            var matched = matchedProfileSkills.Concat(matchedResumeSkills).ToList();
            var asked = matched.Count + missing.Count;
            var ratio = asked == 0 ? 0 : Math.Round((double)matched.Count / asked, 4);
            // The line reads from the job's side: the skills the posting asks for, matched against the
            // skills of the pasted resume text (profile skills plus the ones only the resume names).
            // Profile skills come first so the resume-only tail is what gets cut off when long.
            var shown = matched.Take(6).ToList();
            var resumeShown = shown.Count(skill => matchedResumeSkills.Contains(skill, StringComparer.OrdinalIgnoreCase));
            string note;
            if (matched.Count == 0)
            {
                note = "The job asks for none of the skills in your resume text";
                if (missing.Count > 0) note += $"; it needs {string.Join(", ", missing.Take(5))}";
            }
            else
            {
                note = $"Job needs {string.Join(", ", shown)}" +
                       (resumeShown > 0 ? $" ({resumeShown} from the resume text)" : "") +
                       (missing.Count > 0
                           ? $"; missing: {string.Join(", ", missing.Take(5))}"
                           : "; you have all of them");
            }
            lines.Add(new ScoreLine("skills", "Job skills", SkillWeight, ratio, note));
            weighted += SkillWeight * ratio;
            weights += SkillWeight;
        }

        if (context?.Keywords is { Count: > 0 } keywords)
        {
            var cleaned = keywords.Select(keyword => keyword.Trim()).Where(keyword => keyword.Length > 0).ToList();
            if (cleaned.Count > 0)
            {
                var matched = new List<string>();
                var inTitle = 0;
                var inDescription = 0;
                foreach (var keyword in cleaned)
                {
                    // A found keyword counts as one; where it appears (title or posting text) is
                    // reported in the note, so "2 of 2 found" reads as 20 / 20 on the bar as well.
                    if (MatchesPhrase(title, keyword)) { inTitle++; matched.Add(keyword); }
                    else if (MatchesPhrase(description, keyword)) { inDescription++; matched.Add(keyword); }
                }
                var ratio = Math.Round((double)matched.Count / cleaned.Count, 4);
                var missing = cleaned.Where(keyword => !matched.Contains(keyword, StringComparer.OrdinalIgnoreCase)).Take(5).ToList();
                var note = matched.Count == 0
                    ? "None of the search keywords found in the title or description"
                    : $"{matched.Count} of {cleaned.Count} search keywords found ({string.Join(", ", matched.Take(6))}); {inTitle} in the title, {inDescription} in the description" +
                      (missing.Count > 0 ? $"; missing: {string.Join(", ", missing)}" : "");
                if (description.Raw.Count == 0 && missing.Count > 0)
                    note += "; the posting text has not been read yet";
                lines.Add(new ScoreLine("keywords", "Search keywords", KeywordWeight, ratio, note));
                weighted += KeywordWeight * ratio;
                weights += KeywordWeight;
            }
        }

        // Seniority comes from the profile when set; otherwise the pasted resume text names it
        // ("Senior Software Engineer", "10 years"), so junior and internship ads sink without setup.
        var seniority = profile.Seniority;
        var seniorityFromResume = false;
        if (string.IsNullOrWhiteSpace(seniority) && !string.IsNullOrWhiteSpace(context?.ResumeText))
        {
            seniority = WorkspaceResume.SuggestSeniority(context!.ResumeText);
            seniorityFromResume = seniority.Length > 0;
        }
        if (!string.IsNullOrWhiteSpace(seniority))
        {
            var (ratio, note) = MatchSeniority(listing, title, normalizedText, seniority);
            if (seniorityFromResume) note += " (read from the resume text)";
            lines.Add(new ScoreLine("seniority", "Seniority", SeniorityWeight, ratio, note));
            weighted += SeniorityWeight * ratio;
            weights += SeniorityWeight;
        }

        if (profile.MinSalary is > 0)
        {
            var (ratio, note) = MatchSalary(listing, profile);
            lines.Add(new ScoreLine("salary", "Salary", SalaryWeight, ratio, note));
            weighted += SalaryWeight * ratio;
            weights += SalaryWeight;
        }

        var total = weights == 0 ? 0 : (int)Math.Round(100.0 * weighted / weights, MidpointRounding.AwayFromZero);
        var (eligibility, eligibilityReason, ruleResults) = EvaluateRules(ruleText, profile.HardRules);
        return new ScoreResult(
            Math.Clamp(total, 0, 100),
            false,
            null,
            lines,
            eligibility,
            eligibilityReason,
            ruleResults);
    }

    /// <summary>
    /// Answers each elimination rule deterministically from listing text and derives
    /// eligibility the same way the reference does: reject-not-stated or fail means
    /// mismatch, hold-not-stated stays unverified, otherwise verified.
    /// </summary>
    private static (string Eligibility, string? Reason, List<RuleResult> Results) EvaluateRules(
        HashSet<string> text,
        string? hardRules)
    {
        var rules = HardRuleParser.Parse(hardRules);
        var results = new List<RuleResult>();
        if (rules.Count == 0) return ("", null, results);
        foreach (var rule in rules)
        {
            string outcome;
            string evidence;
            if (rule.Keywords.Count == 0)
            {
                outcome = "unknown";
                evidence = "Rule has no checkable keywords; add [keywords] to check it";
            }
            else
            {
                var matched = rule.Keywords.FirstOrDefault(keyword =>
                {
                    var needle = Tokens(keyword);
                    return needle.Count > 0 && needle.All(text.Contains);
                });
                if (matched is not null)
                {
                    outcome = "pass";
                    evidence = $"Mentions \"{matched}\"";
                }
                else
                {
                    outcome = "unknown";
                    evidence = "Not mentioned: " + string.Join(", ", rule.Keywords.Take(4));
                }
            }
            results.Add(new RuleResult(rule.N, rule.Rule, rule.IfNotStated, outcome, evidence));
        }

        var failed = results.Where(result =>
            result.Result == "fail" || (result.Result == "unknown" && result.IfNotStated == "reject")).ToList();
        var held = results.Where(result => result.Result == "unknown" && result.IfNotStated == "hold").ToList();
        var eligibility = failed.Count > 0 ? "mismatch" : held.Count > 0 ? "unverified" : "verified";
        var deciding = failed.Count > 0 ? failed : held;
        string? reason = deciding.Count == 0
            ? null
            : string.Join('\n', deciding.Select(result =>
                $"{(result.Result == "fail" ? "Not met" : "Not stated")}: {result.Text}"));
        return (eligibility, reason, results);
    }

    private static (double Ratio, string Note) MatchRoles(TokenBag titleTokens, List<string> roles)
    {
        var best = 0.0;
        string? bestRole = null;
        string? anyRole = null;
        foreach (var role in roles)
        {
            var roleTokens = Tokens(role);
            if (roleTokens.Count == 0) continue;
            anyRole ??= role;
            var specific = roleTokens.Where(t => !GenericRoleTokens.Contains(t)).ToList();
            var considered = specific.Count > 0 ? specific : roleTokens.ToList();
            var matched = considered.Count(titleTokens.Matches);
            var ratio = (double)matched / considered.Count;
            if (ratio > best)
            {
                best = ratio;
                bestRole = role;
            }
        }
        if (anyRole is null) return (0, "No target roles configured");
        if (bestRole is null) return (0, $"Title does not match any target role ({string.Join(", ", roles.Take(3))})");
        var note = best >= 1
            ? $"Title matches \"{bestRole}\""
            : best > 0
                ? $"Title partly matches \"{bestRole}\""
                : $"Title does not match any target role";
        return (best, note);
    }

    private static (double Ratio, string Note) MatchLocation(ListingText listing, List<string> locations)
    {
        var listingTokens = Tokens(listing.Location ?? "");

        if (listingTokens.Count == 0)
        {
            if (listing.IsRemote) return (0.6, "No location listed; remote");
            return (0.5, "No location listed");
        }
        foreach (var location in locations)
        {
            var needle = Tokens(location);
            if (needle.Count > 0 && needle.All(listingTokens.Contains))
                return (1.0, $"Location includes \"{location}\"");
        }
        if (listing.IsRemote) return (0.75, $"Location is outside {string.Join("/", locations)}, listed as remote");
        return (0.2, $"Location \"{listing.Location}\" is outside {string.Join("/", locations)}");
    }

    private static (double Ratio, string Note) MatchWorkMode(ListingText listing, string normalizedText, List<string> modes)
    {
        var wantsRemote = modes.Contains("remote");
        var wantsHybrid = modes.Contains("hybrid");
        var wantsOnsite = modes.Contains("onsite");

        string detected;
        if (listing.IsRemote || RemoteKeywords.Any(normalizedText.Contains)) detected = "remote";
        else if (HybridKeywords.Any(normalizedText.Contains)) detected = "hybrid";
        else if (OnsiteKeywords.Any(normalizedText.Contains)) detected = "onsite";
        else detected = "unknown";

        if (detected == "unknown")
        {
            if (wantsRemote && !wantsHybrid && !wantsOnsite) return (0.2, "Work mode not stated; remote wanted");
            if (wantsRemote) return (0.55, "Work mode not stated");
            return (0.7, "Work mode not stated");
        }

        var accepted = detected switch
        {
            "remote" => wantsRemote,
            "hybrid" => wantsHybrid || wantsRemote,
            "onsite" => wantsOnsite,
            _ => false,
        };
        if (accepted)
        {
            return detected == "hybrid" && !wantsHybrid
                ? (0.5, "Hybrid role; you asked for remote")
                : (1.0, $"Work mode matches ({detected})");
        }
        return detected == "remote"
            ? (0.35, "Remote role; on-site or hybrid requested")
            : (0.15, $"Work mode {detected} does not match");
    }

    private static (double Ratio, string Note) MatchSeniority(
        ListingText listing, TokenBag titleTokens, string normalizedText, string seniority)
    {
        var wanted = ParseRank(seniority);
        var detectedRank = ParseRank(listing.JobLevel ?? "");
        var detectedText = detectedRank is null ? "" : listing.JobLevel ?? "";
        if (detectedRank is null)
        {
            // The title is the reliable signal: ads mention junior colleagues, trainings or
            // "Ausbildung" in the posting text, which must never relabel a senior role.
            foreach (var (word, rank) in LevelRanks)
            {
                if (!titleTokens.Raw.Contains(word)) continue;
                if (detectedRank is not null && detectedRank >= rank) continue;
                detectedRank = rank;
                detectedText = word;
            }
        }
        if (wanted is null) return (0.7, "Unrecognized seniority preference");
        if (detectedRank is null) return (0.6, "Seniority not stated");
        var distance = Math.Abs(wanted.Value - detectedRank.Value);
        // A role two levels away (senior vs internship) is the wrong job, not a near match.
        var ratio = distance == 0 ? 1.0 : distance == 1 ? 0.7 : distance == 2 ? 0.2 : 0.0;
        var note = distance == 0
            ? $"Seniority matches ({detectedText})"
            : $"Listing looks {detectedText}, you asked for {seniority}";
        return (ratio, note);
    }

    private static int? ParseRank(string value)
    {
        var text = value.Trim().ToLowerInvariant();
        if (text.Length == 0) return null;
        if (LevelRanks.TryGetValue(text, out var rank)) return rank;
        foreach (var (word, valueRank) in LevelRanks)
            if (text.Contains(word, StringComparison.Ordinal)) return valueRank;
        return null;
    }

    private static (double Ratio, string Note) MatchSalary(ListingText listing, SearchProfile profile)
    {
        var min = profile.MinSalary ?? 0;
        var top = Math.Max(listing.SalaryMax ?? 0, listing.SalaryMin ?? 0);
        if (top <= 0) return (0.5, "Salary not stated");
        var listingCurrency = (listing.SalaryCurrency ?? "").Trim().ToUpperInvariant();
        var profileCurrency = (profile.Currency ?? "").Trim().ToUpperInvariant();
        if (listingCurrency.Length > 0 && profileCurrency.Length > 0 && listingCurrency != profileCurrency)
            return (0.4, $"Salary is in {listingCurrency}; the minimum is set in {profileCurrency}");
        var currency = listingCurrency.Length == 0 ? "" : $" {listingCurrency}";
        if (top >= min) return (1.0, $"Salary up to {top:0}{currency} meets the {min:0} minimum");
        if (top >= min * 0.8m) return (0.5, $"Salary up to {top:0}{currency} is close to the {min:0} minimum");
        return (0.0, $"Salary up to {top:0}{currency} is below the {min:0} minimum");
    }

    private static (double Ratio, string Note) FreshnessRatio(DateOnly? posted, DateOnly today)
    {
        if (posted is null) return (0.5, "Posting date not stated");
        var days = today.DayNumber - posted.Value.DayNumber;
        if (days < 0) days = 0;
        return days switch
        {
            <= 7 => (1.0, $"Posted {days} day{(days == 1 ? "" : "s")} ago"),
            <= 14 => (0.75, $"Posted {days} days ago"),
            <= 30 => (0.5, $"Posted {days} days ago"),
            <= 60 => (0.25, $"Posted {days} days ago"),
            _ => (0.1, $"Posted {days} days ago"),
        };
    }

    /// <summary>Normalized words used for matching. "C#", "C++" and ".NET" have their own tokens.</summary>
    public static HashSet<string> Tokens(string? text)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in NormalizeText(text).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            result.Add(token);
        return result;
    }

    public static string NormalizeText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var decomposed = text.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) builder.Append(ch);

        var lower = builder.ToString().ToLowerInvariant();
        lower = lower
            .Replace("c#", " csharp ")
            .Replace("f#", " fsharp ")
            .Replace("c++", " cplusplus ")
            .Replace("node.js", " nodejs ")
            .Replace("nodejs", " nodejs ")
            .Replace("next.js", " nextjs ")
            .Replace("react.js", " reactjs ")
            .Replace("vue.js", " vuejs ")
            .Replace(".net", " dotnet ");
        var normalized = new StringBuilder(lower.Length);
        foreach (var ch in lower)
            normalized.Append(char.IsLetterOrDigit(ch) ? ch : ' ');

        var tokens = normalized.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return "";

        // Multi-word synonyms are rewritten on token boundaries so punctuation and spacing do not matter.
        var joined = " " + string.Join(' ', tokens) + " ";
        foreach (var (phrase, replacement) in PhraseAliases)
            joined = joined.Replace(phrase, replacement);

        var mapped = new StringBuilder(joined.Length);
        foreach (var token in joined.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            mapped.Append(TokenAliases.TryGetValue(token, out var replacement) ? replacement : token);
            mapped.Append(' ');
        }
        return mapped.ToString().TrimEnd();
    }

    private static readonly (string Phrase, string Replacement)[] PhraseAliases =
    [
        (" c sharp ", " csharp "),
        (" machine learning ", " ai "),
        (" artificial intelligence ", " ai "),
        (" kunstliche intelligenz ", " ai "),
        (" entity framework core ", " entityframework "),
        (" entity framework ", " entityframework "),
        (" asp dotnet core ", " aspnetcore dotnet "),
        (" asp dotnet ", " aspnetcore dotnet "),
        (" back end ", " backend "),
        (" front end ", " frontend "),
        (" full stack ", " fullstack "),
        (" gen ai ", " ai "),
    ];

    private static readonly Dictionary<string, string> TokenAliases = new(StringComparer.Ordinal)
    {
        ["k8s"] = "kubernetes",
        ["ki"] = "ai",
        ["ml"] = "ai",
        ["genai"] = "ai",
        ["machinelearning"] = "ai",
        ["artificialintelligence"] = "ai",
        ["postgres"] = "postgresql",
        ["restful"] = "rest",
    };

    private static readonly string[] StemSuffixes = ["ings", "ing", "ers", "er", "ment", "ed"];

    /// <summary>
    /// True when one of the search keywords shows up in the job title or the posting text, which
    /// is how a searched listing proves it is about what the user asked for (a board happily
    /// returns unrelated ads for the same query).
    /// </summary>
    public static bool MatchesTitleOrDescription(ListingText listing, IReadOnlyList<string> keywords)
    {
        if (keywords.Count == 0) return true;
        var title = Bag(listing.Title);
        var text = Bag($"{listing.Description} {listing.Skills}");
        foreach (var keyword in keywords)
        {
            var cleaned = keyword?.Trim();
            if (string.IsNullOrEmpty(cleaned)) continue;
            // OR: a keyword keeps a posting when any of its words shows up, so "C# .NET" keeps an
            // ad that only says C# (or only .NET) — boards also treat a two-word query as a hint.
            if (MatchesAnyToken(title, cleaned) || MatchesAnyToken(text, cleaned)) return true;
        }
        return false;
    }

    /// <summary>Token set with a stemmed view so "engineer" matches "engineering" and "developer" matches "developers".</summary>
    private sealed class TokenBag
    {
        public HashSet<string> Raw { get; }
        private readonly HashSet<string> _stems;

        public TokenBag(IEnumerable<string> tokens)
        {
            Raw = new HashSet<string>(tokens, StringComparer.Ordinal);
            _stems = new HashSet<string>(Raw.Select(Stem), StringComparer.Ordinal);
        }

        public bool Matches(string token) => Raw.Contains(token) || _stems.Contains(Stem(token));
    }

    private static TokenBag Bag(string? text) => new(Tokens(text));

    private static bool MatchesPhrase(TokenBag haystack, string phrase)
    {
        var needle = Tokens(phrase);
        return needle.Count > 0 && needle.All(haystack.Matches);
    }

    private static bool MatchesAnyToken(TokenBag haystack, string phrase)
    {
        var needle = Tokens(phrase);
        return needle.Count > 0 && needle.Any(haystack.Matches);
    }

    /// <summary>
    /// True when a candidate skill already covers a skill the vocabulary found in the posting:
    /// "SQL" covers "SQL Server" and "Azure DevOps" covers "Azure", while ".NET" does not cover
    /// "ASP.NET Core".
    /// </summary>
    private static bool CoversSkill(string known, string asked)
    {
        var covered = (known ?? "").Trim();
        var wanted = (asked ?? "").Trim();
        if (covered.Length == 0 || wanted.Length == 0) return false;
        if (string.Equals(covered, wanted, StringComparison.OrdinalIgnoreCase)) return true;
        return wanted.StartsWith(covered + " ", StringComparison.OrdinalIgnoreCase)
            || covered.StartsWith(wanted + " ", StringComparison.OrdinalIgnoreCase);
    }

    private static string Stem(string token)
    {
        if (token.Length <= 3) return token;
        var value = token;
        var changed = true;
        while (changed && value.Length > 3)
        {
            changed = false;
            if (value.EndsWith("ies", StringComparison.Ordinal) && value.Length > 4)
            {
                value = string.Concat(value.AsSpan(0, value.Length - 3), "y");
                changed = true;
                continue;
            }
            if (value.EndsWith("s", StringComparison.Ordinal) &&
                !value.EndsWith("ss", StringComparison.Ordinal) &&
                !value.EndsWith("us", StringComparison.Ordinal))
            {
                value = value[..^1];
                changed = true;
                continue;
            }
            foreach (var suffix in StemSuffixes)
            {
                if (!value.EndsWith(suffix, StringComparison.Ordinal)) continue;
                if (value.Length - suffix.Length < 3) continue;
                value = value[..^suffix.Length];
                changed = true;
                break;
            }
        }
        return value;
    }

    /// <summary>Profile skills first (full weight) then CV skills not listed in the profile (partial weight).</summary>
    private static List<string> EffectiveSkills(SearchProfile profile, ScoreContext? context, out List<string> resumeOnly)
    {
        var skills = new List<string>();
        foreach (var skill in profile.Skills)
            if (skill.Length > 0 && !skills.Contains(skill, StringComparer.OrdinalIgnoreCase)) skills.Add(skill);
        var profileCount = skills.Count;
        IReadOnlyList<string> fromCv = context?.ResumeSkills
            ?? (string.IsNullOrWhiteSpace(context?.ResumeText)
                ? Array.Empty<string>()
                : CvTextExtractor.SuggestSkills(context!.ResumeText!));
        foreach (var skill in fromCv)
        {
            var trimmed = (skill ?? "").Trim();
            if (trimmed.Length == 0) continue;
            if (skills.Contains(trimmed, StringComparer.OrdinalIgnoreCase)) continue;
            skills.Add(trimmed);
        }
        resumeOnly = skills.Skip(profileCount).ToList();
        return skills;
    }
}
