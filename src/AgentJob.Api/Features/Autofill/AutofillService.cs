using AgentJob.Api.Data;
using AgentJob.Api.Features.Applications;
using AgentJob.Api.Features.Candidate;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Settings;
using Microsoft.EntityFrameworkCore;

namespace AgentJob.Api.Features.Autofill;

/// <summary>Field type hint for the browser extension, mirroring HTML input kinds.</summary>
public sealed record AutofillFieldSchema(string Key, string Type, string Label);

/// <summary>Resume attached to the most recently updated workspace that has a CV file.</summary>
public sealed record AutofillResumeInfo(bool Available, Guid? WorkspaceId, string FileName, string MimeType);

public sealed record AutofillResumeFileDto(bool Available, Guid? WorkspaceId, string FileName, string MimeType, string DataBase64);

public sealed record AutofillConfigDto(
    IReadOnlyDictionary<string, string> Profile,
    IReadOnlyDictionary<string, string[]> FieldPatterns,
    IReadOnlyDictionary<string, string[]> OptionSynonyms,
    IReadOnlyDictionary<string, AutofillFieldSchema> Schema,
    bool DeclineSelfId,
    bool AiEnabled,
    AutofillResumeInfo Resume);

/// <summary>
/// Feeds the AgentJob browser extension: candidate facts, label vocabulary, option synonyms and the workspace CV file.
/// The extension matches fields locally; the API never drives the browser.
/// </summary>
public sealed class AutofillService(
    IDbContextFactory<AgentJobDb> dbFactory,
    SettingsService settings,
    TimeProvider time,
    StoragePaths paths)
{
    private static readonly Dictionary<string, string> SchemaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["firstName"] = "text",
        ["lastName"] = "text",
        ["fullName"] = "text",
        ["email"] = "email",
        ["phone"] = "tel",
        ["address"] = "text",
        ["postalCode"] = "text",
        ["city"] = "text",
        ["country"] = "text",
        ["linkedin"] = "url",
        ["github"] = "url",
        ["website"] = "url",
        ["salary"] = "number",
        ["noticePeriod"] = "text",
        ["availability"] = "text",
        ["workAuthorization"] = "text",
        ["languages"] = "text",
        ["coverLetter"] = "textarea",
    };

    private static readonly Dictionary<string, string> SchemaLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["firstName"] = "First name",
        ["lastName"] = "Last name",
        ["fullName"] = "Full name",
        ["email"] = "Email",
        ["phone"] = "Phone",
        ["address"] = "Street address",
        ["postalCode"] = "Postal code",
        ["city"] = "City",
        ["country"] = "Country",
        ["linkedin"] = "LinkedIn",
        ["github"] = "GitHub URL",
        ["website"] = "Website",
        ["salary"] = "Salary expectation",
        ["noticePeriod"] = "Notice period",
        ["availability"] = "Availability",
        ["workAuthorization"] = "Work authorization",
        ["languages"] = "Languages",
        ["coverLetter"] = "Cover letter",
    };

    /// <summary>Yes/no synonyms used when a select or radio group asks a boolean question.</summary>
    private static readonly Dictionary<string, string[]> BuiltInOptionSynonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["yes"] = ["yes", "ja", "j", "oui", "si", "sí", "true", "y", "1", "i do", "i have", "agree", "i agree", "accept", "akkoord", "ik ga akkoord", "einverstanden", "zustimmen", "zustimmung"],
        ["no"] = ["no", "nein", "nee", "n", "non", "false", "0", "i do not", "do not", "disagree", "niet akkoord", "geen", "ablehnen", "nicht einverstanden"],
        ["decline"] = [.. ApplicationFormMapper.DeclineLabels],
    };

    public async Task<AutofillConfigDto> GetConfigAsync(CancellationToken cancellationToken = default)
    {
        var current = await settings.GetAsync(cancellationToken);
        var dictionary = FormAutofillDictionary.FromJson(current.AutofillFieldPatternsJson, current.AutofillOptionSynonymsJson);

        var profile = await new CandidateService(dbFactory, time).GetAsync(cancellationToken);
        var facts = BuildFacts(profile);

        var fieldPatterns = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fact, phrases) in ApplicationFormMapper.ConceptPatterns)
        {
            var merged = phrases.Concat(dictionary.PhrasesFor(fact))
                .Select(phrase => phrase.Trim().ToLowerInvariant())
                .Where(phrase => phrase.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            fieldPatterns[fact] = merged;
        }
        foreach (var pair in dictionary.FieldPatterns)
        {
            if (fieldPatterns.ContainsKey(pair.Key)) continue;
            var phrases = pair.Value.Select(v => v.Trim().ToLowerInvariant()).Where(v => v.Length > 0).Distinct().ToArray();
            if (phrases.Length > 0) fieldPatterns[pair.Key] = phrases;
        }

        var optionSynonyms = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in BuiltInOptionSynonyms)
            optionSynonyms[pair.Key] = pair.Value;
        foreach (var pair in dictionary.OptionSynonyms)
            optionSynonyms[pair.Key] = pair.Value.Select(v => v.Trim().ToLowerInvariant()).Where(v => v.Length > 0).Distinct().ToArray();

        var schema = new Dictionary<string, AutofillFieldSchema>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fact, _) in ApplicationFormMapper.ConceptPatterns)
        {
            var type = SchemaTypes.TryGetValue(fact, out var value) ? value : "text";
            var label = SchemaLabels.TryGetValue(fact, out var text) ? text : fact;
            schema[fact] = new AutofillFieldSchema(fact, type, label);
        }

        var resume = await ResolveResumeAsync(cancellationToken);
        var resumeInfo = resume is null
            ? new AutofillResumeInfo(false, null, "", "")
            : new AutofillResumeInfo(true, resume.Value.WorkspaceId, resume.Value.FileName, resume.Value.MimeType);

        return new AutofillConfigDto(
            facts,
            fieldPatterns,
            optionSynonyms,
            schema,
            DeclineSelfId: true,
            AiEnabled: current.AiEnabled,
            Resume: resumeInfo);
    }

    public async Task<AutofillResumeFileDto> GetResumeFileAsync(CancellationToken cancellationToken = default)
    {
        var resume = await ResolveResumeAsync(cancellationToken);
        if (resume is null) return new AutofillResumeFileDto(false, null, "", "", "");
        try
        {
            var bytes = await File.ReadAllBytesAsync(resume.Value.Path, cancellationToken);
            return new AutofillResumeFileDto(
                true,
                resume.Value.WorkspaceId,
                resume.Value.FileName,
                resume.Value.MimeType,
                Convert.ToBase64String(bytes));
        }
        catch (IOException)
        {
            return new AutofillResumeFileDto(false, null, "", "", "");
        }
    }

    private async Task<(Guid WorkspaceId, string Path, string FileName, string MimeType)?> ResolveResumeAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var workspaces = await db.Workspaces.AsNoTracking()
            .OrderByDescending(w => w.UpdatedAt)
            .ToListAsync(cancellationToken);
        foreach (var workspace in workspaces)
        {
            var path = ResolveCvPath(workspace);
            if (path is null) continue;
            var fileName = string.IsNullOrWhiteSpace(workspace.CvFileName)
                ? Path.GetFileName(path)
                : Path.GetFileName(workspace.CvFileName);
            if (string.IsNullOrWhiteSpace(fileName)) fileName = "resume.pdf";
            return (workspace.Id, path, fileName, MimeTypeFor(fileName));
        }
        return null;
    }

    private string? ResolveCvPath(Workspace workspace)
    {
        if (!string.IsNullOrWhiteSpace(workspace.CvFilePath) && File.Exists(workspace.CvFilePath)) return workspace.CvFilePath;
        var directory = Path.Combine(paths.CvDirectory, workspace.Id.ToString());
        if (!Directory.Exists(directory)) return null;
        return Directory.GetFiles(directory).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }

    private static string MimeTypeFor(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".doc" => "application/msword",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".odt" => "application/vnd.oasis.opendocument.text",
        ".rtf" => "application/rtf",
        ".txt" => "text/plain",
        ".md" => "text/markdown",
        _ => "application/octet-stream",
    };

    private static Dictionary<string, string> BuildFacts(CandidateProfileDto profile)
    {
        var fullName = $"{profile.FirstName} {profile.LastName}".Trim();
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["firstName"] = profile.FirstName,
            ["lastName"] = profile.LastName,
            ["fullName"] = fullName,
            ["email"] = profile.Email,
            ["phone"] = profile.Phone,
            ["address"] = profile.Address,
            ["postalCode"] = profile.PostalCode,
            ["city"] = profile.City,
            ["country"] = profile.Country,
            ["linkedin"] = profile.LinkedInUrl,
            ["github"] = profile.GitHubUrl,
            ["website"] = profile.Website,
            ["salary"] = profile.SalaryExpectation,
            ["noticePeriod"] = profile.NoticePeriod,
            ["availability"] = string.IsNullOrWhiteSpace(profile.Availability) ? profile.NoticePeriod : profile.Availability,
            ["workAuthorization"] = profile.WorkAuthorization,
            ["languages"] = profile.Languages,
            ["coverLetter"] = "",
        };
    }
}
