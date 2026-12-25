using System.Text.RegularExpressions;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Candidate;

namespace AgentJob.Api.Features.Applications;

/// <summary>
/// Maps form fields to saved candidate facts using labels, accessibility hints and field
/// types. Fields that cannot be answered safely become questions instead of guesses.
/// </summary>
public static class ApplicationFormMapper
{
    // Label phrases per concept, covering English, German, Dutch (plus French/Spanish fallbacks)
    // and common wording variants. Matching is phrase-based, so long labels such as
    // "Expected annual salary (EUR)" or "Wat is je salarisverwachting?" still match.
    private static readonly (string Fact, string[] Phrases)[] Concepts =
    [
        ("firstName", ["first name", "firstname", "given name", "given names", "forename", "christian name", "vorname", "rufname", "prénom", "prenom", "prénom(s)", "nombre", "voornaam", "roepnaam"]),
        ("lastName", ["last name", "lastname", "surname", "family name", "nachname", "familienname", "zuname", "nom de famille", "apellido", "achternaam", "familienaam"]),
        ("fullName", ["full name", "fullname", "your name", "name and surname", "full name and surname", "vor- und nachname", "vollständiger name", "vollstaendiger name", "nome completo", "volledige naam", "naam en achternaam", "voor- en achternaam", "name"]),
        ("email", ["e-mail", "email address", "email", "e-mail address", "mail address", "e mail address", "emailadres", "e-mailadres", "e mail adres", "mailadres", "courriel", "correo electrónico", "correo electronico", "correo", "mail"]),
        ("phone", ["phone number", "telephone number", "telephone", "mobile number", "mobile phone", "cell phone", "mobile", "handy", "telefonnummer", "telefon", "mobiltelefon", "mobil", "téléphone portable", "téléphone", "telefono", "número de teléfono", "numero de telefono", "telefoonnummer", "telefoon", "mobiel", "gsm", "phone", "tel"]),
        ("address", ["street address", "street and number", "address", "street", "straße", "strasse", "hausnummer", "anschrift", "wohnadresse", "adresse", "adres", "straat", "straatnaam", "huisadres", "dirección", "direccion", "calle"]),
        ("postalCode", ["postal code", "postcode", "zip code", "zipcode", "zip", "plz", "postleitzahl", "code postal", "código postal", "codigo postal", "postcodecijfers"]),
        ("city", ["city", "town", "stadt", "ort", "wohnort", "standort", "ville", "ciudad", "woonplaats", "standplaats", "stad", "plaats", "van woonplaats", "preferred location", "desired location", "location"]),
        ("country", ["country", "country of residence", "land", "woonland", "pays", "país", "pais", "land van herkomst"]),
        ("linkedin", ["linkedin", "linked in", "linkedin profile", "linkedin url", "linkedin address"]),
        ("github", ["github", "git hub", "github url", "github profile", "github.com", "github handle"]),
        ("website", ["website", "website url", "web url", "portfolio", "portfolio website", "homepage", "personal homepage", "webseite", "web site", "homepagina", "persoonlijke website", "personal website", "blog"]),
        ("salary", ["expected salary", "salary expectation", "salary expectations", "salary indication", "salary requirement", "salary requirements", "desired salary", "annual salary", "yearly salary", "gross salary", "salary", "compensation", "gehaltsvorstellung", "gehaltsvorstellungen", "gehaltswunsch", "gehaltsangabe", "gehaltswunsch brutto", "jahresgehalt", "gehalt", "salaire", "prétentions salariales", "pretentions salariales", "salario", "salarisverwachting", "salarisverwachtingen", "salarisindicatie", "salariswens", "verwacht salaris", "gewenst salaris", "brutosalaris", "salaris"]),
        ("noticePeriod", ["notice period", "period of notice", "notice time", "notice", "kündigungsfrist", "kuendigungsfrist", "kündigungszeit", "kündigungsdauer", "kuendigungsdauer", "opzegtermijn", "opzeggingstermijn", "préavis", "preaviso", "plazo de preaviso"]),
        ("availability", ["availability", "available from", "available", "available as of", "available starting", "earliest start", "earliest start date", "earliest possible start", "start date", "startdatum", "preferred start date", "desired start date", "gewenste startdatum", "joining date", "date of joining", "when can you start", "when are you available", "date of availability", "verfügbarkeit", "verfuegbarkeit", "verfügbar ab", "verfuegbar ab", "verfügbar", "ab wann", "eintrittsdatum", "frühester eintritt", "fruehester eintritt", "frühster eintritt", "eintrittstermin", "eintritt", "starttermin", "beschikbaarheid", "beschikbaar per", "beschikbaar vanaf", "beschikbaar", "indiensttreding", "in dienst treding", "datum in dienst"]),
        ("workAuthorization", ["work authorization", "work authorisation", "right to work", "authorization to work", "authorisation to work", "work permit", "work visa", "visa status", "visa", "eligible to work", "eligible to work in", "legally authorized", "legally authorised", "legally eligible", "arbeitserlaubnis", "arbeitsberechtigung", "aufenthaltstitel", "niederlassungserlaubnis", "arbeitsvisum", "werkvergunning", "arbeidsvergunning", "recht om te werken", "toestemming om te werken", "visumstatus", "verblijfsvergunning"]),
        ("languages", ["languages", "language skills", "spoken languages", "language", "sprachkenntnisse", "sprachen", "sprache", "langues", "idiomas", "taalkennis", "talen", "taal", "spreektalen"]),
        ("coverLetter", ["cover letter", "coverletter", "covering letter", "motivation letter", "letter of motivation", "motivation", "anschreiben", "motivationsschreiben", "bewerbungsschreiben", "begleitbrief", "why do you", "why are you", "message", "nachricht", "additional information", "additional comments", "comments", "bemerkungen", "sonstige informationen", "motivatiebrief", "sollicitatiebrief", "motivatie", "aanvullende informatie", "opmerkingen", "brief"]),
    ];

    private static readonly Regex ConsentRegex = new(
        @"(?<![a-z0-9])(agree\w*|consent\w*|accept\w*|confirm\w*|terms|privacy|datenschutz\w*|einwillig\w*|einverstanden|zustimm\w*|akzeptier\w*|willige|habe gelesen|read and agree)(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NameDisqualifier = new(
        @"(?<![a-z0-9])(company|firma|organization|organisation|username|user name|file|reference|emergency|middle|bank|account)(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] YesWords = ["yes", "true", "1", "ja", "oui", "si", "sí", "y"];
    private static readonly string[] NoWords = ["no", "false", "0", "nein", "non", "n"];

    private static readonly Regex DemographicRegex = new(
        @"(?<![a-z0-9])(gender|geschlecht|pronouns?|salutation|anrede|race|ethnicity|ethnic|veteran|disability|disabled|hispanic|latino|eeo|equal employment|diversity|demographic|voluntary self|self[- ]?identif)(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] DeclineWords =
    [
        "prefer not to say", "prefer not to answer", "decline", "i don't wish", "i do not wish",
        "do not wish", "not to answer", "no response", "unspecified", "not applicable", "n/a",
        "keine angabe", "möchte nicht", "moechte nicht", "nicht angeben", "keine auskunft",
        "zeg ik liever niet", "zeg ik niet", "geen antwoord", "geen opgave", "niet van toepassing",
        "weet ik niet", "wil ik niet zeggen", "je préfère ne pas", "prefiero no",
    ];

    /// <summary>Built-in label phrases per field concept, exposed so the browser extension can reuse them.</summary>
    public static IReadOnlyList<(string Fact, string[] Phrases)> ConceptPatterns => Concepts;

    /// <summary>Option labels that mean "I prefer not to answer" on demographic questions.</summary>
    public static IReadOnlyList<string> DeclineLabels => DeclineWords;

    public static FormMapping Map(
        PageSnapshot snapshot,
        CandidateProfile candidate,
        IReadOnlyList<CandidateAnswer> answers,
        string coverLetter,
        string? countryFallback = null,
        FormAutofillDictionary? dictionary = null,
        AtsPlaybook? playbook = null)
    {
        var dict = dictionary ?? FormAutofillDictionary.Empty;
        var facts = BuildFacts(candidate, countryFallback, coverLetter);
        var answerByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var answer in answers)
        {
            var key = CandidateService.NormalizeKey(answer.Key);
            if (key.Length > 0 && !string.IsNullOrWhiteSpace(answer.Answer)) answerByKey[key] = answer.Answer;
        }

        var fills = new List<FieldFill>();
        var questions = new List<QuestionRequest>();
        var notes = new List<string>();
        var asked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requiredTextareaUsed = false;
        // Pick the CV upload field by label when possible; other upload fields (certificates, photo) stay manual.
        // Many forms have a single combined "Anschreiben, Lebenslauf" upload: that one gets the CV, and the
        // cover letter is only attached to a dedicated cover letter field when a separate upload exists.
        var docFields = snapshot.Fields
            .Where(f => f.Type == "file" && !IsPhotoField(LabelOf(f)))
            .ToList();
        string LabelOf(FormField field) => string.IsNullOrWhiteSpace(field.Label) ? field.Name ?? "" : field.Label;
        string FullLabel(FormField field) => LabelOf(field) + " " + (field.Name ?? "");
        bool IsCoverOnly(FormField field)
        {
            var text = FullLabel(field);
            return IsCoverFileField(text) && !IsCvFileField(text) && !IsApplicationUpload(text);
        }

        var cvFileKey = docFields.FirstOrDefault(f => IsCvFileField(FullLabel(f)) || IsApplicationUpload(FullLabel(f)))?.Key
            ?? (docFields.Count == 0
                ? null
                : docFields.Count == 1
                    ? (IsCoverOnly(docFields[0]) ? null : docFields[0].Key)
                    : docFields.FirstOrDefault(f => !IsCoverOnly(f))?.Key ?? docFields[0].Key);

        foreach (var field in snapshot.Fields)
        {
            var label = string.IsNullOrWhiteSpace(field.Label)
                ? (string.IsNullOrWhiteSpace(field.Name) ? field.Type : field.Name)
                : field.Label;
            if (playbook is not null && playbook.IsSkippedField(label, field.Name))
            {
                notes.Add($"Skipped reserved field “{Shorten(label)}”.");
                continue;
            }
            var concept = DetectConcept(field, label, dict);
            var answerKey = CandidateService.NormalizeKey(label);
            answerByKey.TryGetValue(answerKey, out var savedAnswer);
            if (savedAnswer is null && !string.IsNullOrWhiteSpace(field.Name))
                answerByKey.TryGetValue(CandidateService.NormalizeKey(field.Name), out savedAnswer);

            // A skill can mark an input type as unsafe to autofill on this vendor (for example Lever's
            // custom checkbox/radio questions that can trigger hCaptcha); such fields stay for the user.
            if (playbook?.SkipsFieldType(field.Type) == true)
            {
                notes.Add($"Skipped {field.Type} field “{Shorten(label)}” ({playbook.Name} skill: this field type is left for you; answer manually if required).");
                continue;
            }

            switch (field.Type)
            {
                // Never autofill credentials. A password field means an account gate (sign-in or
                // registration); the account check before filling should have stopped the attempt.
                case "password":
                    notes.Add($"Skipped password field “{Shorten(label)}” (credentials are never filled automatically).");
                    continue;

                case "file":
                    if (IsPhotoField(label)) continue;
                    if (!string.IsNullOrWhiteSpace(savedAnswer))
                    {
                        notes.Add($"File field “{Shorten(label)}” has a saved answer; upload the CV file manually if needed.");
                        continue;
                    }
                    if (!string.Equals(field.Key, cvFileKey, StringComparison.Ordinal))
                    {
                        if (IsCoverOnly(field))
                        {
                            if (string.IsNullOrWhiteSpace(coverLetter))
                            {
                                notes.Add($"Skipped cover letter upload “{Shorten(label)}”; no cover letter text yet.");
                                continue;
                            }
                            fills.Add(new FieldFill(field.Key, "file", "{cover}", Label: Shorten(label), Frame: field.Frame));
                            notes.Add($"Attached the generated cover letter to “{Shorten(label)}”.");
                            continue;
                        }
                        notes.Add($"Skipped extra upload field “{Shorten(label)}”; only the CV/resume upload is filled automatically.");
                        continue;
                    }
                    fills.Add(new FieldFill(field.Key, "file", "{cv}", Label: Shorten(label), Frame: field.Frame));
                    break;

                case "radio":
                    HandleChoice(field, label, concept, savedAnswer, facts, fills, questions, notes, asked, "radio", dict);
                    break;

                case "select":
                    HandleChoice(field, label, concept, savedAnswer, facts, fills, questions, notes, asked, "select", dict);
                    break;

                case "checkbox":
                    var consent = ConsentRegex.IsMatch(label);
                    if (consent)
                    {
                        fills.Add(new FieldFill(field.Key, "checkbox", "true", Check: true, Label: Shorten(label), Frame: field.Frame));
                        notes.Add($"Checked consent field “{Shorten(label)}”.");
                        break;
                    }
                    var booleanValue = concept is not null && facts.TryGetValue(concept, out var factValue)
                        ? factValue
                        : savedAnswer;
                    if (!string.IsNullOrWhiteSpace(booleanValue))
                    {
                        if (IsTruthy(booleanValue))
                        {
                            fills.Add(new FieldFill(field.Key, "checkbox", "true", Check: true, Label: Shorten(label), Frame: field.Frame));
                        }
                        else if (IsFalsy(booleanValue))
                        {
                            fills.Add(new FieldFill(field.Key, "checkbox", "false", Check: false, Label: Shorten(label), Frame: field.Frame));
                        }
                        else if (field.Required)
                        {
                            AddQuestion(questions, asked, field, label, "boolean");
                        }
                    }
                    else if (field.Required)
                    {
                        AddQuestion(questions, asked, field, label, "boolean");
                    }
                    break;

                default:
                    string? value = null;
                    string? source = null;
                    if (concept is not null && facts.TryGetValue(concept, out var mapped) && !string.IsNullOrWhiteSpace(mapped))
                    {
                        value = mapped;
                        source = concept;
                    }
                    else if (!string.IsNullOrWhiteSpace(savedAnswer))
                    {
                        value = savedAnswer;
                        source = "saved answer";
                    }
                    else if (concept == "coverLetter" && !string.IsNullOrWhiteSpace(coverLetter))
                    {
                        value = coverLetter;
                        source = "coverLetter";
                    }

                    if (string.IsNullOrWhiteSpace(value))
                    {
                        if (!string.IsNullOrWhiteSpace(field.Value))
                        {
                            notes.Add($"Kept prefilled field “{Shorten(label)}”.");
                            continue;
                        }
                        if (field.Type == "textarea" && !requiredTextareaUsed && !string.IsNullOrWhiteSpace(coverLetter) &&
                            field.Required && !IsUnrelatedTextarea(label))
                        {
                            value = coverLetter;
                            source = "coverLetter";
                            requiredTextareaUsed = true;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        var kind = field.Type switch
                        {
                            "textarea" or "contenteditable" => "textarea",
                            "combobox" => "combobox",
                            _ => "text",
                        };
                        fills.Add(new FieldFill(field.Key, kind, value, Label: Shorten(label), Frame: field.Frame));
                        notes.Add($"Filled “{Shorten(label)}” from {source}.");
                    }
                    else if (field.Required)
                    {
                        AddQuestion(questions, asked, field, label, field.Type == "textarea" ? "textarea" : "text");
                    }
                    else
                    {
                        notes.Add($"Skipped optional field “{Shorten(label)}”.");
                    }
                    break;
            }
        }

        return new FormMapping(fills, questions, notes);
    }

    private static void HandleChoice(
        FormField field,
        string label,
        string? concept,
        string? savedAnswer,
        Dictionary<string, string> facts,
        List<FieldFill> fills,
        List<QuestionRequest> questions,
        List<string> notes,
        HashSet<string> asked,
        string kind,
        FormAutofillDictionary dictionary)
    {
        string? desired = null;
        string? source = null;
        if (concept is not null && facts.TryGetValue(concept, out var mapped) && !string.IsNullOrWhiteSpace(mapped))
        {
            desired = mapped;
            source = concept;
        }
        else if (!string.IsNullOrWhiteSpace(savedAnswer))
        {
            desired = savedAnswer;
            source = "saved answer";
        }

        if (string.IsNullOrWhiteSpace(desired))
        {
            if (DemographicRegex.IsMatch(label))
            {
                var decline = FindDeclineOption(field.Options);
                if (decline is not null)
                {
                    var declineValue = kind == "radio" ? decline.Index.ToString() : decline.Value;
                    fills.Add(new FieldFill(field.Key, kind, declineValue, OptionIndex: decline.Index, Label: Shorten(label), Frame: field.Frame));
                    notes.Add($"Declined optional demographic field “{Shorten(label)}”.");
                    return;
                }
            }
            if (field.Required) AddQuestion(questions, asked, field, label, "select");
            return;
        }

        var option = MatchOption(field.Options, desired, dictionary);
        if (option is not null)
        {
            var optionValue = kind == "radio" ? option.Index.ToString() : option.Value;
            fills.Add(new FieldFill(field.Key, kind, optionValue, OptionIndex: option.Index, Label: Shorten(label), Frame: field.Frame));
            notes.Add($"Selected “{Shorten(option.Label)}” for “{Shorten(label)}” from {source}.");
            return;
        }

        if (field.Required)
            AddQuestion(questions, asked, field, label, "select");
    }

    private static FieldOption? FindDeclineOption(IReadOnlyList<FieldOption> options)
    {
        foreach (var option in options)
        {
            var text = (option.Label + " " + option.Value).Trim().ToLowerInvariant();
            if (text.Length == 0) continue;
            foreach (var word in DeclineWords)
            {
                if (text.Contains(word, StringComparison.Ordinal)) return option;
            }
        }
        return null;
    }

    private static FieldOption? MatchOption(IReadOnlyList<FieldOption> options, string desired, FormAutofillDictionary dictionary)
    {
        if (options.Count == 0) return null;
        var wanted = desired.Trim().ToLowerInvariant();
        foreach (var option in options)
        {
            if (SameOption(option, wanted)) return option;
        }
        // User-defined option synonyms: map a canonical value such as "yes" to labels like "Ja".
        foreach (var (key, synonyms) in dictionary.OptionSynonyms)
        {
            if (!string.Equals(key.Trim(), wanted, StringComparison.OrdinalIgnoreCase) &&
                !wanted.Contains(key.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var synonym in synonyms)
            {
                var needle = synonym.Trim().ToLowerInvariant();
                if (needle.Length == 0) continue;
                var match = options.FirstOrDefault(option =>
                    option.Label.Trim().ToLowerInvariant().Contains(needle, StringComparison.Ordinal) ||
                    option.Value.Trim().ToLowerInvariant().Contains(needle, StringComparison.Ordinal));
                if (match is not null) return match;
            }
        }
        if (IsTruthy(desired))
        {
            var boolean = options.FirstOrDefault(option =>
                YesWords.Contains(option.Label.Trim().ToLowerInvariant()) ||
                YesWords.Contains(option.Value.Trim().ToLowerInvariant()));
            if (boolean is not null) return boolean;
        }
        if (IsFalsy(desired))
        {
            var boolean = options.FirstOrDefault(option =>
                NoWords.Contains(option.Label.Trim().ToLowerInvariant()) ||
                NoWords.Contains(option.Value.Trim().ToLowerInvariant()));
            if (boolean is not null) return boolean;
        }
        return options.FirstOrDefault(option =>
            option.Label.Length > 1 && wanted.Contains(option.Label.Trim().ToLowerInvariant()));
    }

    private static bool SameOption(FieldOption option, string wanted)
    {
        var optionLabel = option.Label.Trim().ToLowerInvariant();
        var optionValue = option.Value.Trim().ToLowerInvariant();
        if (optionLabel.Length > 0 && (optionLabel == wanted || optionLabel.Contains(wanted) || wanted.Contains(optionLabel)))
            return true;
        if (optionValue.Length > 0 && (optionValue == wanted || optionValue.Contains(wanted)))
            return true;
        return false;
    }

    private static string? DetectConcept(FormField field, string label, FormAutofillDictionary dictionary)
    {
        var text = (label + " " + field.Name + " " + field.Autocomplete).ToLowerInvariant();
        if (field.Type == "email") return "email";
        if (field.Type == "tel") return "phone";
        if (field.Type == "url")
            return text.Contains("linkedin") ? "linkedin" : "website";
// 1. Exact phrase match.
        foreach (var (fact, phrases) in Concepts)
        {
            if (fact == "fullName" && NameDisqualifier.IsMatch(text)) continue;
            foreach (var phrase in phrases.Concat(dictionary.PhrasesFor(fact)))
            {
                if (phrase.Length == 0) continue;
                if (Regex.IsMatch(text, $@"(?<![a-z0-9]){Regex.Escape(phrase)}(?![a-z0-9])", RegexOptions.IgnoreCase))
                    return fact;
            }
        }
        // 2. Word-order fallback: every word of a multi-word phrase appears in the label,
        //    e.g. "salary your expectation" or "gehalt ihre vorstellung".
        var words = Regex.Matches(text, @"[a-z0-9äöüßéèêëáàâíìîóòôúùûñç]+")
            .Select(m => m.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (fact, phrases) in Concepts)
        {
            if (fact == "fullName" && NameDisqualifier.IsMatch(text)) continue;
            foreach (var phrase in phrases.Concat(dictionary.PhrasesFor(fact)))
            {
                var parts = Regex.Matches(phrase.ToLowerInvariant(), @"[a-z0-9äöüßéèêëáàâíìîóòôúùûñç]+")
                    .Select(m => m.Value)
                    .ToArray();
                if (parts.Length >= 2 && parts.All(words.Contains))
                    return fact;
            }
        }
        return null;
    }

    private static Dictionary<string, string> BuildFacts(CandidateProfile candidate, string? countryFallback, string coverLetter)
    {
        var fullName = $"{candidate.FirstName} {candidate.LastName}".Trim();
        var facts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["firstName"] = candidate.FirstName,
            ["lastName"] = candidate.LastName,
            ["fullName"] = fullName,
            ["email"] = candidate.Email,
            ["phone"] = candidate.Phone,
            ["address"] = candidate.Address,
            ["postalCode"] = candidate.PostalCode,
            ["city"] = candidate.City,
            ["country"] = string.IsNullOrWhiteSpace(candidate.Country) ? (countryFallback ?? "") : candidate.Country,
            ["linkedin"] = candidate.LinkedInUrl,
            ["github"] = candidate.GitHubUrl,
            ["website"] = candidate.Website,
            ["salary"] = CandidateService.NormalizeSalary(candidate.SalaryExpectation),
            ["noticePeriod"] = candidate.NoticePeriod,
            ["availability"] = string.IsNullOrWhiteSpace(candidate.Availability) ? candidate.NoticePeriod : candidate.Availability,
            ["workAuthorization"] = candidate.WorkAuthorization,
            ["languages"] = candidate.Languages,
            ["coverLetter"] = coverLetter,
        };
        return facts;
    }

    private static void AddQuestion(
        List<QuestionRequest> questions,
        HashSet<string> asked,
        FormField field,
        string label,
        string questionType)
    {
        var key = CandidateService.NormalizeKey(label);
        if (key.Length == 0) key = field.Key;
        if (!asked.Add(key)) return;
        var options = questionType == "boolean"
            ? [new FieldOption { Value = "true", Label = "Yes", Index = 0 }, new FieldOption { Value = "false", Label = "No", Index = 1 }]
            : field.Options;
        questions.Add(new QuestionRequest(field.Key, Shorten(label, 300), questionType, options));
    }

    private static bool IsPhotoField(string label) =>
        Regex.IsMatch(label, @"(?<![a-z0-9])(photo|picture|avatar|image|bild|foto)(?![a-z0-9])", RegexOptions.IgnoreCase);

    private static bool IsCvFileField(string label) =>
        Regex.IsMatch(label, @"(?<![a-z0-9])(cv|resume|résumé|lebenslauf|curriculum|vitae|application document|bewerbungsunterlagen)(?![a-z0-9])", RegexOptions.IgnoreCase);

    private static bool IsCoverFileField(string label) =>
        Regex.IsMatch(label, @"(?<![a-z0-9])(cover letter|coverletter|anschreiben|motivationsschreiben|motivation letter|letter of motivation|lettre de motivation)(?![a-z0-9])", RegexOptions.IgnoreCase);

    /// <summary>
    /// True when the label describes the application upload in general (for example "Bewerbung hochladen"
    /// or "application documents"), which can mention the cover letter yet still expects the CV.
    /// Kept narrow on purpose: words like "upload" or "documents" also appear on dedicated cover letter fields.
    /// </summary>
    private static bool IsApplicationUpload(string label) =>
        Regex.IsMatch(label, @"(?<![a-z0-9])(bewerbung|bewerbungsunterlagen|unterlagen|application upload|application documents)(?![a-z0-9])", RegexOptions.IgnoreCase);

    private static bool IsUnrelatedTextarea(string label) =>
        Regex.IsMatch(label, @"(?<![a-z0-9])(password|cover|message|notes|comment|question|captcha)(?![a-z0-9])", RegexOptions.IgnoreCase);

    private static bool IsTruthy(string value)
    {
        var text = value.Trim().ToLowerInvariant();
        return YesWords.Any(word => text == word || text.StartsWith(word + " ") || text.StartsWith(word + ",") || text.StartsWith(word + "."));
    }

    private static bool IsFalsy(string value)
    {
        var text = value.Trim().ToLowerInvariant();
        return NoWords.Any(word => text == word || text.StartsWith(word + " ") || text.StartsWith(word + ",") || text.StartsWith(word + "."));
    }

    private static string Shorten(string label, int max = 90)
    {
        var text = string.Join(' ', label.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (text.Length == 0) text = label.Trim();
        return text.Length <= max ? text : text[..max] + "…";
    }
}
