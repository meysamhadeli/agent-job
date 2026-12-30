using System.Text.RegularExpressions;
using AgentJob.Api.Data;

namespace AgentJob.Api.Features.Workspaces;

/// <summary>
/// The resume text that AI prompts, search planning and scoring may read: the pasted text
/// resume (<see cref="Workspace.ResumeText"/>) only. The uploaded file's extracted text
/// (<see cref="Workspace.CvText"/>) stays on the server for previews and is never sent to an AI
/// model; the PDF itself is only attached to application forms through the extension.
/// </summary>
public static class WorkspaceResume
{
    /// <summary>Length cap for the pasted text resume.</summary>
    public const int MaxLength = 40000;

    /// <summary>Headline area of the resume that names the level ("Senior Software Engineer").</summary>
    private const int HeadlineChars = 1500;

    private static readonly (string Pattern, string Level)[] SeniorityPatterns =
    [
        (@"(?<![a-z0-9])(principal|staff|director|head\s+of)(?![a-z0-9])", "lead"),
        (@"(?<![a-z0-9])(team\s+lead|tech\s+lead|technical\s+lead)(?![a-z0-9])", "lead"),
        (@"(?<![a-z0-9])lead\s+(software|backend|frontend|full[\s-]?stack|platform|cloud|data|ai|devops|engineering|developer|engineer)", "lead"),
        (@"(?<![a-z0-9])(senior|sr\.?)(?![a-z0-9])", "senior"),
        (@"(?<![a-z0-9])(junior|jr\.?|entry[\s-]?level)(?![a-z0-9])", "junior"),
        (@"(?<![a-z0-9])(intern|internship|trainee|werkstudent\w*|praktikum|azubi)(?![a-z0-9])", "intern"),
    ];

    public static string ForAi(Workspace? workspace) => Clean(workspace?.ResumeText);

    public static string Clean(string? text)
    {
        var value = (text ?? "").Trim();
        return value.Length > MaxLength ? value[..MaxLength] : value;
    }

    /// <summary>
    /// Reads the seniority level out of the pasted resume text when the profile does not set one:
    /// a level word in the headline area first ("Senior Software Engineer"), otherwise the years
    /// of experience it states. Returns an empty string when the text says neither.
    /// </summary>
    public static string SuggestSeniority(string? resumeText)
    {
        var text = Clean(resumeText);
        if (text.Length == 0) return "";
        var head = text.Length > HeadlineChars ? text[..HeadlineChars] : text;
        foreach (var (pattern, level) in SeniorityPatterns)
            if (Regex.IsMatch(head, pattern, RegexOptions.IgnoreCase))
                return level;
        var years = 0;
        foreach (Match match in Regex.Matches(head, @"(?<!\d)(\d{1,2})\s*\+?\s*years?", RegexOptions.IgnoreCase))
            if (int.TryParse(match.Groups[1].Value, out var parsed) && parsed > years) years = parsed;
        return years switch
        {
            >= 8 => "senior",
            >= 4 => "mid",
            >= 2 => "junior",
            >= 1 => "intern",
            _ => "",
        };
    }
}
