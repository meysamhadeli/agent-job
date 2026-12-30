using AgentJob.Api.Features.Cv;
using AgentJob.Api.Features.Workspaces;

namespace AgentJob.Api.Features.Scans;

/// <summary>
/// Deterministic fallback for the workspace "describe the job you want" and "describe what you
/// don't want" boxes: one short paragraph assembled from the profile, the CV skills and the
/// search location, used when the AI assistant is disabled or its reply is unusable.
/// </summary>
public static class SearchBriefDraft
{
    public static string Want(SearchProfile profile, SourceOptions options, string? cvText, string location)
    {
        var roles = (profile.Roles.Count > 0 ? profile.Roles : options.Terms)
            .Select(role => role.Trim())
            .Where(role => role.Length > 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(2)
            .ToList();
        var seniority = profile.Seniority switch
        {
            "intern" => "Internship",
            "junior" => "Junior",
            "mid" => "Mid-level",
            "senior" => "Senior",
            "lead" => "Lead",
            _ => "",
        };
        var head = string.Join(' ', new[] { seniority, string.Join(" or ", roles) }.Where(part => part.Length > 0));
        var skills = ProfileSkills(profile, cvText);
        var modes = Modes(profile.WorkModes);
        var place = location.Trim() is { Length: > 0 } city ? "in " + city : "";

        var segments = new List<string>();
        if (head.Length > 0) segments.Add(head);
        if (skills.Count > 0) segments.Add("using " + string.Join(", ", skills));
        var modeText = string.Join(" ", new[] { modes, place }.Where(part => part.Length > 0));
        if (modeText.Length > 0) segments.Add(modeText);
        if (profile.MinSalary is > 0) segments.Add($"from {profile.MinSalary:0} {profile.Currency}".Trim());
        if (segments.Count == 0) return "";
        var text = string.Join(", ", segments);
        return char.ToUpperInvariant(text[0]) + text[1..] + ".";
    }

    public static string Exclude(SearchProfile profile, SourceOptions options, string? cvText, string location)
    {
        var items = new List<string>();
        var roles = (profile.Roles.Count > 0 ? profile.Roles : options.Terms)
            .Select(role => role.Trim())
            .Where(role => role.Length > 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(2)
            .ToList();
        if (roles.Count > 0) items.Add("No roles outside " + string.Join(" or ", roles));
        switch (profile.Seniority)
        {
            case "senior" or "lead":
                items.Add("no junior or internship roles");
                break;
            case "intern":
                items.Add("no senior roles");
                break;
            case "junior" or "mid":
                items.Add("no lead or architect roles");
                break;
        }
        if (profile.WorkModes.Count > 0 && !profile.WorkModes.Contains("onsite", StringComparer.OrdinalIgnoreCase))
            items.Add("no on-site only jobs");
        if (profile.WorkModes.Count > 0 && !profile.WorkModes.Contains("remote", StringComparer.OrdinalIgnoreCase))
            items.Add("no fully remote jobs");
        var skills = ProfileSkills(profile, cvText);
        if (skills.Count > 0) items.Add("no roles limited to stacks outside " + string.Join(", ", skills.Take(3)));
        if (items.Count == 0) return "";
        var text = string.Join(", ", items);
        return char.ToUpperInvariant(text[0]) + text[1..] + ".";
    }

    private static List<string> ProfileSkills(SearchProfile profile, string? cvText)
    {
        var fromCv = string.IsNullOrWhiteSpace(cvText) ? [] : CvTextExtractor.SuggestSkills(cvText);
        return profile.Skills.Concat(fromCv)
            .Select(skill => skill.Trim())
            .Where(skill => skill.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();
    }

    private static string Modes(IReadOnlyList<string> workModes)
    {
        var labels = new List<string>();
        if (workModes.Contains("remote", StringComparer.OrdinalIgnoreCase)) labels.Add("remote");
        if (workModes.Contains("hybrid", StringComparer.OrdinalIgnoreCase)) labels.Add("hybrid");
        if (workModes.Contains("onsite", StringComparer.OrdinalIgnoreCase)) labels.Add("on-site");
        if (labels.Count == 0 || labels.Count >= 3) return "";
        return labels.Count == 1 ? labels[0] : labels[0] + " or " + labels[1];
    }
}
