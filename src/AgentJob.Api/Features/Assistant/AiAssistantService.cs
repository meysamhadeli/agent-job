using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Candidate;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Listings;
using AgentJob.Api.Features.Workspaces;
using AgentJob.Api.Features.Scans;
using AgentJob.Api.Features.Settings;
using AgentJob.Api.Features.Crawler;
using AgentJob.Api.Features.Dtos;
using Microsoft.EntityFrameworkCore;

namespace AgentJob.Api.Features.Assistant;

public sealed record AssistantMessageDto(string Role, string Content);

public sealed record AssistantChatRequest(
    string? Message,
    IReadOnlyList<AssistantMessageDto>? History,
    Guid? WorkspaceId,
    Guid? ListingId);

public sealed record AssistantChatResponseDto(string Reply, string Model);

public sealed record AssistantTestResponse(bool Ok, string Message);

public sealed record SubmissionVerdictDto(string Outcome, string Reason);

public sealed record AssistantQuestionInput(
    Guid Id,
    string Label,
    string FieldType,
    IReadOnlyList<string> Options);

public sealed record AssistantQuestionDraft(Guid Id, string Answer, bool Confident);

public sealed record AssistantFieldInput(
    string Key,
    string Label,
    string FieldType,
    bool Required,
    IReadOnlyList<string> Options,
    string RejectedValue = "",
    string RejectedError = "");

public sealed record AssistantFieldFill(string Key, string Value, bool Confident, string Reason);

/// <summary>Request from the browser extension asking for a draft answer to one form question.</summary>
public sealed record AutofillDraftRequest(
    string? Question,
    string? Company,
    string? Position,
    int? MaxChars,
    IReadOnlyList<string>? Refinements,
    Guid? ListingId,
    string? Kind = null,
    string? Description = null,
    Guid? WorkspaceId = null);

public sealed record AutofillDraftResponseDto(string Answer, string Model);

/// <summary>
/// Live search setup the description draft is grounded in: the keywords the score box measures,
/// the boards, location/time filters, active exclusions and the best titles the current filter
/// returned. The drafted brief is written to line up with what "Why this score" shows.
/// </summary>
public sealed record SearchBriefContext(
    IReadOnlyList<string> Keywords,
    IReadOnlyList<string> Boards,
    string Location,
    int? HoursOld = null,
    bool RemoteOnly = false,
    string JobType = "",
    IReadOnlyList<string>? Exclusions = null,
    IReadOnlyList<string>? TopTitles = null);

/// <summary>What the model proposes to record in an ATS skill file after an application attempt.</summary>
public sealed record AssistantAtsSkill(
    string Name,
    string Label,
    IReadOnlyList<string> Hosts,
    string ApplyPath,
    bool NeedsAccount,
    IReadOnlyList<string> SubmitLabels,
    IReadOnlyList<string> ConfirmationUrlPatterns,
    IReadOnlyList<string> SkipFieldPatterns,
    string Guidance,
    bool Changed,
    IReadOnlyList<string>? Lessons = null);

public sealed class AiAssistantService(
    IDbContextFactory<AgentJobDb> dbFactory,
    SettingsService settings,
    ListingService listings,
    TimeProvider time,
    ILogger<AiAssistantService> logger)
{
    private static readonly Regex ProtectedQuestionRegex = new(
        @"(gender|geschlecht|race|ethnic|rass|disability|behinderung|health|gesundheit|religion|age\b|alter\b|birth|geburt|veteran|criminal|straf|nationality|staatsangeh|marital|familienstand|children|kinder|schwerbehind)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        // Keep-alive connections to the API can be reset between attempts; a short pool lifetime
        // plus a retry in CompleteAsync keeps transient TLS drops from silently skipping AI calls.
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 8,
            Proxy = SystemProxySwitch.Instance,
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(90) };
    }

    /// <summary>
    /// Second-stage verify: asks the configured model whether the page after a submit click
    /// says the application was submitted, rejected, asks for more input, or is unclear.
    /// Returns null when the AI assistant is disabled.
    /// </summary>
    public async Task<SubmissionVerdictDto?> VerifySubmissionAsync(
        string listingTitle,
        string company,
        string ats,
        string url,
        string pageTitle,
        string bodyText,
        string? atsSkill = null,
        CancellationToken cancellationToken = default)
    {
        var current = await settings.GetAsync(cancellationToken);
        if (!current.AiEnabled) return null;
        var text = (bodyText ?? "").Trim();
        if (text.Length > 6000) text = text[..6000];
        var prompt = new StringBuilder();
        prompt.AppendLine("You check the result of a job application submission. Decide the outcome from the page text only.");
        prompt.AppendLine("Reply with JSON only: {\"outcome\":\"submitted|rejected|asks_more|unknown\",\"reason\":\"short sentence\"}");
        prompt.AppendLine("Use submitted when the page confirms the application was sent or received (thank you, submitted, received, received your application, etc.).");
        prompt.AppendLine("Use rejected when the site refuses the application (already applied, position closed, error, validation failure that blocks sending).");
        prompt.AppendLine("Use asks_more when the page still asks for missing fields, documents, consent, or another step before submitting.");
        prompt.AppendLine("Use unknown when the page does not clearly say what happened. Never guess.");
        prompt.AppendLine();
        prompt.AppendLine($"Job: {listingTitle} at {company}");
        prompt.AppendLine($"ATS: {ats}");
        prompt.AppendLine($"URL: {url}");
        prompt.AppendLine($"Tab title: {pageTitle}");
        if (!string.IsNullOrWhiteSpace(atsSkill))
        {
            prompt.AppendLine("ATS skill notes (how this vendor's pages behave):");
            prompt.AppendLine(Shorten(atsSkill.Trim(), 1500));
        }
        prompt.AppendLine("Visible page text:");
        prompt.AppendLine(text);

        SubmissionVerdictDto verdict;
        try
        {
            var reply = await CompleteAsync(
            [
                new AssistantMessageDto("system", "You verify job application submission outcomes. Reply with valid JSON only."),
                new AssistantMessageDto("user", prompt.ToString()),
            ], cancellationToken);
            using var document = JsonDocument.Parse(ExtractJson(reply));
            var root = document.RootElement;
            var outcome = ReadString(root, "outcome").ToLowerInvariant();
            if (outcome is not ("submitted" or "rejected" or "asks_more" or "unknown")) outcome = "unknown";
            verdict = new SubmissionVerdictDto(outcome, Shorten(ReadString(root, "reason"), 300));
        }
        catch (Exception error) when (error is AssistantException or JsonException or HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            verdict = new SubmissionVerdictDto("unknown", Shorten(error.Message, 300));
        }
        return verdict;
    }

    /// <summary>
    /// Drafts answers to unanswered application questions from candidate facts and the CV.
    /// Returns null when AI is disabled. Questions without grounded facts are marked unconfident.
    /// </summary>
    public async Task<IReadOnlyList<AssistantQuestionDraft>?> DraftAnswersAsync(
        IReadOnlyList<AssistantQuestionInput> questions,
        CandidateProfile candidate,
        string cvText,
        string listingTitle,
        string company,
        string description,
        string? atsSkill = null,
        CancellationToken cancellationToken = default)
    {
        if (questions.Count == 0) return [];
        var current = await settings.GetAsync(cancellationToken);
        if (!current.AiEnabled) return null;

        var prompt = new StringBuilder();
        prompt.AppendLine("Answer these job application questions for the candidate below.");
        prompt.AppendLine("Use ONLY facts present in the candidate profile, saved answers, and CV. Never invent experience, dates, numbers, or personal facts.");
        await AppendCandidateContextAsync(prompt, candidate, cvText, "", cancellationToken);
        prompt.AppendLine();
        prompt.AppendLine("Questions:");
        foreach (var question in questions)
        {
            var options = question.Options.Count > 0 ? " Options: " + string.Join(" | ", question.Options.Take(12)) : "";
            prompt.AppendLine($"- id={question.Id} type={question.FieldType} question={question.Label}{options}");
        }

        var reply = await CompleteAsync(
        [
            new AssistantMessageDto("system", "You answer application questions strictly from provided candidate facts. Reply with valid JSON only."),
            new AssistantMessageDto("user", prompt.ToString()),
        ], cancellationToken);

        var drafts = new List<AssistantQuestionDraft>();
        var byId = questions.ToDictionary(question => question.Id);
        try
        {
            using var document = JsonDocument.Parse(ExtractJsonArray(reply));
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object) continue;
                var rawId = ReadString(element, "id");
                if (!Guid.TryParse(rawId, out var id) || !byId.TryGetValue(id, out var question)) continue;
                var answer = ReadString(element, "answer");
                if (answer.Length == 0) continue;
                var confident = false;
                if (element.TryGetProperty("confident", out var flagElement))
                {
                    confident = flagElement.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.String => bool.TryParse(flagElement.GetString(), out var parsed) && parsed,
                        _ => false,
                    };
                }
                if (ProtectedQuestionRegex.IsMatch(question.Label)) confident = false;
                drafts.Add(new AssistantQuestionDraft(id, Shorten(answer, 2000), confident));
            }
        }
        catch (JsonException)
        {
            return [];
        }
        return drafts;
    }

    /// <summary>
    /// Drafts one free-text answer for the browser extension overlay. The user reviews and inserts it;
    /// nothing is written to any form field and nothing is submitted.
    /// </summary>
    public async Task<AutofillDraftResponseDto> DraftAutofillAnswerAsync(
        AutofillDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        var kind = (request.Kind ?? "").Trim().ToLowerInvariant();
        var coverLetter = kind is "coverletter" or "cover-letter" or "cover_letter";
        var question = (request.Question ?? "").Trim();
        if (coverLetter && question.Length == 0) question = "Cover letter";
        if (question.Length == 0) throw new ValidationProblemException("A question is required.");
        if (question.Length > 500) question = question[..500];
        var maxChars = coverLetter
            ? Math.Clamp(request.MaxChars ?? 3000, 200, 6000)
            : Math.Clamp(request.MaxChars ?? 250, 60, 2000);
        var current = await settings.GetAsync(cancellationToken);
        if (!current.AiEnabled) throw new AssistantException("Enable and configure the AI assistant in AgentJob settings first.");

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var candidate = await db.CandidateProfiles.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, cancellationToken) ?? new CandidateProfile();

        var cvText = "";
        SearchProfile? searchProfile = null;
        string title = (request.Position ?? "").Trim();
        string company = (request.Company ?? "").Trim();
        string description = (request.Description ?? "").Trim();
        if (description.Length > 8000) description = description[..8000];
        if (request.WorkspaceId is not null)
        {
            var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == request.WorkspaceId.Value, cancellationToken);
            if (workspace is not null)
            {
                cvText = WorkspaceResume.ForAi(workspace);
                searchProfile = WorkspaceJson.ReadProfile(workspace.ProfileJson);
            }
        }
        if (request.ListingId is not null)
        {
            var listing = await db.Listings.AsNoTracking().FirstOrDefaultAsync(l => l.Id == request.ListingId.Value, cancellationToken);
            if (listing is not null)
            {
                if (title.Length == 0) title = listing.Title;
                if (company.Length == 0) company = listing.Company;
                if (description.Length == 0) description = listing.Description ?? "";
                if (cvText.Length == 0)
                {
                    var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == listing.WorkspaceId, cancellationToken);
                    if (workspace is not null)
                    {
                        cvText = WorkspaceResume.ForAi(workspace);
                        searchProfile ??= WorkspaceJson.ReadProfile(workspace.ProfileJson);
                    }
                }
            }
        }
        if (cvText.Length == 0)
        {
            // Only the pasted text resume reaches the model; a workspace without one contributes nothing.
            var workspace = await db.Workspaces.AsNoTracking()
                .Where(w => w.ResumeText != "")
                .OrderByDescending(w => w.UpdatedAt)
                .FirstOrDefaultAsync(cancellationToken);
            if (workspace is not null)
            {
                cvText = WorkspaceResume.ForAi(workspace);
                searchProfile ??= WorkspaceJson.ReadProfile(workspace.ProfileJson);
            }
        }

        var languageHint = DetectAnswerLanguage(question + " " + (title.Length > 0 ? title : "") + " " + description);
        var prompt = new StringBuilder();
        if (coverLetter)
        {
            prompt.AppendLine("Write a complete, tailored cover letter for the job application below.");
            prompt.AppendLine("Use ONLY facts present in the candidate profile, CV, and workspace profile. Never invent experience, dates, numbers, employers, degrees, or personal facts.");
            prompt.AppendLine("Write in first person, plain text, no markdown, no headings, no bullet points, no surrounding quotes.");
            prompt.AppendLine("Start with a salutation, write 3-5 focused body paragraphs, and end with a closing line and the candidate name.");
            prompt.AppendLine("Tie each paragraph to what the job posting actually asks for; cite concrete technologies, projects, and outcomes from the CV that match those requirements.");
            prompt.AppendLine("Be specific, confident, and natural. Avoid generic phrases like 'I am a hard worker' and avoid repeating the CV.");
            prompt.AppendLine(languageHint);
            prompt.AppendLine($"Target length: at most {maxChars} characters.");
            prompt.AppendLine("Reply with the cover letter text only. Do not repeat these instructions.");
        }
        else
        {
            prompt.AppendLine("Write one high-quality job application form answer for the candidate below.");
            prompt.AppendLine("Read the job posting and answer the specific question the way a strong candidate would: concrete, specific to this role and company, and grounded in real facts from the profile and CV.");
            prompt.AppendLine("Use ONLY facts present in the candidate profile, CV, and workspace profile. Never invent experience, dates, numbers, employers, or personal facts.");
            prompt.AppendLine("Pick the most relevant 1-3 examples from the CV for this question and job; mention concrete technologies, responsibilities, or achievements that match the job description.");
            prompt.AppendLine("Write in first person, plain text, no markdown, no headings, no bullet points, no surrounding quotes.");
            prompt.AppendLine($"Target length: at most {maxChars} characters. Stay well under it when a shorter answer is enough, but keep the answer substantive.");
            prompt.AppendLine("Reply with the answer text only. Do not repeat the question.");
        }
        prompt.AppendLine(languageHint);
        if (title.Length > 0 || company.Length > 0)
            prompt.AppendLine($"Job: {title} at {company}".Trim());
        if (description.Length > 0)
            prompt.AppendLine("Job description (truncated): " + Shorten(description, coverLetter ? 6000 : 4000));
        if (request.Refinements is { Count: > 0 })
        {
            var twists = request.Refinements.Select(item => (item ?? "").Trim()).Where(item => item.Length > 0).Take(4).ToList();
            if (twists.Count > 0) prompt.AppendLine("Apply these adjustments: " + string.Join("; ", twists));
        }
        prompt.AppendLine();
        prompt.AppendLine((coverLetter ? "Cover letter section: " : "Question: ") + question);
        prompt.AppendLine();
        if (searchProfile is not null && (searchProfile.Roles.Count > 0 || searchProfile.Skills.Count > 0 || searchProfile.Notes.Length > 0))
        {
            prompt.AppendLine("Candidate job preferences (workspace profile):");
            if (searchProfile.Roles.Count > 0) prompt.AppendLine("- Target roles: " + string.Join(", ", searchProfile.Roles.Take(12)));
            if (searchProfile.Skills.Count > 0) prompt.AppendLine("- Skills: " + string.Join(", ", searchProfile.Skills.Take(30)));
            if (searchProfile.Seniority.Length > 0) prompt.AppendLine("- Seniority: " + searchProfile.Seniority);
            if (searchProfile.Notes.Length > 0) prompt.AppendLine("- Notes: " + Shorten(searchProfile.Notes, 800));
            prompt.AppendLine();
        }
        await AppendCandidateContextAsync(prompt, candidate, cvText, "", cancellationToken);

        var reply = await CompleteAsync(
        [
            new AssistantMessageDto("system", coverLetter
                ? "You are an expert application writer. You write tailored, specific, natural cover letters strictly from provided candidate facts, CV and the job posting. Never invent facts. Reply with the letter text only."
                : "You are an expert application writer. You write tailored, specific, natural job application answers strictly from provided candidate facts, CV and the job posting. Never invent facts. Reply with the answer text only."),
            new AssistantMessageDto("user", prompt.ToString()),
        ], cancellationToken);

        var answer = CleanDraft(reply);
        if (answer.Length > maxChars) answer = TrimToWordBoundary(answer, maxChars);
        return new AutofillDraftResponseDto(answer, current.AiModel);
    }

    /// <summary>Chooses an answer language from the job text so German/Dutch postings get matching answers.</summary>
    private static string DetectAnswerLanguage(string text)
    {
        var sample = (text ?? "").ToLowerInvariant();
        if (sample.Length == 0) return "Write in English.";
        bool Has(string word) => sample.Contains(word, StringComparison.Ordinal);
        var german = (Has("der ") || Has("die ") || Has("das ") || Has("und ") || Has("bewerbung") || Has("stellenangebot") || Has("sie ") || Has("wir ")) ? 1 : 0;
        var dutch = (Has(" het ") || Has(" een ") || Has(" en ") || Has(" je ") || Has(" wij ") || Has(" sollicitatie") || Has(" vacature") || Has(" bij ") || Has(" voor ")) ? 1 : 0;
        if (Has("gehaltsvorstellung") || Has("lebenslauf") || Has("anschreiben") || Has("bewerben") || Has("kenntnisse") || Has("aufgaben") || Has("unternehmen")) german += 2;
        if (Has("salarisverwachting") || Has("motivatiebrief") || Has("solliciteren") || Has("werkzaamheden") || Has("bedrijf") || Has("opleiding")) dutch += 2;
        if (german > dutch && german > 0) return "Write in German.";
        if (dutch > german && dutch > 0) return "Write in Dutch.";
        return "Write in English.";
    }

    private static string CleanDraft(string reply)
    {
        var text = reply.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstLineEnd = text.IndexOf('\n');
            if (firstLineEnd > 0) text = text[(firstLineEnd + 1)..];
            if (text.EndsWith("```", StringComparison.Ordinal)) text = text[..^3];
            text = text.Trim();
        }
        if (text.Length > 1 && ((text[0] == '"' && text[^1] == '"') || (text[0] == '“' && text[^1] == '”')))
            text = text[1..^1].Trim();
        return text;
    }

    private static string TrimToWordBoundary(string text, int max)
    {
        if (text.Length <= max) return text;
        var cut = text.LastIndexOfAny([' ', '\n', '\t'], max - 1);
        if (cut < max / 2) cut = max - 1;
        var trimmed = text[..(cut + 1)].TrimEnd();
        if (trimmed.Length == 0 || !".,!?;:".Contains(trimmed[^1])) trimmed += "…";
        return trimmed;
    }

    /// <summary>
    /// AI field mapper: fills arbitrary application form fields (labels, selects, radios, checkboxes)
    /// from candidate facts, CV, cover letter and saved answers. This is the generic strategy:
    /// the model decides the value for any site's labels, while the browser scripts stay generic.
    /// Returns null when AI is disabled.
    /// </summary>
    public async Task<IReadOnlyList<AssistantFieldFill>?> MapFieldsAsync(
        IReadOnlyList<AssistantFieldInput> fields,
        CandidateProfile candidate,
        string cvText,
        string coverLetter,
        string listingTitle,
        string company,
        string description,
        string? atsSkill = null,
        CancellationToken cancellationToken = default)
    {
        if (fields.Count == 0) return [];
        var current = await settings.GetAsync(cancellationToken);
        if (!current.AiEnabled) return null;

        var prompt = new StringBuilder();
        prompt.AppendLine("Fill these job application form fields for the candidate below.");
        prompt.AppendLine("Use ONLY facts present in the candidate profile, saved answers, cover letter, and CV. Never invent experience, dates, numbers, or personal facts.");
        prompt.AppendLine("Never answer protected or sensitive demographic questions (gender, race/ethnicity, disability, health, religion, age, date of birth, veteran status, criminal record, nationality, marital status, children). Mark those confident false or omit them.");
        prompt.AppendLine("For choice fields (select/radio/combobox) pick the closest listed option and reply with that option label exactly as listed.");
        prompt.AppendLine("For yes/no questions answer only when the facts clearly support yes or no; otherwise confident false.");
        prompt.AppendLine("For consent/privacy checkboxes answer \"true\" (the candidate agrees), otherwise leave the field out.");
        prompt.AppendLine("If a field cannot be answered from the facts, omit it or set confident false.");
        prompt.AppendLine("Reply with JSON only: [{\"key\":\"<field key>\",\"value\":\"...\",\"confident\":true|false,\"reason\":\"short sentence\"}]");
        prompt.AppendLine();
        prompt.AppendLine($"Job: {listingTitle} at {company}");
        if (!string.IsNullOrWhiteSpace(description))
            prompt.AppendLine("Description (truncated): " + Shorten(description, 3000));
        prompt.AppendLine();
        await AppendCandidateContextAsync(prompt, candidate, cvText, coverLetter, cancellationToken);
        if (!string.IsNullOrWhiteSpace(atsSkill))
        {
            prompt.AppendLine();
            prompt.AppendLine("ATS skill notes (how this vendor's pages behave):");
            prompt.AppendLine(Shorten(atsSkill.Trim(), 1500));
        }
        prompt.AppendLine();
        prompt.AppendLine("Fields:");
        foreach (var field in fields)
        {
            var options = field.Options.Count > 0 ? " options=[" + string.Join(" | ", field.Options.Take(15)) + "]" : "";
            prompt.AppendLine($"- key={field.Key} type={field.FieldType} required={(field.Required ? "yes" : "no")} label={field.Label}{options}");
        }
        var rejected = fields.Where(field => field.RejectedError.Length > 0 || field.RejectedValue.Length > 0).ToList();
        if (rejected.Count > 0)
        {
            prompt.AppendLine();
            prompt.AppendLine("The site REJECTED these previously entered values with validation errors.");
            prompt.AppendLine("Return a corrected value for every listed key that satisfies the format the error message asks for, using the candidate facts.");
            prompt.AppendLine("Keep the same key. Respect the requested format exactly (for example phone numbers in international format without spaces, salary as digits only).");
            foreach (var field in rejected)
                prompt.AppendLine($"- key={field.Key} label={Shorten(field.Label, 120)} value=\"{Shorten(field.RejectedValue, 120)}\" error=\"{Shorten(field.RejectedError, 200)}\"");
        }

        string reply;
        try
        {
            reply = await CompleteAsync(
            [
                new AssistantMessageDto("system", "You fill job application form fields strictly from provided candidate facts. Reply with valid JSON only."),
                new AssistantMessageDto("user", prompt.ToString()),
            ], cancellationToken);
        }
        catch (Exception error) when (error is AssistantException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(error, "AI field mapping request failed");
            return null;
        }

        var results = new List<AssistantFieldFill>();
        var byKey = fields.ToDictionary(field => field.Key, StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(ExtractJsonArray(reply));
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object) continue;
                var key = ReadString(element, "key");
                if (key.Length == 0 || !byKey.TryGetValue(key, out var field)) continue;
                var value = ReadString(element, "value");
                if (value.Length == 0) continue;
                var confident = false;
                if (element.TryGetProperty("confident", out var flagElement))
                {
                    confident = flagElement.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.String => bool.TryParse(flagElement.GetString(), out var parsed) && parsed,
                        _ => false,
                    };
                }
                if (ProtectedQuestionRegex.IsMatch(field.Label)) confident = false;
                results.Add(new AssistantFieldFill(key, Shorten(value, 4000), confident, Shorten(ReadString(element, "reason"), 160)));
            }
        }
        catch (JsonException)
        {
            return [];
        }
        return results;
    }

    /// <summary>
    /// Skill learning: after an application attempt the model receives what happened (outcome,
    /// the page that was reached, failed labels, existing skill notes) and returns an updated or
    /// brand-new ATS skill. Unknown vendors get a fresh skill; known ones get corrected notes so
    /// future attempts start smarter. Returns null when AI is disabled or the reply is unusable.
    /// </summary>
    public async Task<AssistantAtsSkill?> LearnAtsSkillAsync(
        string ats,
        string? existingSkillMarkdown,
        string pageUrl,
        string pageTitle,
        string pageText,
        string outcome,
        string detail,
        string listingTitle,
        string company,
        CancellationToken cancellationToken = default)
    {
        var current = await settings.GetAsync(cancellationToken);
        if (!current.AiEnabled) return null;

        var prompt = new StringBuilder();
        prompt.AppendLine("You maintain a reusable skill note for an applicant tracking system (ATS) website used by the AgentJob browser agent.");
        prompt.AppendLine("The note is read on every future application attempt to that ATS, so it must be short, factual, and general to the vendor (not to one job).");
        prompt.AppendLine("Record ONLY what this attempt actually showed: the apply path, submit button wording, confirmation URL paths, fields to never touch, account requirements, captchas, multi-step behaviour, quirks.");
        prompt.AppendLine("Never invent facts, never copy candidate personal data, never add company-specific job text.");
        prompt.AppendLine("Guidance is imperative English, at most 500 characters, plain sentences (may use '; ' separators).");
        prompt.AppendLine("Reply with JSON only:");
        prompt.AppendLine("""{"changed":true|false,"name":"slug","label":"Display Name","hosts":["example.com"],"apply_path":"/apply","needs_account":true|false,"submit_labels":["..."],"confirmation_url":["/thank"],"skip_fields":["honeypot"],"guidance":"...","lessons":["..."]}""");
        prompt.AppendLine("Set changed=false when the existing note already covers everything learned; then the other fields may be omitted.");
        prompt.AppendLine("In 'lessons' list 0-3 short universal form-filling facts learned on this attempt that are NOT already in the generic skill notes (for example a submit wording, a cookie-banner behaviour, or a field-format quirk that applies to many sites). Leave it empty when nothing general was learned.");
        prompt.AppendLine();
        prompt.AppendLine($"Working title: {ats}");
        prompt.AppendLine($"Job: {listingTitle} at {company}");
        prompt.AppendLine($"Page URL reached: {pageUrl}");
        prompt.AppendLine($"Page title: {pageTitle}");
        prompt.AppendLine($"Attempt outcome: {outcome}");
        if (!string.IsNullOrWhiteSpace(detail)) prompt.AppendLine($"What happened: {Shorten(detail.Trim(), 1200)}");
        prompt.AppendLine();
        if (!string.IsNullOrWhiteSpace(existingSkillMarkdown))
        {
            prompt.AppendLine("Existing skill note (preserve its factual rules, edit only what changed):");
            prompt.AppendLine(Shorten(existingSkillMarkdown.Trim(), 3000));
        }
        else
        {
            prompt.AppendLine("Existing skill note: none. This ATS is new; propose its name (short lowercase slug), label and hosts.");
        }
        prompt.AppendLine();
        prompt.AppendLine("Visible page text (truncated):");
        prompt.AppendLine(Shorten((pageText ?? "").Trim(), 4000));

        AssistantAtsSkill? result;
        try
        {
            var reply = await CompleteAsync(
            [
                new AssistantMessageDto("system", "You maintain concise, factual ATS skill notes for a browser automation agent. Reply with valid JSON only."),
                new AssistantMessageDto("user", prompt.ToString()),
            ], cancellationToken);
            using var document = JsonDocument.Parse(ExtractJson(reply));
            var root = document.RootElement;
            var changed = true;
            if (root.TryGetProperty("changed", out var changedElement))
            {
                changed = changedElement.ValueKind switch
                {
                    JsonValueKind.False => false,
                    JsonValueKind.String => !string.Equals(changedElement.GetString(), "false", StringComparison.OrdinalIgnoreCase),
                    _ => true,
                };
            }
            result = new AssistantAtsSkill(
                Shorten(ReadString(root, "name").Trim().ToLowerInvariant(), 60),
                Shorten(ReadString(root, "label").Trim(), 60),
                ReadStringList(root, "hosts").Select(host => host.Trim().TrimStart('.').ToLowerInvariant()).Where(host => host.Length > 0).Take(6).ToList(),
                Shorten(ReadString(root, "apply_path").Trim(), 120),
                ReadBool(root, "needs_account"),
                ReadStringList(root, "submit_labels").Take(8).ToList(),
                ReadStringList(root, "confirmation_url").Take(8).ToList(),
                ReadStringList(root, "skip_fields").Take(8).ToList(),
                Shorten(ReadString(root, "guidance").Trim(), 700),
                changed,
                ReadStringList(root, "lessons").Take(3).ToList());
        }
        catch (Exception error) when (error is AssistantException or JsonException or HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogWarning(error, "AI skill learning failed for {Ats}", ats);
            return null;
        }
        return result;
    }

    /// <summary>
    /// Asks the configured model for extra search terms derived from the user's keywords,
    /// the target country and the CV, so wording variants and local-language titles are covered.
    /// Returns an empty list when the assistant is disabled or the reply cannot be used.
    /// </summary>
    public async Task<IReadOnlyList<string>> SuggestSearchTermsAsync(
        IReadOnlyList<string> keywords,
        IReadOnlyList<string> roles,
        IReadOnlyList<string> skills,
        string cvText,
        string location,
        string country,
        IReadOnlyList<string> boards,
        string skillContext = "",
        IReadOnlyList<string>? proven = null,
        IReadOnlyList<string>? avoided = null,
        CancellationToken cancellationToken = default,
        string description = "")
    {
        if (keywords.Count == 0 && string.IsNullOrWhiteSpace(description)) return [];
        var current = await settings.GetAsync(cancellationToken);
        if (!current.AiEnabled) return [];

        var prompt = new StringBuilder();
        prompt.AppendLine("You plan job-board search queries for a job finder that sends each query to its job-board crawler, which searches LinkedIn, Indeed, Xing, Bayt, Naukri, BDJobs, HelloWork and Seek.");
        prompt.AppendLine("Each query is matched against job title and description text, so it must be a short 1-4 word search phrase, never a sentence or a boolean expression.");
        prompt.AppendLine("Allowed query syntax is plain search words only; never use AND, OR, quotes, parentheses, minus signs, site: or field prefixes.");
        prompt.AppendLine("Goal: maximum recall and relevance for the candidate's keywords. Add synonyms, local-language job titles for the target country, and combinations of the keywords with the candidate's strongest CV skills.");
        prompt.AppendLine("Do not repeat any existing query. Do not invent skills the candidate does not have. Never include company names, salaries or locations in the query.");
        prompt.AppendLine("Reply with JSON only: {\"terms\":[\"...\"]} with at most 12 terms.");
        prompt.AppendLine();
        if (!string.IsNullOrWhiteSpace(skillContext))
        {
            prompt.AppendLine("Search skills (markdown notes learned from earlier runs; follow them):");
            prompt.AppendLine(Shorten(skillContext.Trim(), 4000));
            prompt.AppendLine();
        }
        prompt.AppendLine("Existing queries (do not repeat): " + string.Join("; ", keywords.Take(12)));
        if (!string.IsNullOrWhiteSpace(description))
        {
            prompt.AppendLine();
            prompt.AppendLine("What the candidate wants, in their own words (turn this into short search queries for matching job titles and skills; keep the location and work-mode wishes out of the queries because the board filter handles them):");
            prompt.AppendLine(Shorten(description.Trim(), 1500));
            prompt.AppendLine("Spend at least half of your terms on this description: real job titles a posting would use (seniority-adjusted and in the target country's language when it differs) plus the concrete skills it names. Never answer with the description copied as one query.");
            prompt.AppendLine();
        }
        if (proven is { Count: > 0 })
            prompt.AppendLine("Measured best queries for this workspace from earlier scans (already scheduled; build on them, do not repeat): " + string.Join("; ", proven));
        if (avoided is { Count: > 0 })
            prompt.AppendLine("Queries that found no strong matches over several earlier scans (do not propose these or close variants): " + string.Join("; ", avoided));
        if (roles.Count > 0) prompt.AppendLine("Target roles: " + string.Join("; ", roles.Take(10)));
        if (skills.Count > 0) prompt.AppendLine("Profile skills: " + string.Join(", ", skills.Take(25)));
        if (!string.IsNullOrWhiteSpace(location)) prompt.AppendLine($"Location: {location.Trim()}");
        if (!string.IsNullOrWhiteSpace(country)) prompt.AppendLine($"Country code: {country.Trim().ToUpperInvariant()}");
        if (boards.Count > 0) prompt.AppendLine("Boards: " + string.Join(", ", boards));
        if (!string.IsNullOrWhiteSpace(cvText))
        {
            prompt.AppendLine();
            prompt.AppendLine("Candidate CV (truncated):");
            prompt.AppendLine(Shorten(cvText.Trim(), 3000));
        }

        try
        {
            var reply = await CompleteAsync(
            [
                new AssistantMessageDto("system", "You turn candidate keywords and CV facts into concise, high-recall job-board search terms. Reply with valid JSON only."),
                new AssistantMessageDto("user", prompt.ToString()),
            ], cancellationToken);
            return ParseSuggestedTerms(reply);
        }
        catch (Exception error) when (error is AssistantException or JsonException or HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogWarning(error, "AI search term suggestions failed");
            return [];
        }
    }

    /// <summary>
    /// Asks the configured model which keywords a free-text "describe what you don't want"
    /// paragraph means, so the exclusion keywords match real listing wording. Falls back to the
    /// deterministic planner extraction when the assistant is disabled or the reply is unusable.
    /// </summary>
    public async Task<IReadOnlyList<string>> SuggestExcludeKeywordsAsync(
        string description,
        string location = "",
        string country = "",
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(description)) return [];
        var fallback = SearchQueryPlanner.ExcludeKeywordsFromDescription(description);
        var current = await settings.GetAsync(cancellationToken);
        if (!current.AiEnabled) return fallback;

        var prompt = new StringBuilder();
        prompt.AppendLine("You turn a candidate's \"what I do NOT want\" note into job-listing exclusion keywords for a job finder.");
        prompt.AppendLine("Every keyword is matched against the job title and description text; if all words of a keyword appear, the listing is rejected.");
        prompt.AppendLine("So return the words that actually appear in such job ads: skills, tools, seniority words, department names, company types and local-language equivalents.");
        prompt.AppendLine("Rules: 1-3 word keywords only, never a sentence, never a boolean expression, never negation words such as no/not/avoid, never location or work-mode words (the board filter handles those).");
        prompt.AppendLine("Do not duplicate an existing exclusion keyword. Reply with JSON only: {\"terms\":[\"...\"]} with at most 12 keywords.");
        prompt.AppendLine();
        if (fallback.Count > 0)
            prompt.AppendLine("Existing exclusion keywords (do not repeat): " + string.Join("; ", fallback.Take(20)));
        if (!string.IsNullOrWhiteSpace(location)) prompt.AppendLine("Location: " + location.Trim());
        if (!string.IsNullOrWhiteSpace(country)) prompt.AppendLine("Country code: " + country.Trim().ToUpperInvariant());
        prompt.AppendLine();
        prompt.AppendLine("What the candidate does NOT want, in their own words:");
        prompt.AppendLine(Shorten(description.Trim(), 1500));

        try
        {
            var reply = await CompleteAsync(
            [
                new AssistantMessageDto("system", "You extract concise exclusion keywords from a candidate's negative job preferences. Reply with valid JSON only."),
                new AssistantMessageDto("user", prompt.ToString()),
            ], cancellationToken);
            var terms = ParseSuggestedTerms(reply)
                .Where(term => term.Length >= 2)
                .Where(term => !fallback.Contains(term, StringComparer.OrdinalIgnoreCase))
                .Take(12)
                .ToList();
            return fallback.Concat(terms).ToList();
        }
        catch (Exception error) when (error is AssistantException or JsonException or HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogWarning(error, "AI exclusion keyword suggestion failed");
            return fallback;
        }
    }

    /// <summary>
    /// Writes the short search brief for the workspace settings description box from the candidate's
    /// pasted resume text, profile and live search filters. With <paramref name="exclude"/> set it drafts
    /// the "describe what you don't want" text instead, mirroring the wanted-job brief. Returns null when
    /// the assistant is disabled or the reply cannot be used, so the caller can fall back to the
    /// deterministic draft.
    /// </summary>
    public async Task<string?> DraftSearchDescriptionAsync(
        string? cvText,
        IReadOnlyList<string> roles,
        IReadOnlyList<string> skills,
        string seniority,
        string location,
        string country,
        IReadOnlyList<string> workModes,
        int? minSalary,
        string currency,
        string currentDescription,
        string wantDescription,
        bool exclude,
        SearchBriefContext? search = null,
        CancellationToken cancellationToken = default)
    {
        var current = await settings.GetAsync(cancellationToken);
        if (!current.AiEnabled) return null;

        var prompt = new StringBuilder();
        if (exclude)
        {
            prompt.AppendLine("You write the \"describe what I do NOT want\" box of a job search workspace, in the candidate's voice.");
            prompt.AppendLine("Base it only on the resume text, profile, live search filters and \"job I want\" text below: rule out roles clearly outside the candidate's field or below their seniority, the skills/stacks that are clearly absent from the resume text, the work modes they did not pick, and the roles the current filters keep returning that do not fit.");
            prompt.AppendLine("Start with \"No\" and keep the items comma separated, for example: No junior or internship roles, no PHP or Salesforce, no on-site only jobs.");
            prompt.AppendLine("Never invent preferences, companies, salaries or locations the candidate did not express. Every exclusion keyword you name drops listings on its own, so keep to words the candidate really rejects. Plain paragraph, at most 40 words, English, no quotes, no bullet list, no greeting.");
            if (!string.IsNullOrWhiteSpace(wantDescription))
            {
                prompt.AppendLine();
                prompt.AppendLine("\"Job I want\" text (mirror it):");
                prompt.AppendLine(Shorten(wantDescription.Trim(), 1200));
            }
        }
        else
        {
            prompt.AppendLine("You write the \"describe the job you want\" box of a job search workspace, in the candidate's voice.");
            prompt.AppendLine("Base it only on the resume text, profile and live search filters below: name the role titles the resume text clearly fits, the strongest concrete skills it shows, the work mode and location wishes, and the salary wish when given.");
            prompt.AppendLine("The desk scores every listing in a \"Match skills\" box with one line per criterion: Title match (target roles), Job skills (the share of the skills the job asks for that the profile and the resume text cover) and Search keywords (the share of the active keywords below the posting mentions). Write the brief so those lines line up: name the role titles, the strongest resume-text skills and the active search keywords, and prefer wording that matches the titles the current filters already return.");
            prompt.AppendLine("Plain paragraph, at most 45 words, English, no quotes, no bullet list, no greeting. Never invent skills, employers or years of experience that the resume text does not support.");
        }
        if (!string.IsNullOrWhiteSpace(currentDescription))
        {
            prompt.AppendLine();
            prompt.AppendLine("Existing draft (keep the candidate's wishes, tighten the wording, do not start over):");
            prompt.AppendLine(Shorten(currentDescription.Trim(), 1200));
        }
        prompt.AppendLine();
        if (roles.Count > 0) prompt.AppendLine("Target roles: " + string.Join("; ", roles.Take(8)));
        if (skills.Count > 0) prompt.AppendLine("Profile skills: " + string.Join(", ", skills.Take(25)));
        if (!string.IsNullOrWhiteSpace(seniority)) prompt.AppendLine($"Seniority: {seniority}");
        if (workModes.Count > 0) prompt.AppendLine("Accepted work modes: " + string.Join(", ", workModes));
        if (!string.IsNullOrWhiteSpace(location)) prompt.AppendLine("Location: " + location.Trim());
        if (!string.IsNullOrWhiteSpace(country)) prompt.AppendLine("Country code: " + country.Trim().ToUpperInvariant());
        if (minSalary is > 0) prompt.AppendLine($"Minimum salary: {minSalary} {currency}");
        if (search is not null)
        {
            prompt.AppendLine();
            prompt.AppendLine("Live search filters:");
            if (search.Keywords.Count > 0) prompt.AppendLine("- Active search keywords (the Search keywords score line): " + string.Join(", ", search.Keywords.Take(20)));
            if (search.Boards.Count > 0) prompt.AppendLine("- Boards: " + string.Join(", ", search.Boards));
            if (!string.IsNullOrWhiteSpace(search.Location)) prompt.AppendLine("- Search location: " + search.Location.Trim());
            if (search.HoursOld is > 0) prompt.AppendLine($"- Posted within {search.HoursOld} hours");
            if (search.RemoteOnly) prompt.AppendLine("- Remote only filter is on");
            if (!string.IsNullOrWhiteSpace(search.JobType)) prompt.AppendLine("- Job type filter: " + search.JobType.Trim());
            if (search.Exclusions is { Count: > 0 }) prompt.AppendLine("- Already excluded keywords: " + string.Join(", ", search.Exclusions.Take(20)));
            if (search.TopTitles is { Count: > 0 })
            {
                prompt.AppendLine("- Best titles the current filters returned:");
                foreach (var title in search.TopTitles.Take(10)) prompt.AppendLine("  * " + title);
            }
        }
        if (!string.IsNullOrWhiteSpace(cvText))
        {
            prompt.AppendLine();
            prompt.AppendLine("Candidate resume text (truncated):");
            prompt.AppendLine(Shorten(cvText.Trim(), 5000));
        }
        prompt.AppendLine();
        prompt.AppendLine("Reply with JSON only: {\"description\":\"...\"}");

        try
        {
            var reply = await CompleteAsync(
            [
                new AssistantMessageDto("system", exclude
                    ? "You write a concise exclusion brief for a job search workspace from the candidate's resume text, profile and live search filters. Reply with valid JSON only."
                    : "You write a concise job-wish brief for a job search workspace from the candidate's resume text, profile and live search filters. Reply with valid JSON only."),
                new AssistantMessageDto("user", prompt.ToString()),
            ], cancellationToken);
            using var document = JsonDocument.Parse(ExtractJson(reply));
            var text = Regex.Replace(ReadString(document.RootElement, "description"), @"\s+", " ").Trim();
            if (text.Length > 800) text = text[..800];
            return text.Length >= 12 ? text : null;
        }
        catch (Exception error) when (error is AssistantException or JsonException or HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogWarning(error, "AI description draft failed");
            return null;
        }
    }

    /// <summary>
    /// After a scan, asks the model what the run taught about searching: which query wording
    /// found results, which boards blocked us and how. The returned lessons are appended to the
    /// generic search skill so the next planning call reads them, like ATS skill learning does.
    /// </summary>
    public async Task<IReadOnlyList<string>> LearnSearchLessonsAsync(
        string keywordList,
        string location,
        string country,
        IReadOnlyList<string> boards,
        string outcomeSummary,
        string skillContext,
        CancellationToken cancellationToken = default)
    {
        var current = await settings.GetAsync(cancellationToken);
        if (!current.AiEnabled) return [];

        var prompt = new StringBuilder();
        prompt.AppendLine("You maintain a reusable skill note for job-board searching with the crawler.");
        prompt.AppendLine("A scan just finished. Record ONLY short, general, reusable search lessons (not one-off details about a single job).");
        prompt.AppendLine("Examples of good lessons: a wording that a board matches well, a language preference, a rate-limit or board behaviour, a keyword combination that produced the best matches.");
        prompt.AppendLine("Never invent results that the summary does not show. Never add company names or candidate personal data.");
        prompt.AppendLine("Each lesson is one imperative English sentence, at most 200 characters, 0-3 lessons.");
        prompt.AppendLine("Reply with JSON only: {\"lessons\":[\"...\"]}");
        prompt.AppendLine();
        if (!string.IsNullOrWhiteSpace(skillContext))
        {
            prompt.AppendLine("Current search skills (do not repeat what they already say):");
            prompt.AppendLine(Shorten(skillContext.Trim(), 3000));
            prompt.AppendLine();
        }
        prompt.AppendLine($"Keywords: {keywordList}");
        if (!string.IsNullOrWhiteSpace(location)) prompt.AppendLine($"Location: {location}");
        if (!string.IsNullOrWhiteSpace(country)) prompt.AppendLine($"Country: {country}");
        if (boards.Count > 0) prompt.AppendLine($"Boards: {string.Join(", ", boards)}");
        prompt.AppendLine();
        prompt.AppendLine("Scan outcome (truncated):");
        prompt.AppendLine(Shorten(outcomeSummary.Trim(), 3500));

        try
        {
            var reply = await CompleteAsync(
            [
                new AssistantMessageDto("system", "You distill reusable job-search lessons for a job-search planner. Reply with valid JSON only."),
                new AssistantMessageDto("user", prompt.ToString()),
            ], cancellationToken);
            return ParseSuggestedTerms(reply, "lessons");
        }
        catch (Exception error) when (error is AssistantException or JsonException or HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogWarning(error, "AI search lesson learning failed");
            return [];
        }
    }

    private static List<string> ParseSuggestedTerms(string reply) => ParseSuggestedTerms(reply, "terms");

    private static List<string> ParseSuggestedTerms(string reply, string propertyName)
    {
        var lessons = string.Equals(propertyName, "lessons", StringComparison.Ordinal);
        var maxLength = lessons ? 200 : 60;
        var maxCount = lessons ? 3 : 12;
        var result = new List<string>();
        using var document = JsonDocument.Parse(ExtractJson(reply));
        if (!document.RootElement.TryGetProperty(propertyName, out var terms) || terms.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var item in terms.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            var term = Regex.Replace((item.GetString() ?? "").Trim(), @"\s+", " ");
            if (term.Length < 2 || term.Length > maxLength) continue;
            if (!term.Any(char.IsLetterOrDigit)) continue;
            if (result.Contains(term, StringComparer.OrdinalIgnoreCase)) continue;
            result.Add(term);
            if (result.Count >= maxCount) break;
        }
        return result;
    }

    private static bool ReadBool(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return false;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String => bool.TryParse(value.GetString(), out var parsed) && parsed,
            _ => false,
        };
    }

    private async Task AppendCandidateContextAsync(
        StringBuilder prompt,
        CandidateProfile candidate,
        string cvText,
        string coverLetter,
        CancellationToken cancellationToken)
    {
        prompt.AppendLine("Candidate facts:");
        prompt.AppendLine($"- Name: {candidate.FirstName} {candidate.LastName}".Trim());
        if (candidate.Email.Length > 0) prompt.AppendLine($"- Email: {candidate.Email}");
        if (candidate.Phone.Length > 0) prompt.AppendLine($"- Phone: {candidate.Phone}");
        if (candidate.Address.Length > 0 || candidate.City.Length > 0)
            prompt.AppendLine($"- Address: {candidate.Address}, {candidate.PostalCode} {candidate.City}, {candidate.Country}".Trim());
        if (candidate.LinkedInUrl.Length > 0) prompt.AppendLine($"- LinkedIn: {candidate.LinkedInUrl}");
        if (candidate.GitHubUrl.Length > 0) prompt.AppendLine($"- GitHub: {candidate.GitHubUrl}");
        if (candidate.Website.Length > 0) prompt.AppendLine($"- Website: {candidate.Website}");
        if (candidate.SalaryExpectation.Length > 0) prompt.AppendLine($"- Salary expectation: {candidate.SalaryExpectation}");
        if (candidate.NoticePeriod.Length > 0) prompt.AppendLine($"- Notice period: {candidate.NoticePeriod}");
        if (candidate.WorkAuthorization.Length > 0) prompt.AppendLine($"- Work authorization: {candidate.WorkAuthorization}");
        if (candidate.Availability.Length > 0) prompt.AppendLine($"- Availability: {candidate.Availability}");
        if (candidate.Languages.Length > 0) prompt.AppendLine($"- Languages: {candidate.Languages}");

        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var saved = await db.CandidateAnswers.AsNoTracking().OrderByDescending(a => a.UpdatedAt).Take(60).ToListAsync(cancellationToken);
            if (saved.Count > 0)
            {
                prompt.AppendLine();
                prompt.AppendLine("Saved answers to previous questions:");
                foreach (var item in saved)
                    prompt.AppendLine($"- {item.Question}: {Shorten(item.Answer, 300)}");
            }
        }
        if (!string.IsNullOrWhiteSpace(coverLetter))
        {
            prompt.AppendLine();
            prompt.AppendLine("Cover letter the candidate uses for this application (truncated):");
            prompt.AppendLine(Shorten(coverLetter, 2500));
        }
        if (!string.IsNullOrWhiteSpace(cvText))
        {
            prompt.AppendLine();
            prompt.AppendLine("CV text (truncated):");
            prompt.AppendLine(Shorten(cvText, 6000));
        }
    }

    public async Task<AssistantTestResponse> TestAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var current = await settings.GetAsync(cancellationToken);
            var reply = await CompleteAsync([new AssistantMessageDto("user", "Reply with OK.")], cancellationToken, requireEnabled: false);
            var shortReply = reply.Length > 120 ? reply[..120] : reply;
            return new AssistantTestResponse(true, $"Connection works with model {current.AiModel}. Reply: {shortReply.Trim()}");
        }
        catch (Exception error) when (error is AssistantException or HttpRequestException or TaskCanceledException or JsonException)
        {
            return new AssistantTestResponse(false, error.Message);
        }
    }

    public async Task<AssistantChatResponseDto> ChatAsync(AssistantChatRequest request, CancellationToken cancellationToken = default)
    {
        var message = (request.Message ?? "").Trim();
        if (message.Length == 0) throw new ValidationProblemException("Type a message first.");
        if (message.Length > 6000) throw new ValidationProblemException("A message can be at most 6000 characters.");

        var system = new StringBuilder();
        system.AppendLine("You are the assistant inside AgentJob, a job search application.");
        system.AppendLine("Help the user find roles, understand listings, improve their profile, and prepare applications.");
        system.AppendLine("Never invent facts about the user. Use only the profile and listing information provided.");
        system.AppendLine("Reply in plain text, concise and practical.");
        system.AppendLine();

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var candidate = await db.CandidateProfiles.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, cancellationToken);
        if (candidate is not null)
        {
            system.AppendLine("Candidate facts:");
            system.AppendLine($"- Name: {candidate.FirstName} {candidate.LastName}".Trim());
            if (candidate.Email.Length > 0) system.AppendLine($"- Email: {candidate.Email}");
            if (candidate.Phone.Length > 0) system.AppendLine($"- Phone: {candidate.Phone}");
            if (candidate.City.Length > 0 || candidate.Country.Length > 0)
                system.AppendLine($"- Location: {candidate.City} {candidate.PostalCode} {candidate.Country}".Trim());
            if (candidate.LinkedInUrl.Length > 0) system.AppendLine($"- LinkedIn: {candidate.LinkedInUrl}");
            if (candidate.GitHubUrl.Length > 0) system.AppendLine($"- GitHub: {candidate.GitHubUrl}");
            if (candidate.SalaryExpectation.Length > 0) system.AppendLine($"- Salary expectation: {candidate.SalaryExpectation}");
            if (candidate.NoticePeriod.Length > 0) system.AppendLine($"- Notice period: {candidate.NoticePeriod}");
            if (candidate.WorkAuthorization.Length > 0) system.AppendLine($"- Work authorization: {candidate.WorkAuthorization}");
            if (candidate.Languages.Length > 0) system.AppendLine($"- Languages: {candidate.Languages}");
        }
        var answers = await db.CandidateAnswers.AsNoTracking().OrderByDescending(a => a.UpdatedAt).Take(50).ToListAsync(cancellationToken);
        if (answers.Count > 0)
        {
            system.AppendLine("Saved answers to application questions:");
            foreach (var answer in answers)
                system.AppendLine($"- {answer.Question}: {answer.Answer}");
        }

        if (request.WorkspaceId is not null)
        {
            var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == request.WorkspaceId.Value, cancellationToken);
            if (workspace is not null)
            {
                var profile = WorkspaceJson.ReadProfile(workspace.ProfileJson);
                system.AppendLine();
                system.AppendLine($"Workspace: {workspace.Title} — {workspace.Goal}");
                system.AppendLine($"Target roles: {string.Join(", ", profile.Roles)}");
                system.AppendLine($"Skills: {string.Join(", ", profile.Skills)}");
                system.AppendLine($"Locations: {string.Join(", ", profile.Locations)} {profile.Country}".Trim());
                system.AppendLine($"Minimum score: {profile.MinScore}");
                var resumeText = WorkspaceResume.ForAi(workspace);
                if (resumeText.Length > 0)
                    system.AppendLine("Resume text (truncated): " + (resumeText.Length > 8000 ? resumeText[..8000] : resumeText));
            }
        }

        if (request.ListingId is not null)
        {
            var listing = await db.Listings.AsNoTracking().FirstOrDefaultAsync(l => l.Id == request.ListingId.Value, cancellationToken);
            if (listing is not null)
            {
                system.AppendLine();
                system.AppendLine($"Listing: {listing.Title} at {listing.Company} ({listing.Location}), score {listing.Score}, status {listing.Status}");
                var description = listing.Description ?? "";
                if (description.Length > 6000) description = description[..6000];
                if (description.Length > 0) system.AppendLine(description);
            }
        }

        var messages = new List<AssistantMessageDto> { new("system", system.ToString()) };
        if (request.History is not null)
        {
            foreach (var item in request.History.TakeLast(10))
            {
                if (item.Content is null || item.Content.Length == 0) continue;
                var role = item.Role is "assistant" ? "assistant" : "user";
                messages.Add(new AssistantMessageDto(role, item.Content.Length > 4000 ? item.Content[..4000] : item.Content));
            }
        }
        messages.Add(new AssistantMessageDto("user", message));
        var reply = await CompleteAsync(messages, cancellationToken);
        return new AssistantChatResponseDto(reply, (await settings.GetAsync(cancellationToken)).AiModel);
    }

    public async Task<ListingDetailDto> GenerateCoverLetterAsync(Guid listingId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var listing = await db.Listings.FirstOrDefaultAsync(l => l.Id == listingId, cancellationToken)
            ?? throw new NotFoundException("Listing not found.");
        var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == listing.WorkspaceId, cancellationToken)
            ?? throw new NotFoundException("Workspace not found.");
        var candidate = await db.CandidateProfiles.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, cancellationToken)
            ?? new CandidateProfile();
        var profile = WorkspaceJson.ReadProfile(workspace.ProfileJson);
        var prompt = new StringBuilder();
        prompt.AppendLine("Write a short, specific cover letter for this job application.");
        prompt.AppendLine("Use only facts present below. Do not invent experience, employers, degrees, or numbers.");
        var language = (profile.CoverLetterLanguage ?? "").Trim().ToLowerInvariant();
        if (language == "de") prompt.AppendLine("Write the letter in German.");
        else if (language == "en") prompt.AppendLine("Write the letter in English.");
        else prompt.AppendLine("Write in the language of the posting (German posting -> German letter, otherwise English).");
        var tone = (profile.CoverLetterTone ?? "").Trim().ToLowerInvariant();
        if (tone == "concise") prompt.AppendLine("Tone: concise. Keep it under 200 words and skip optional paragraphs.");
        else if (tone == "friendly") prompt.AppendLine("Tone: friendly and warm while staying professional.");
        else prompt.AppendLine("Tone: professional.");
        prompt.AppendLine("Start with an appropriate salutation ('Dear Hiring Team,' / 'Sehr geehrte Damen und Herren,') when no contact name is known.");
        if (!string.IsNullOrWhiteSpace(profile.CoverLetterNotes))
            prompt.AppendLine($"Additional instructions from the candidate: {Shorten(profile.CoverLetterNotes.Trim(), 1000)}");
        prompt.AppendLine();
        prompt.AppendLine($"Job title: {listing.Title}");
        prompt.AppendLine($"Company: {listing.Company}");
        prompt.AppendLine($"Location: {listing.Location}");
        prompt.AppendLine($"Description: {(listing.Description.Length > 7000 ? listing.Description[..7000] : listing.Description)}");
        prompt.AppendLine();
        prompt.AppendLine($"Candidate: {candidate.FirstName} {candidate.LastName}".Trim());
        prompt.AppendLine($"Target roles: {string.Join(", ", profile.Roles)}");
        prompt.AppendLine($"Skills: {string.Join(", ", profile.Skills)}");
        var resumeText = WorkspaceResume.ForAi(workspace);
        prompt.AppendLine($"Resume: {(resumeText.Length > 8000 ? resumeText[..8000] : resumeText)}");

        var reply = await CompleteAsync(
        [
            new AssistantMessageDto("system", "You write grounded cover letters with no invented facts."),
            new AssistantMessageDto("user", prompt.ToString()),
        ], cancellationToken);
        var letter = reply.Trim();
        if (letter.Length > 20000) letter = letter[..20000];
        if (letter.Length == 0) throw new AssistantException("The assistant returned an empty cover letter.");
        listing.CoverLetter = letter;
        listing.CoverLetterUpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return await listings.GetAsync(listingId, cancellationToken);
    }

    public async Task<ListingDetailDto> EvaluateListingAsync(Guid listingId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var listing = await db.Listings.FirstOrDefaultAsync(l => l.Id == listingId, cancellationToken)
            ?? throw new NotFoundException("Listing not found.");
        var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == listing.WorkspaceId, cancellationToken)
            ?? throw new NotFoundException("Workspace not found.");
        var candidate = await db.CandidateProfiles.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, cancellationToken)
            ?? new CandidateProfile();
        var profile = WorkspaceJson.ReadProfile(workspace.ProfileJson);
        var prompt = new StringBuilder();
        prompt.AppendLine("Evaluate this job against the candidate profile. Reply with JSON only, in this exact shape:");
        prompt.AppendLine("{\"verdict\":\"strong|good|weak|reject\",\"score\":0-100,\"summary\":\"2-4 sentence fit verdict\",\"redFlags\":[\"...\"],\"gaps\":[\"...\"],\"questions\":[\"...\"],\"recommendation\":\"apply|review|skip\"}");
        prompt.AppendLine("Use only facts in the posting and profile. Be concise. Flag missing requirements, seniority or salary mismatches, travel/on-site constraints, and vague or risky claims. Do not invent facts.");
        prompt.AppendLine();
        prompt.AppendLine($"Job title: {listing.Title}");
        prompt.AppendLine($"Company: {listing.Company}");
        prompt.AppendLine($"Location: {listing.Location}");
        prompt.AppendLine($"Elimination rules: {(string.IsNullOrWhiteSpace(profile.HardRules) ? "none" : profile.HardRules)}");
        prompt.AppendLine($"Description: {(listing.Description.Length > 9000 ? listing.Description[..9000] : listing.Description)}");
        prompt.AppendLine();
        prompt.AppendLine($"Candidate: {candidate.FirstName} {candidate.LastName}".Trim());
        prompt.AppendLine($"Target roles: {string.Join(", ", profile.Roles)}");
        prompt.AppendLine($"Skills: {string.Join(", ", profile.Skills)}");
        prompt.AppendLine($"Country: {profile.Country}; work modes: {string.Join(", ", profile.WorkModes)}; seniority: {profile.Seniority}");
        prompt.AppendLine($"Notes: {profile.Notes}");
        var resumeText = WorkspaceResume.ForAi(workspace);
        prompt.AppendLine($"Resume: {(resumeText.Length > 6000 ? resumeText[..6000] : resumeText)}");

        var reply = await CompleteAsync(
        [
            new AssistantMessageDto("system", "You are a strict, evidence-based job fit evaluator. Reply with valid JSON only."),
            new AssistantMessageDto("user", prompt.ToString()),
        ], cancellationToken);

        ListingAiEvaluation evaluation;
        try
        {
            using var document = JsonDocument.Parse(ExtractJson(reply));
            var root = document.RootElement;
            var verdict = ReadString(root, "verdict").ToLowerInvariant();
            if (verdict is not ("strong" or "good" or "weak" or "reject")) verdict = "good";
            var recommendation = ReadString(root, "recommendation").ToLowerInvariant();
            if (recommendation is not ("apply" or "review" or "skip")) recommendation = verdict == "reject" ? "skip" : verdict == "strong" ? "apply" : "review";
            var score = 50;
            if (root.TryGetProperty("score", out var scoreElement) && scoreElement.TryGetInt32(out var parsedScore))
                score = Math.Clamp(parsedScore, 0, 100);
            evaluation = new ListingAiEvaluation(
                verdict,
                score,
                Shorten(ReadString(root, "summary"), 2000),
                ReadStringList(root, "redFlags"),
                ReadStringList(root, "gaps"),
                ReadStringList(root, "questions"),
                recommendation);
        }
        catch (JsonException)
        {
            throw new AssistantException("The assistant reply was not valid evaluation JSON. Try again.");
        }

        listing.AiEvaluationJson = WorkspaceJson.Write(evaluation);
        listing.AiEvaluatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return await listings.GetAsync(listingId, cancellationToken);
    }

    private async Task<string> CompleteAsync(
        IReadOnlyList<AssistantMessageDto> messages,
        CancellationToken cancellationToken,
        bool requireEnabled = true)
    {
        var current = await settings.GetAsync(cancellationToken);
        if (requireEnabled && !current.AiEnabled)
            throw new AssistantException("Enable and configure the AI assistant in Settings first.");
        if (string.IsNullOrWhiteSpace(current.AiBaseUrl) || string.IsNullOrWhiteSpace(current.AiModel))
            throw new AssistantException("Add the assistant base URL and model in Settings first.");
        var baseUrl = current.AiBaseUrl.Trim().TrimEnd('/');
        if (!baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            baseUrl += "/chat/completions";
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
            throw new AssistantException("The assistant base URL is not a valid address.");
        if (string.IsNullOrWhiteSpace(current.AiApiKey) && uri.Host is not ("localhost" or "127.0.0.1" or "::1"))
            throw new AssistantException("Add the assistant API key in Settings first.");

        using var response = await SendWithRetryAsync(uri, current.AiApiKey, new
        {
            model = current.AiModel,
            messages = messages.Select(message => new { role = message.Role, content = message.Content }),
            temperature = 0.2,
        }, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var detail = body.Length > 300 ? body[..300] : body;
            throw new AssistantException($"The assistant answered {(int)response.StatusCode}: {detail}");
        }
        try
        {
            using var document = JsonDocument.Parse(body);
            var content = document.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString();
            if (string.IsNullOrWhiteSpace(content)) throw new AssistantException("The assistant returned an empty reply.");
            return content.Trim();
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or IndexOutOfRangeException)
        {
            throw new AssistantException("The assistant reply could not be read.");
        }
    }

    /// <summary>Sends a chat request, retrying once when the TLS/socket connection drops.</summary>
    private static async Task<HttpResponseMessage> SendWithRetryAsync(Uri uri, string apiKey, object payload, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, uri);
                if (!string.IsNullOrWhiteSpace(apiKey))
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                request.Content = JsonContent.Create(payload);
                return await Http.SendAsync(request, cancellationToken);
            }
            catch (HttpRequestException) when (attempt == 0 && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(600, cancellationToken);
            }
        }
    }

    private static string ExtractJson(string reply)
    {
        var start = reply.IndexOf('{');
        var end = reply.LastIndexOf('}');
        if (start < 0 || end <= start) throw new AssistantException("No JSON found in the assistant reply.");
        return reply[start..(end + 1)];
    }

    private static string ExtractJsonArray(string reply)
    {
        var start = reply.IndexOf('[');
        var end = reply.LastIndexOf(']');
        if (start < 0 || end <= start) throw new AssistantException("No JSON array found in the assistant reply.");
        return reply[start..(end + 1)];
    }

    private static List<string> ReadStringList(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array) return [];
        return value.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? (item.GetString() ?? "").Trim() : "")
            .Where(item => item.Length > 0)
            .Select(item => Shorten(item, 400))
            .Take(10)
            .ToList();
    }

    private static string Shorten(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private static string ReadString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return "";
        return value.ValueKind switch
        {
            JsonValueKind.String => (value.GetString() ?? "").Trim(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "Yes",
            JsonValueKind.False => "No",
            _ => "",
        };
    }
}

public sealed class AssistantException(string message) : Exception(message);
