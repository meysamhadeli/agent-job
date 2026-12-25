using System.Text;
using System.Text.RegularExpressions;

namespace AgentJob.Api.Features.Applications;

/// <summary>
/// Shared entry point to the ATS skill library stored as markdown files under
/// <c>App_Data/ats-playbooks</c>. Skills are knowledge, not code: the AI agent reads them as
/// prompt context and writes new or corrected ones after each application attempt, so the
/// library grows on its own and unknown vendor pages become known for future runs.
/// </summary>
public static class AtsSkills
{
    private static readonly object Gate = new();
    private static string? _dataDirectory;
    private static AtsPlaybookCatalog? _catalog;
    private static long _stamp;

    /// <summary>Points the library at the app data directory and seeds the built-in skills.</summary>
    public static void Configure(string? dataDirectory)
    {
        lock (Gate)
        {
            _dataDirectory = dataDirectory;
            _catalog = null;
            _stamp = 0;
        }
        _ = Current;
    }

    public static string? DataDirectory
    {
        get { lock (Gate) return _dataDirectory; }
    }

    /// <summary>Current skill library; reloaded automatically when skill files change on disk.</summary>
    public static AtsPlaybookCatalog Current
    {
        get
        {
            lock (Gate)
            {
                var stamp = FolderStamp(_dataDirectory);
                if (_catalog is null || stamp != _stamp)
                {
                    _catalog = AtsPlaybookCatalog.Load(_dataDirectory);
                    _stamp = stamp;
                }
                return _catalog;
            }
        }
    }

    public static void Invalidate()
    {
        lock (Gate)
        {
            _catalog = null;
            _stamp = 0;
        }
    }

    /// <summary>Writes a skill file and refreshes the cached library.</summary>
    public static string? Save(AtsPlaybook playbook)
    {
        var directory = DataDirectory;
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(playbook.Name)) return null;
        var path = AtsPlaybookCatalog.Save(directory, playbook);
        Invalidate();
        return path;
    }

    /// <summary>
    /// Appends universal lessons the AI learned to the generic base skill (file
    /// <c>ats-playbooks/generic.md</c>), so knowledge gained on one site helps every site.
    /// Deduplicates by text and caps the learned section so the file never grows unbounded.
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
                var folder = Path.Combine(directory, "ats-playbooks");
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, "generic.md");
                var text = File.Exists(path)
                    ? File.ReadAllText(path)
                    : AtsPlaybookCatalog.Defaults().FirstOrDefault(item => item.Name == "generic") is { } generic
                        ? AtsPlaybookCatalog.ToSkillMarkdown(generic)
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
                    // Existing learned lines are trimmed, so restart on a fresh line instead of
                    // gluing the new lesson onto the previous one.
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
                _catalog = null;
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

    /// <summary>
    /// Merges what the AI learned into the existing skill (or builds a new skill when the vendor
    /// was unknown). Existing facts are kept; new non-empty facts win; lists are unioned.
    /// </summary>
    public static AtsPlaybook Merge(AtsPlaybook? existing, AtsPlaybook learned, string observedHost)
    {
        var host = NormalizeHost(observedHost);
        var name = existing?.Name is { Length: > 0 } existingName
            ? existingName
            : learnName(learned.Name, host);
        var label = learned.Label.Length > 0 ? learned.Label : existing?.Label is { Length: > 0 } existingLabel ? existingLabel : name;
        var hosts = Union(existing?.Hosts ?? [], learned.Hosts, host.Length > 0 ? [RootHost(host)] : []);
        if (hosts.Count == 0 && host.Length > 0) hosts = [host];
        var skipTypes = Union(existing?.SkipFieldTypes ?? [], learned.SkipFieldTypes ?? []);
        return new AtsPlaybook(
            name,
            label,
            hosts,
            learned.ApplyPath.Length > 0 ? learned.ApplyPath : existing?.ApplyPath ?? "",
            (existing?.NeedsAccount ?? false) || learned.NeedsAccount,
            Union(existing?.SubmitLabels ?? [], learned.SubmitLabels),
            Union(existing?.ConfirmationUrlPatterns ?? [], learned.ConfirmationUrlPatterns),
            Union(existing?.SkipFieldPatterns ?? [], learned.SkipFieldPatterns),
            learned.Guidance.Length > 0 ? learned.Guidance : existing?.Guidance ?? "",
            skipTypes.Count == 0 ? null : skipTypes);

        static string learnName(string learnedName, string host)
        {
            var cleaned = SanitizeSlug(learnedName);
            return cleaned.Length > 0 ? cleaned : SlugFromHost(host);
        }
    }

    /// <summary>Lowercase filename-safe slug for a skill name, validated for the front matter.</summary>
    public static string SanitizeSlug(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var slug = Regex.Replace(value.Trim().ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
        return slug.Length > 48 ? slug[..48].Trim('-') : slug;
    }

    private static string NormalizeHost(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var host = value.Trim().ToLowerInvariant();
        if (Uri.TryCreate(host, UriKind.Absolute, out var uri)) host = uri.Host.ToLowerInvariant();
        return host.Trim('.');
    }

    /// <summary>Best-effort registrable host (last two labels) so subdomains match by suffix.</summary>
    private static string RootHost(string host)
    {
        var labels = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length <= 2) return host;
        return labels[^2] + "." + labels[^1];
    }

    private static string SlugFromHost(string host)
    {
        if (host.Length == 0) return "unknown";
        var labels = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var candidate = labels.Length >= 2 ? labels[^2] : labels[0];
        var slug = SanitizeSlug(candidate);
        return slug.Length > 0 ? slug : "unknown";
    }

    private static List<string> Union(params IReadOnlyList<string>[] lists)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var list in lists)
        {
            foreach (var raw in list)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                // Commas, pipes and newlines are the markdown front matter separators.
                var item = Regex.Replace(raw.Trim(), @"[,|\r\n]+", " ");
                if (item.Length > 80) item = item[..80].Trim();
                if (item.Length == 0 || !seen.Add(item)) continue;
                result.Add(item);
            }
        }
        return result;
    }

    private static long FolderStamp(string? dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory)) return 0;
        var folder = Path.Combine(dataDirectory, "ats-playbooks");
        try
        {
            if (!Directory.Exists(folder)) return 0;
            var stamp = Directory.GetLastWriteTimeUtc(folder).Ticks;
            foreach (var file in Directory.GetFiles(folder, "*.md", SearchOption.TopDirectoryOnly))
            {
                stamp ^= File.GetLastWriteTimeUtc(file).Ticks + file.Length;
            }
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
}
