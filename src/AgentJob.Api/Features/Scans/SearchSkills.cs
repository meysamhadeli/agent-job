using System.Text;
using System.Text.RegularExpressions;

namespace AgentJob.Api.Features.Scans;

/// <summary>
/// One job-search skill: markdown knowledge the AI reads when it plans JobSpy queries.
/// A skill either applies everywhere (no boards, the generic base) or to named JobSpy boards.
/// </summary>
public sealed record SearchSkill(
    string Name,
    string Label,
    IReadOnlyList<string> Boards,
    string Guidance)
{
    public bool AppliesTo(string board) =>
        Boards.Count == 0 || Boards.Any(item => string.Equals(item.Trim(), board, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Job-search skill library stored as markdown files under <c>App_Data/search-skills</c>.
/// Mirrors the ATS skill library: skills are knowledge, not code. The AI reads them before
/// planning search terms and appends lessons it learns from finished scans, so the library
/// grows on its own exactly like <c>ats-playbooks</c> does for applications.
/// </summary>
public static class SearchSkills
{
    private static readonly object Gate = new();
    private static string? _dataDirectory;
    private static IReadOnlyList<SearchSkill>? _skills;
    private static long _stamp;

    public static void Configure(string? dataDirectory)
    {
        lock (Gate)
        {
            _dataDirectory = dataDirectory;
            _skills = null;
            _stamp = 0;
        }
        _ = Current;
    }

    public static string? DataDirectory
    {
        get { lock (Gate) return _dataDirectory; }
    }

    public static IReadOnlyList<SearchSkill> Current
    {
        get
        {
            lock (Gate)
            {
                var stamp = FolderStamp(_dataDirectory);
                if (_skills is null || stamp != _stamp)
                {
                    _skills = Load(_dataDirectory);
                    _stamp = stamp;
                }
                return _skills;
            }
        }
    }

    public static void Invalidate()
    {
        lock (Gate)
        {
            _skills = null;
            _stamp = 0;
        }
    }

    /// <summary>
    /// The skill context the AI reads when planning queries: the generic base skill followed by
    /// every skill for the selected boards. Unknown boards simply get the generic skill.
    /// </summary>
    public static string Resolve(IEnumerable<string>? boards)
    {
        var selected = (boards ?? []).Select(board => (board ?? "").Trim()).Where(board => board.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var parts = new List<string>();
        foreach (var skill in Current)
        {
            // Generic (no boards) first, then board skills in the order the boards were chosen.
            if (skill.Boards.Count == 0)
            {
                parts.Add($"### Skill: {skill.Label} (all boards)\n{skill.Guidance.Trim()}");
                continue;
            }
            if (!selected.Any(board => skill.AppliesTo(board))) continue;
            parts.Add($"### Skill: {skill.Label} ({string.Join(", ", skill.Boards)})\n{skill.Guidance.Trim()}");
        }
        return string.Join("\n\n", parts);
    }

    /// <summary>Names of the skills active for the given boards, for logging and UI.</summary>
    public static IReadOnlyList<string> ResolveNames(IEnumerable<string>? boards)
    {
        var selected = (boards ?? []).Select(board => (board ?? "").Trim()).Where(board => board.Length > 0).ToList();
        var names = new List<string>();
        foreach (var skill in Current)
        {
            if (skill.Boards.Count == 0) names.Add(skill.Name);
            else if (selected.Any(board => skill.AppliesTo(board))) names.Add(skill.Name);
        }
        return names;
    }

    /// <summary>
    /// Appends lessons the AI learned from finished scans to the generic search skill
    /// (<c>search-skills/generic.md</c>), deduplicated and capped, same as the ATS library does.
    /// Returns how many lessons were added.
    /// </summary>
    public static int AppendGenericLessons(IReadOnlyList<string>? lessons, int maxLearned = 40)
    {
        if (lessons is null || lessons.Count == 0) return 0;
        var directory = DataDirectory;
        if (string.IsNullOrWhiteSpace(directory)) return 0;
        var added = 0;
        lock (Gate)
        {
            try
            {
                var folder = Path.Combine(directory, "search-skills");
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, "generic.md");
                var text = File.Exists(path)
                    ? File.ReadAllText(path)
                    : Defaults().FirstOrDefault(skill => skill.Name == "generic") is { } generic
                        ? ToSkillMarkdown(generic)
                        : "";
                if (text.Length == 0) return 0;

                var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in text.Split('\n'))
                {
                    var trimmed = line.Trim().TrimStart('-', '*').Trim();
                    if (trimmed.Length > 0) existing.Add(trimmed);
                }

                var pending = new List<string>();
                foreach (var raw in lessons)
                {
                    var lesson = Regex.Replace((raw ?? "").Trim(), @"\s+", " ");
                    if (lesson.Length < 8 || lesson.Length > 240) continue;
                    if (lesson.StartsWith("---", StringComparison.Ordinal)) continue;
                    if (existing.Contains(lesson) || pending.Contains(lesson, StringComparer.OrdinalIgnoreCase)) continue;
                    pending.Add(lesson);
                }
                if (pending.Count == 0) return 0;

                var builder = new StringBuilder(text.TrimEnd());
                var hadSection = builder.ToString().Contains("## Learned lessons", StringComparison.OrdinalIgnoreCase);
                if (!hadSection)
                {
                    builder.AppendLine();
                    builder.AppendLine();
                    builder.AppendLine("## Learned lessons");
                }
                else
                {
                    builder.AppendLine();
                }
                var learnedCount = CountLearnedLines(builder.ToString());
                var room = Math.Max(0, maxLearned - learnedCount);
                foreach (var lesson in pending.Take(room))
                {
                    builder.AppendLine("- " + lesson);
                    added++;
                }
                if (added == 0) return 0;
                builder.AppendLine();
                File.WriteAllText(path, builder.ToString());
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return added;
            }
            finally
            {
                _skills = null;
                _stamp = 0;
            }
        }
        return added;
    }

    private static int CountLearnedLines(string text)
    {
        var index = text.IndexOf("## Learned lessons", StringComparison.OrdinalIgnoreCase);
        if (index < 0) return 0;
        return text[index..]
            .Split('\n')
            .Count(line => line.TrimStart().StartsWith("- ", StringComparison.Ordinal));
    }

    /// <summary>Writes a skill as markdown and refreshes the cached library.</summary>
    public static string? Save(SearchSkill skill)
    {
        var directory = DataDirectory;
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(skill.Name)) return null;
        var folder = Path.Combine(directory, "search-skills");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, skill.Name + ".md");
        File.WriteAllText(path, ToSkillMarkdown(skill));
        Invalidate();
        return path;
    }

    public static string ToSkillMarkdown(SearchSkill skill)
    {
        var builder = new StringBuilder();
        builder.AppendLine("---");
        builder.AppendLine($"name: {skill.Name}");
        builder.AppendLine($"label: {skill.Label}");
        builder.AppendLine($"boards: {string.Join(", ", skill.Boards)}");
        builder.AppendLine("---");
        builder.AppendLine();
        builder.AppendLine(skill.Guidance.Trim());
        builder.AppendLine();
        return builder.ToString();
    }

    public static SearchSkill? ParseFile(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').TrimStart('\uFEFF');
        if (!normalized.StartsWith("---", StringComparison.Ordinal)) return null;
        var lines = normalized.Split('\n');
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var index = 1;
        for (; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.Trim() == "---") { index++; break; }
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var rawValue = line[(colon + 1)..].Trim().Trim('"');
            if (key.Length > 0) fields[key] = rawValue;
        }
        if (!fields.TryGetValue("name", out var name) || string.IsNullOrWhiteSpace(name)) return null;
        var boards = Split(fields.GetValueOrDefault("boards"));
        if (boards.Length == 0 && !string.Equals(name.Trim(), "generic", StringComparison.OrdinalIgnoreCase)) return null;
        var body = index < lines.Length ? string.Join('\n', lines[index..]).Trim() : "";
        if (body.Length == 0) return null;
        var label = fields.GetValueOrDefault("label") is { Length: > 0 } value ? value : name.Trim();
        return new SearchSkill(name.Trim().ToLowerInvariant(), label, boards, body);
    }

    private static IReadOnlyList<SearchSkill> Load(string? dataDirectory)
    {
        var skills = Defaults().ToList();
        if (string.IsNullOrWhiteSpace(dataDirectory)) return skills;
        var folder = Path.Combine(dataDirectory, "search-skills");
        try
        {
            Directory.CreateDirectory(folder);
            foreach (var skill in skills)
            {
                var path = Path.Combine(folder, skill.Name + ".md");
                if (!File.Exists(path)) File.WriteAllText(path, ToSkillMarkdown(skill));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return skills;
        }
        foreach (var file in Directory.GetFiles(folder, "*.md", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var parsed = ParseFile(File.ReadAllText(file));
                if (parsed is null) continue;
                var index = skills.FindIndex(existing => string.Equals(existing.Name, parsed.Name, StringComparison.OrdinalIgnoreCase));
                if (index >= 0) skills[index] = parsed;
                else skills.Add(parsed);
            }
            catch (IOException)
            {
                // A broken or unreadable skill file must not stop scans.
            }
        }
        return skills;
    }

    private static string[] Split(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        return value.Split([',', '|', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static long FolderStamp(string? dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory)) return 0;
        var folder = Path.Combine(dataDirectory, "search-skills");
        try
        {
            if (!Directory.Exists(folder)) return 0;
            var stamp = Directory.GetLastWriteTimeUtc(folder).Ticks;
            foreach (var file in Directory.GetFiles(folder, "*.md", SearchOption.TopDirectoryOnly))
                stamp ^= File.GetLastWriteTimeUtc(file).Ticks + file.Length;
            return stamp;
        }
        catch (IOException)
        {
            return 0;
        }
        catch (UnauthorizedAccessException)
        {
            return 0;
        }
    }

    public static IReadOnlyList<SearchSkill> Defaults() =>
    [
        new("generic", "Generic job search", [],
            "How to turn candidate keywords into JobSpy search terms:\n" +
            "Every query is sent to the JobSpy MCP server, which searches these boards: LinkedIn, Indeed, Glassdoor, ZipRecruiter, Bayt, Naukri, BDJobs, HelloWork and Seek.\n" +
            "Start from the candidate's own keywords verbatim, then add wording variants that postings actually use.\n" +
            "Search phrases are 1-4 words matched against title and description, never sentences, boolean expressions, or lists.\n" +
            "Add the local-language job title for the target country (German: Entwickler, Softwareentwickler, Ingenieur, KI; Dutch: Ontwikkelaar; French: Développeur).\n" +
            "Combine a technology keyword with a role word (\"C# Entwickler\", \"AI Engineer\") and pair keywords that commonly appear together (\"C# .NET\").\n" +
            "Use the CV to add the strongest skills that the keywords do not mention, paired with the first keyword.\n" +
            "Skip skills the CV does not contain, company names, salaries, locations, and single letters.\n" +
            "Keep the list tight: a few high-signal queries find more useful postings than many near-duplicates."),
        new("linkedin", "LinkedIn (via JobSpy)", ["linkedin"],
            "LinkedIn matches the query against the job title and description.\n" +
            "German titles on LinkedIn usually use \"(m/w/d)\" or \"(all genders)\" suffixes; the plain role word still matches.\n" +
            "LinkedIn rate-limits aggressive paging (HTTP 429); prefer fewer, broader terms with a larger results_wanted and let detail fetches come from the cached search.\n" +
            "English titles are common even for German jobs, so include both English and German variants."),
        new("indeed", "Indeed (via JobSpy)", ["indeed"],
            "Indeed accepts a country code and matches keywords anywhere in the posting, so broad technology queries work well.\n" +
            "Indeed sometimes lists jobs already expired or reposted; treat repeated postings as the same role.\n" +
            "Local-language queries return the German-market listings most reliably."),
        new("glassdoor", "Glassdoor (via JobSpy)", ["glassdoor"],
            "Glassdoor needs the matching country code (country_indeed) to pick the right country site.\n" +
            "It matches keywords across the description, so broad technology queries work; English titles dominate.\n" +
            "Glassdoor blocks direct requests often; expect gaps and retry on a later scan."),
        new("zip_recruiter", "ZipRecruiter (via JobSpy)", ["zip_recruiter"],
            "ZipRecruiter is strongest in the United States; use it for US locations.\n" +
            "Keywords match title and description; broad technology queries return the most results."),
        new("regional", "Regional JobSpy boards", ["bayt", "naukri", "bdjobs", "hellowork", "seek"],
            "Regional JobSpy boards cover specific markets: Bayt (Middle East), Naukri (India), BDJobs (Bangladesh), HelloWork (France), Seek (Australia/New Zealand).\n" +
            "Match the search language to the board's market and keep the location set to that country."),
    ];
}
