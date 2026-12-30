using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Workspaces;

namespace AgentJob.Api.Features.CoverLetters;

/// <summary>
/// Writes a cover letter draft from the workspace profile, CV text and listing facts.
/// It only uses facts the user already supplied, so the draft never invents experience.
/// Language and tone come from the workspace profile's cover letter settings.
/// </summary>
public static partial class CoverLetterGenerator
{
    private static readonly string[] GermanHints =
    [
        "entwickler", "softwareentwickler", "bewerbung", "erfahrung", "kenntnisse", "aufgaben",
        "wir suchen", "stellenangebot", "anstellung", "vollzeit", "m/w/d",
    ];

    private static readonly string[] EnglishHints =
    [
        " the ", " and ", " with ", " we ", " you ", " our ", " build ", " develop ", " experience ",
    ];

    public static string Generate(
        Listing listing,
        Workspace workspace,
        SearchProfile profile,
        string cvText,
        DateOnly today)
    {
        var german = ResolveGerman(profile, listing);
        var tone = string.IsNullOrWhiteSpace(profile.CoverLetterTone) ? "professional" : profile.CoverLetterTone;

        var title = Clean(listing.Title, german ? "die ausgeschriebene Stelle" : "the advertised role");
        var companyRaw = Clean(listing.Company, "");
        var company = companyRaw.Length > 0 ? companyRaw : (german ? "Ihr Team" : "your team");
        var salutation = german
            ? (companyRaw.Length > 0 ? $"Sehr geehrte Damen und Herren bei {companyRaw}," : "Sehr geehrte Damen und Herren,")
            : (companyRaw.Length > 0 ? $"Dear {companyRaw} Hiring Team," : "Dear Hiring Team,");
        var location = Clean(listing.Location, "");
        var description = listing.Description ?? "";
        var posting = string.Join(' ', listing.Title, listing.Company, listing.Location, description);

        var matchedSkills = profile.Skills
            .Where(skill => !string.IsNullOrWhiteSpace(skill) && posting.Contains(skill, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToList();
        if (matchedSkills.Count == 0) matchedSkills = profile.Skills.Take(5).ToList();
        var skillsText = JoinNatural(matchedSkills, german);

        var roles = profile.Roles.Where(role => !string.IsNullOrWhiteSpace(role)).Take(3).ToList();
        var roleText = JoinNatural(roles, german);

        var name = ExtractName(cvText);
        var builder = new StringBuilder();
        builder.AppendLine(today.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture));
        builder.AppendLine();
        builder.AppendLine(salutation);
        builder.AppendLine();

        if (german)
        {
            builder.AppendLine(
                $"hiermit bewerbe ich mich um die Position als {title}" +
                (location.Length > 0 ? $" in {location}" : "") +
                $". Gerne möchte ich meine Erfahrung bei {company} einbringen.");
            if (skillsText.Length > 0)
            {
                builder.AppendLine();
                builder.AppendLine(
                    matchedSkills.Count > 0
                        ? $"Die Stelle setzt unter anderem {skillsText} voraus, was den Kern meines beruflichen Hintergrunds bildet."
                        : $"Mein Hintergrund umfasst {skillsText}, was inhaltlich zur Stelle passt.");
            }
            if (tone != "concise" && roleText.Length > 0)
            {
                builder.AppendLine();
                builder.AppendLine($"Ich suche eine Position als {roleText}, und die beschriebenen Aufgaben passen genau zu dieser Ausrichtung.");
            }
            if (tone != "concise" && profile.WorkModes.Count > 0)
            {
                var modes = JoinNatural(profile.WorkModes.Select(mode => mode switch
                {
                    "remote" => "Homeoffice",
                    "hybrid" => "hybrides Arbeiten",
                    "onsite" => "Arbeit vor Ort",
                    _ => mode,
                }).ToList(), true);
                builder.AppendLine();
                builder.AppendLine($"Ich bin offen für {modes} und passe mich gerne an die Arbeitsweise von {company} an.");
            }
            if (!string.IsNullOrWhiteSpace(cvText))
            {
                builder.AppendLine();
                builder.AppendLine("Meinen vollständigen beruflichen Werdegang finden Sie im beigefügten Lebenslauf.");
            }
            builder.AppendLine();
            builder.AppendLine(tone == "friendly"
                ? "Über ein persönliches Gespräch würde ich mich sehr freuen. Vielen Dank für Ihre Zeit."
                : "Gerne erläutere ich meine Erfahrung in einem persönlichen Gespräch. Vielen Dank für Ihre Aufmerksamkeit.");
            builder.AppendLine();
            builder.AppendLine("Mit freundlichen Grüßen");
        }
        else
        {
            if (tone == "friendly")
            {
                builder.AppendLine(
                    $"I'm excited to apply for the {title} position" +
                    (location.Length > 0 ? $" in {location}" : "") +
                    $". I'd love to bring my experience to {company}.");
            }
            else
            {
                builder.AppendLine(
                    $"I am writing to apply for the {title} position" +
                    (location.Length > 0 ? $" in {location}" : "") +
                    $". I would welcome the opportunity to bring my experience to {company}.");
            }
            if (skillsText.Length > 0)
            {
                builder.AppendLine();
                builder.AppendLine(
                    matchedSkills.Count > 0
                        ? $"The posting calls for skills such as {skillsText}, which are central to my background."
                        : $"My background covers {skillsText}, which matches the focus of this role.");
            }
            if (tone != "concise" && roleText.Length > 0)
            {
                builder.AppendLine();
                builder.AppendLine($"I am targeting {roleText} roles, and the responsibilities described for this position line up with that direction.");
            }
            if (tone != "concise" && profile.WorkModes.Count > 0)
            {
                var modes = JoinNatural(profile.WorkModes.Select(mode => mode switch
                {
                    "remote" => "remote work",
                    "hybrid" => "hybrid work",
                    "onsite" => "on-site work",
                    _ => mode,
                }).ToList(), false);
                builder.AppendLine();
                builder.AppendLine($"I am open to {modes}, so I can adapt to the way {company} works.");
            }
            if (!string.IsNullOrWhiteSpace(cvText))
            {
                builder.AppendLine();
                builder.AppendLine("My attached CV gives the full picture of my experience and the results I have delivered.");
            }
            builder.AppendLine();
            builder.AppendLine(tone == "friendly"
                ? "I would love to chat about the role and answer any questions. Thanks so much for your time!"
                : "I would be glad to discuss the role and answer any questions at your convenience. Thank you for your time and consideration.");
            builder.AppendLine();
            builder.AppendLine(tone == "friendly" ? "Best regards," : "Sincerely,");
        }
        if (name.Length > 0) builder.AppendLine(name);

        return builder.ToString().TrimEnd() + Environment.NewLine;
    }

    /// <summary>True when the deterministic letter is written in German.</summary>
    public static bool ResolveGerman(SearchProfile profile, Listing listing)
    {
        var explicitLanguage = (profile.CoverLetterLanguage ?? "").Trim().ToLowerInvariant();
        if (explicitLanguage == "de") return true;
        if (explicitLanguage == "en") return false;
        var title = (listing.Title ?? "").ToLowerInvariant();
        var text = (listing.Description ?? "").ToLowerInvariant();
        var posting = title + " " + text;
        if (GermanHints.Any(hint => posting.Contains(hint, StringComparison.Ordinal))) return true;
        if (EnglishHints.Any(hint => posting.Contains(hint, StringComparison.Ordinal))) return false;
        var country = (profile.Country ?? "").Trim().ToUpperInvariant();
        if (country is "DE" or "AT" or "CH") return true;
        return profile.Locations.Any(location => location.Contains("Germany", StringComparison.OrdinalIgnoreCase) ||
                                                 location.Contains("Deutschland", StringComparison.OrdinalIgnoreCase));
    }

    private static string Clean(string? value, string fallback)
    {
        var trimmed = (value ?? "").Trim();
        return trimmed.Length == 0 ? fallback : trimmed;
    }

    private static string JoinNatural(IReadOnlyList<string> values, bool german)
    {
        if (values.Count == 0) return "";
        if (values.Count == 1) return values[0];
        if (values.Count == 2) return german ? $"{values[0]} und {values[1]}" : $"{values[0]} and {values[1]}";
        var head = string.Join(", ", values.Take(values.Count - 1));
        return $"{head}{(german ? " und " : ", and ")}{values[^1]}";
    }

    private static string ExtractName(string cvText)
    {
        if (string.IsNullOrWhiteSpace(cvText)) return "";
        var lines = cvText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines.Take(10))
        {
            if (line.Length is < 2 or > 60) continue;
            if (line.Contains('@') || line.Any(char.IsDigit)) continue;
            if (NameLine().IsMatch(line)) return line;
        }
        return "";
    }

    [GeneratedRegex(@"^[\p{L}][\p{L}'’.\-]+(?:\s+[\p{L}][\p{L}'’.\-]+){1,3}$")]
    private static partial Regex NameLine();
}
