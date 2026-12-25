using System.Text;
using System.Text.RegularExpressions;

namespace AgentJob.Api.Features.Applications;

/// <summary>
/// Per-ATS hints that steer the generic browser automation: the direct apply path, submit
/// button wording, confirmation URL patterns, honeypot fields to leave untouched and short
/// guidance notes. Built-in playbooks can be overridden by markdown files placed in the
/// <c>ats-playbooks</c> folder under the app data directory.
/// </summary>
public sealed record AtsPlaybook(
    string Name,
    string Label,
    IReadOnlyList<string> Hosts,
    string ApplyPath,
    bool NeedsAccount,
    IReadOnlyList<string> SubmitLabels,
    IReadOnlyList<string> ConfirmationUrlPatterns,
    IReadOnlyList<string> SkipFieldPatterns,
    string Guidance,
    IReadOnlyList<string>? SkipFieldTypes = null)
{
    public bool MatchesHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        foreach (var known in Hosts)
        {
            var suffix = known.Trim().TrimStart('.').ToLowerInvariant();
            if (suffix.Length == 0) continue;
            var current = host.ToLowerInvariant();
            if (current == suffix || current.EndsWith("." + suffix, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public bool MatchesGuidance(string url)
    {
        foreach (var pattern in ConfirmationUrlPatterns)
        {
            if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(url)) continue;
            if (url.Contains(pattern, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public bool IsSkippedField(string label, string name)
    {
        var text = (label + " " + name).ToLowerInvariant();
        foreach (var pattern in SkipFieldPatterns)
        {
            if (string.IsNullOrWhiteSpace(pattern)) continue;
            if (text.Contains(pattern.ToLowerInvariant(), StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>True when the skill says this input type must be left for the user on this vendor.</summary>
    public bool SkipsFieldType(string type) =>
        SkipFieldTypes is { Count: > 0 } types && types.Any(item => string.Equals(item.Trim(), type, StringComparison.OrdinalIgnoreCase));

    /// <summary>True when the page is a login or registration wall for the given ATS.</summary>
    public bool IsAccountWall(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var lowered = url.ToLowerInvariant();
        if (lowered.Contains("/apply/authentication") || lowered.Contains("/sign-in") || lowered.Contains("/signin") ||
            lowered.Contains("/login") || lowered.Contains("/log-in") || lowered.Contains("/auth/") ||
            lowered.Contains("/authwall") ||
            lowered.Contains("/register") || lowered.Contains("/create-account") || lowered.Contains("/oauth"))
            return true;
        if (!NeedsAccount || string.IsNullOrWhiteSpace(ApplyPath)) return false;
        var path = ApplyPath.Trim();
        if (!path.StartsWith('/')) path = "/" + path;
        return lowered.Contains(path.TrimEnd('/').ToLowerInvariant());
    }

    /// <summary>Returns the direct apply URL derived from the listing page, when it differs from the current URL.</summary>
    public string? ApplyUrl(string? pageUrl)
    {
        if (string.IsNullOrWhiteSpace(ApplyPath) || string.IsNullOrWhiteSpace(pageUrl)) return null;
        if (!Uri.TryCreate(pageUrl.Trim(), UriKind.Absolute, out var uri)) return null;
        var path = ApplyPath.Trim();
        if (!path.StartsWith('/')) path = "/" + path;
        if (uri.AbsolutePath.Contains(path.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return null;
        var basePath = uri.AbsolutePath.TrimEnd('/');
        if (basePath.Length == 0) basePath = "";
        var combined = basePath + path;
        var query = string.IsNullOrWhiteSpace(uri.Query) ? "" : uri.Query;
        return $"{uri.Scheme}://{uri.Authority}{combined}{query}";
    }
}

public sealed class AtsPlaybookCatalog
{
    private readonly List<AtsPlaybook> _playbooks;

    public AtsPlaybookCatalog(IEnumerable<AtsPlaybook> playbooks)
    {
        _playbooks = playbooks.ToList();
    }

    public IReadOnlyList<AtsPlaybook> Playbooks => _playbooks;

    /// <summary>The generic base skill: form-filling knowledge shared by every site.</summary>
    public AtsPlaybook? Generic => _playbooks.FirstOrDefault(playbook => string.Equals(playbook.Name, "generic", StringComparison.OrdinalIgnoreCase));

    public AtsPlaybook? FindByVendor(string? vendor)
    {
        if (string.IsNullOrWhiteSpace(vendor)) return null;
        return _playbooks.FirstOrDefault(playbook => string.Equals(playbook.Name, vendor.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public AtsPlaybook? Resolve(string? url) => Resolve(url, null);

    public AtsPlaybook? Resolve(string? url, string? vendor)
    {
        if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            var host = uri.Host;
            var match = _playbooks.FirstOrDefault(playbook => playbook.MatchesHost(host));
            if (match is not null) return match;
        }
        return FindByVendor(vendor);
    }

    /// <summary>
    /// The skill actually used for an attempt: generic base rails and guidance merged with the vendor
    /// skill. Unknown sites get the generic skill, so every form benefits from shared knowledge.
    /// </summary>
    public AtsPlaybook Effective(AtsPlaybook? playbook)
    {
        var generic = Generic;
        if (playbook is not null && generic is not null && string.Equals(playbook.Name, "generic", StringComparison.OrdinalIgnoreCase))
            playbook = null;
        if (generic is null) return playbook ?? new AtsPlaybook("generic", "Generic form", [], "", false, [], [], [], "");
        if (playbook is null)
            return generic with { Name = "generic", Label = generic.Label };
        return playbook with
        {
            SubmitLabels = Merge(playbook.SubmitLabels, generic.SubmitLabels),
            ConfirmationUrlPatterns = Merge(playbook.ConfirmationUrlPatterns, generic.ConfirmationUrlPatterns),
            SkipFieldPatterns = Merge(playbook.SkipFieldPatterns, generic.SkipFieldPatterns),
            Guidance = Combine(playbook.Guidance, generic.Guidance),
            SkipFieldTypes = Merge(playbook.SkipFieldTypes ?? [], generic.SkipFieldTypes ?? []),
        };
    }

    private static List<string> Merge(IReadOnlyList<string> first, IReadOnlyList<string> second)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in first.Concat(second))
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            var trimmed = item.Trim();
            if (seen.Add(trimmed)) result.Add(trimmed);
        }
        return result;
    }

    private static string Combine(string vendor, string generic)
    {
        if (string.IsNullOrWhiteSpace(generic)) return vendor;
        if (string.IsNullOrWhiteSpace(vendor)) return generic;
        return vendor.Trim() + "\n\n" + generic.Trim();
    }

    public static AtsPlaybookCatalog Load(string? dataDirectory)
    {
        var playbooks = Defaults().ToList();
        if (string.IsNullOrWhiteSpace(dataDirectory)) return new AtsPlaybookCatalog(playbooks);
        var folder = Path.Combine(dataDirectory, "ats-playbooks");
        try
        {
            // Seed the built-in playbooks as markdown "skill" files so the vendor knowledge lives
            // on disk (editable by the user, readable by the AI) instead of only in compiled code.
            Directory.CreateDirectory(folder);
            foreach (var playbook in playbooks)
            {
                var path = Path.Combine(folder, playbook.Name + ".md");
                if (!File.Exists(path)) File.WriteAllText(path, ToSkillMarkdown(playbook));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new AtsPlaybookCatalog(playbooks);
        }
        foreach (var file in Directory.GetFiles(folder, "*.md", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var parsed = ParseFile(File.ReadAllText(file));
                if (parsed is null) continue;
                var index = playbooks.FindIndex(existing => string.Equals(existing.Name, parsed.Name, StringComparison.OrdinalIgnoreCase));
                if (index >= 0) playbooks[index] = parsed;
                else playbooks.Add(parsed);
            }
            catch (IOException)
            {
                // A broken or unreadable override must not stop applications.
            }
        }
        return new AtsPlaybookCatalog(playbooks);
    }

    /// <summary>Writes a playbook as a markdown skill file, replacing any existing file with the same name.</summary>
    public static string? Save(string? dataDirectory, AtsPlaybook playbook)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || string.IsNullOrWhiteSpace(playbook.Name)) return null;
        var folder = Path.Combine(dataDirectory, "ats-playbooks");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, playbook.Name + ".md");
        File.WriteAllText(path, ToSkillMarkdown(playbook));
        return path;
    }

    /// <summary>Serializes a playbook as a markdown skill file (front matter + guidance body).</summary>
    public static string ToSkillMarkdown(AtsPlaybook playbook)
    {
        var builder = new StringBuilder();
        builder.AppendLine("---");
        builder.AppendLine($"name: {playbook.Name}");
        builder.AppendLine($"label: {playbook.Label}");
        builder.AppendLine($"hosts: {string.Join(", ", playbook.Hosts)}");
        builder.AppendLine($"apply_path: {playbook.ApplyPath}");
        builder.AppendLine($"needs_account: {(playbook.NeedsAccount ? "true" : "false")}");
        builder.AppendLine($"submit_labels: {string.Join(", ", playbook.SubmitLabels)}");
        builder.AppendLine($"confirmation_url: {string.Join(", ", playbook.ConfirmationUrlPatterns)}");
        builder.AppendLine($"skip_fields: {string.Join(", ", playbook.SkipFieldPatterns)}");
        if (playbook.SkipFieldTypes is { Count: > 0 } skipTypes)
            builder.AppendLine($"skip_field_types: {string.Join(", ", skipTypes)}");
        builder.AppendLine("---");
        builder.AppendLine();
        builder.AppendLine(playbook.Guidance);
        builder.AppendLine();
        return builder.ToString();
    }

    /// <summary>Parses a markdown playbook with YAML-like front matter. Returns null when incomplete.</summary>
    public static AtsPlaybook? ParseFile(string text)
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
            var value = line[(colon + 1)..].Trim().Trim('"');
            if (key.Length > 0) fields[key] = value;
        }
        if (!fields.TryGetValue("name", out var name) || string.IsNullOrWhiteSpace(name)) return null;
        var hosts = Split(fields.GetValueOrDefault("hosts"));
        // Only the generic base skill is allowed to have no hosts: it applies everywhere.
        if (hosts.Length == 0 && !string.Equals(name.Trim(), "generic", StringComparison.OrdinalIgnoreCase)) return null;
        var body = index < lines.Length ? string.Join('\n', lines[index..]).Trim() : "";
        var skipTypes = Split(fields.GetValueOrDefault("skip_field_types"));
        return new AtsPlaybook(
            name.Trim().ToLowerInvariant(),
            fields.GetValueOrDefault("label") is { Length: > 0 } label ? label : name.Trim(),
            hosts,
            fields.GetValueOrDefault("apply_path") ?? "",
            bool.TryParse(fields.GetValueOrDefault("needs_account"), out var needs) && needs,
            Split(fields.GetValueOrDefault("submit_labels")),
            Split(fields.GetValueOrDefault("confirmation_url")),
            Split(fields.GetValueOrDefault("skip_fields")),
            body,
            skipTypes.Length == 0 ? null : skipTypes);
    }

    private static string[] Split(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        return value.Split([',', '|', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static IReadOnlyList<AtsPlaybook> Defaults() =>
    [
        new("generic", "Generic job application form", [], "", false,
            ["submit application", "apply", "bewerben", "absenden"],
            ["/thank", "/danke", "/success", "/confirmation", "/submitted", "/applied"],
            ["honeypot", "hpcsaf", "beecatcher", "nickname"],
            "Universal job application form knowledge (applies to every site):\n" +
            "Open the posting and click Apply / Online bewerben / Jetzt bewerben; if no form appears, try adding /apply or /application to the URL.\n" +
            "Dismiss cookie or consent banners first, because they overlay and block buttons.\n" +
            "Fill identity, contact, address, salary expectation, availability/notice period, and motivational text from the candidate facts only; never invent dates, numbers, or experience.\n" +
            "For choice fields pick an option label exactly as listed; answer yes/no only when the facts clearly support it.\n" +
            "Tick privacy/consent checkboxes; sites often keep submit disabled until consent and any CAPTCHA/Turnstile check resolve.\n" +
            "Attach the CV to the resume/CV/Lebenslauf upload; attach the cover letter only to a cover letter/Anschreiben field.\n" +
            "Never fill hidden honeypot fields (website, url, leave empty, nickname) and never answer protected demographic questions (gender, birth date, nationality, disability, religion, marital status, children).\n" +
            "Multi-step wizards: fill the step, click Next/Weiter/Continue until a submit button appears, then submit.\n" +
            "Submit wording varies (Submit application, Apply, Send, Absenden, Bewerben, Envoyer); confirmation pages usually contain thank you / danke / received / submitted / success.\n" +
            "CAPTCHA, Turnstile, or account walls are human handoffs: stop and notify instead of forcing clicks."),
        new("greenhouse", "Greenhouse", ["greenhouse.io"], "", false,
            ["submit application"], ["/confirmation"],
            ["honeypot"],
            "The form is usually inline on the posting. Resume upload has its own label; skip cloud-autofill options."),
        new("lever", "Lever", ["lever.co"], "/apply", false,
            ["submit application"], ["/thanks"],
            [],
            "Open the /apply path. Upload the resume first, then check the location typeahead. hCaptcha may appear.",
            ["radio", "checkbox"]),
        new("ashby", "Ashby", ["ashbyhq.com"], "/application", false,
            ["submit application"], ["/application/submitted", "/submitted"],
            [],
            "Use the dedicated resume field; Yes/No buttons and the consent checkbox need explicit clicks. Ashby rejects duplicate email addresses, so a second application at the same company may fail with an 'already applied' message."),
        new("workday", "Workday", ["myworkdayjobs.com", "workday.com"], "/apply", true,
            ["submit"], ["/jobTasks/completed/application", "/jobTasks/completed"],
            ["beecatcher"],
            "Per-company account required. Multi-step wizard: My Information, My Experience, Application Questions, Voluntary Disclosures, Review. Never fill the hidden beecatcher robot field."),
        new("personio", "Personio", ["personio.de", "personio.com"], "/apply", false,
            ["bewerbung senden", "bewerbung absenden"], ["/application/sent", "/apply/success"],
            [],
            "The posting page has a language switcher; the form lives on the /apply path. Submitting needs a Cloudflare Turnstile token: the 'Bewerbung senden' button stays disabled until Turnstile resolves and fails to load when the widget is blocked."),
        new("smartrecruiters", "SmartRecruiters", ["smartrecruiters.com"], "", false,
            ["submit application", "submit"], ["/thanks", "/apply/success", "/confirmation"],
            [],
            "The form can be inside a shadow root and span multiple steps; the phone country is a combobox; the last footer button submits."),
        new("workable", "Workable", ["workable.com"], "/apply", false,
            ["submit application", "submit"], ["/application/sent", "/thanks", "/applied"],
            [],
            "Dismiss the cookie banner. The CV input is nested; work authorization is a list; GDPR consent is a checkbox."),
        new("bamboohr", "BambooHR", ["bamboohr.com"], "", false,
            ["submit application", "submit"], ["/thank"],
            ["hpcsaf"],
            "Click Apply for This Job. A hidden honeypot field must stay empty; selects are custom widgets."),
        new("teamtailor", "Teamtailor", ["teamtailor.com"], "/applications/new", false,
            ["submit application", "send application"], ["/thanks", "/applications/sent"],
            [],
            "Question fields use candidate[answers_attributes] names; yes/no inputs respond to label clicks; phone country is a button."),
        new("breezy", "Breezy", ["breezy.hr"], "/apply", false,
            ["submit application", "send application"], ["/apply/submitted", "/submitted"],
            [],
            "Fields use short names such as cName and cEmail; the resume may be a link field; EEO offers an unspecified option."),
        new("recruitee", "Recruitee", ["recruitee.com"], "/c/new", false,
            ["submit application", "send"], ["/applied"],
            [],
            "Dismiss cookie banners; the phone country is a menu; a GDPR consent checkbox is required."),
        new("jobvite", "Jobvite", ["jobvite.com"], "", false,
            ["submit application", "submit"], ["/thank"],
            [],
            "Generic multi-field form; check for consent checkboxes before submitting."),
        new("icims", "iCIMS", ["icims.com"], "", true,
            ["submit", "next"], ["/completed", "/thank"],
            [],
            "An account is created on the Candidate Profile step; upload the CV first or filled fields can reset. Multi-step."),
        new("taleo", "Taleo", ["taleo.net"], "", true,
            ["submit", "save and continue"], ["/confirmation", "/thank"],
            [],
            "Account required; long multi-step flow; session timeouts are common."),
        new("successfactors", "SAP SuccessFactors", ["successfactors.com", "successfactors.eu"], "", true,
            ["submit", "continue"], ["/confirmation", "/thank"],
            [],
            "Account required; multi-step flow with review pages."),
        new("softgarden", "softgarden", ["softgarden.io", "softgarden.de"], "", true,
            ["bewerbung absenden", "bewerbung senden", "online bewerben"], ["/thank", "/sent", "/success", "/applysuccess"],
            [],
            "Click the Online bewerben / Apply link; the form opens on the company softgarden board. Address, CV and question fields are required."),
        new("join", "Join.com", ["join.com"], "/apply/authentication", false,
            ["apply", "submit application"], ["/apply/success", "/apply/sent", "/thank"],
            [],
            "The apply link leads to Join's application flow; sign-in or email verification may be required before the form appears."),
    ];
}

/// <summary>Builds submit-button regular expressions from the generic wording plus playbook labels.</summary>
public static class AtsPlaybookRegex
{
    public static Regex SubmitRegex(AtsPlaybook? playbook)
    {
        var pattern = @"(?<![a-z0-9])(submit application|submit my application|submit|send application|send my application|send|absenden|senden|abschicken|einreichen|übermitteln|uebermitteln|bewerbung absenden|bewerbung senden|bewerbung abschicken|bewerbung einreichen|bewerbung übermitteln|bewerben|envoyer|enviar)(?![a-z0-9])";
        if (playbook is null || playbook.SubmitLabels.Count == 0) return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
        var extras = playbook.SubmitLabels
            .Where(label => !string.IsNullOrWhiteSpace(label))
            .Select(label => Regex.Escape(label.Trim()));
        var combined = pattern[..^")(?![a-z0-9])".Length] + "|" + string.Join('|', extras) + ")(?![a-z0-9])";
        return new Regex(combined, RegexOptions.IgnoreCase | RegexOptions.Compiled);
    }
}
