using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentJob.Api.Features.Workspaces;

public sealed record SearchProfile
{
    public List<string> Roles { get; init; } = [];
    public List<string> Skills { get; init; } = [];
    public List<string> Locations { get; init; } = [];
    public string Country { get; init; } = "";
    /// <summary>Any of remote, hybrid, onsite. Empty means no preference.</summary>
    public List<string> WorkModes { get; init; } = [];
    public string Seniority { get; init; } = "";
    public decimal? MinSalary { get; init; }
    public string Currency { get; init; } = "EUR";
    public List<string> ExcludeKeywords { get; init; } = [];
    /// <summary>
    /// "Describe what you don't want" text. Keywords are extracted from it (and the AI suggests more)
    /// and merged with ExcludeKeywords, mirroring the search description in SourceOptions.
    /// </summary>
    public string ExcludeDescription { get; init; } = "";
    /// <summary>Elimination rules, one per line, e.g. "Reject if not stated: Germany or remote [germany, remote]".</summary>
    public string HardRules { get; init; } = "";
    public string Notes { get; init; } = "";
    /// <summary>Cover letter language: empty (auto), en, or de.</summary>
    public string CoverLetterLanguage { get; init; } = "";
    /// <summary>Cover letter tone: empty (professional), concise, or friendly.</summary>
    public string CoverLetterTone { get; init; } = "";
    /// <summary>Extra instructions the AI cover letter writer follows for this workspace.</summary>
    public string CoverLetterNotes { get; init; } = "";
    public int MinScore { get; init; } = 70;
    /// <summary>New results below this score are not saved. Null keeps every result.</summary>
    public int? SaveMinScore { get; init; }

    public SearchProfile Normalized() => this with
    {
        Roles = CleanList(Roles, 100),
        Skills = CleanList(Skills, 100),
        Locations = CleanList(Locations, 100),
        Country = (Country ?? "").Trim().ToUpperInvariant(),
        WorkModes = CleanList(WorkModes, 20).Select(m => m.ToLowerInvariant())
            .Where(m => WorkModesAllowed.Contains(m)).Distinct().ToList(),
        Seniority = (Seniority ?? "").Trim().ToLowerInvariant(),
        MinSalary = MinSalary is > 0 ? MinSalary : null,
        Currency = string.IsNullOrWhiteSpace(Currency) ? "EUR" : Currency.Trim().ToUpperInvariant(),
        ExcludeKeywords = CleanList(ExcludeKeywords, 100),
        ExcludeDescription = (ExcludeDescription ?? "").Trim() is { Length: > 800 } longExclude
            ? longExclude[..800]
            : (ExcludeDescription ?? "").Trim(),
        HardRules = HardRuleParser.Format(HardRuleParser.Parse(HardRules)),
        Notes = (Notes ?? "").Trim(),
        CoverLetterLanguage = NormalizeChoice(CoverLetterLanguage, CoverLetterLanguages),
        CoverLetterTone = NormalizeChoice(CoverLetterTone, CoverLetterTones),
        CoverLetterNotes = (CoverLetterNotes ?? "").Trim() is { Length: > 1000 } coverNotes
            ? coverNotes[..1000]
            : (CoverLetterNotes ?? "").Trim(),
        MinScore = Math.Clamp(MinScore, 0, 100),
        SaveMinScore = SaveMinScore is > 0 ? Math.Clamp(SaveMinScore.Value, 0, 100) : null,
    };

    public static IReadOnlyList<string> WorkModesAllowed { get; } = ["remote", "hybrid", "onsite"];
    public static IReadOnlyList<string> Seniorities { get; } = ["", "intern", "junior", "mid", "senior", "lead"];
    public static IReadOnlyList<string> CoverLetterLanguages { get; } = ["", "en", "de"];
    public static IReadOnlyList<string> CoverLetterTones { get; } = ["", "professional", "concise", "friendly"];

    private static string NormalizeChoice(string? value, IReadOnlyList<string> allowed)
    {
        var cleaned = (value ?? "").Trim().ToLowerInvariant();
        return allowed.Contains(cleaned) ? cleaned : "";
    }

    public static List<string> CleanList(IEnumerable<string>? values, int maxLength) =>
        (values ?? []).Select(v => (v ?? "").Trim()).Where(v => v.Length > 0 && v.Length <= maxLength)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}

public sealed record SourceOptions
{
    public const int MaxResultsPerTerm = 2000;
    public const int MaxTerms = 20;

    public List<string> Boards { get; init; } = ["linkedin", "indeed"];
    /// <summary>Search terms sent to the boards. Empty means derive from the description, profile roles or the workspace goal.</summary>
    public List<string> Terms { get; init; } = [];
    /// <summary>
    /// LinkedIn-style "Describe the job you want" text. Keywords are extracted from it by the
    /// planner and the AI turns it into extra search terms; empty means keywords only.
    /// </summary>
    public string Description { get; init; } = "";
    public string Location { get; init; } = "";
    /// <summary>How many jobs one search term collects per board; one call fetches the whole batch.</summary>
    public int ResultsPerTerm { get; init; } = 1000;
    /// <summary>
    /// Jobs one board call asks for (one batch). Each batch is written to the feed as soon as it
    /// arrives, so the desk fills while the scan runs and a rate limit only cuts off one batch.
    /// </summary>
    public int JobsPerBatch { get; init; } = Crawler.CrawlerOptions.DefaultBatchSize;
    public int? HoursOld { get; init; } = 720;

    public bool RemoteOnly { get; init; }
    public bool EasyApplyOnly { get; init; }
    public string JobType { get; init; } = "";
    public string IndeedCountry { get; init; } = "usa";
    /// <summary>Always on: full descriptions are read from the cached search record or the posting page. Not configurable.</summary>
    public bool FetchDescriptions { get; init; } = true;
    /// <summary>
    /// How many LinkedIn job pages one batch may read for logos, descriptions, posting age and
    /// applicant counts. LinkedIn previews carry none of them and a batch is at most 50 jobs, so
    /// the default of 100 covers every listing of a batch; what a batch cannot read is carried
    /// over to the next one, and LinkedIn's own rate limit stops the reads.
    /// </summary>
    public int MaxDetailsPerRun { get; init; } = 100;

    /// <summary>
    /// The boards the crawler can search. Everything the app searches goes through one of
    /// these scrapers, so no other board can be selected.
    /// </summary>
    public static IReadOnlyList<string> BoardsAllowed { get; } =
    [
        "linkedin", "indeed", "xing", "bayt", "naukri", "bdjobs", "hellowork", "seek",
    ];

    public static IReadOnlyList<string> JobTypesAllowed { get; } =
        ["", "fulltime", "parttime", "contract", "temporary", "internship", "perdiem", "other", "volunteer"];

    public SourceOptions Normalized()
    {
        var boards = SearchProfile.CleanList(Boards, 40).Select(b => b.ToLowerInvariant())
            .Where(b => BoardsAllowed.Contains(b)).Distinct().ToList();
        if (boards.Count == 0) boards = ["linkedin", "indeed"];
        var jobType = (JobType ?? "").Trim().ToLowerInvariant();
        if (!JobTypesAllowed.Contains(jobType)) jobType = "";
        return this with
        {
            Boards = boards,
            Terms = SearchProfile.CleanList(Terms, 100).Take(MaxTerms).ToList(),
            Description = (Description ?? "").Trim() is { Length: > 800 } longDescription
                ? longDescription[..800]
                : (Description ?? "").Trim(),
            Location = (Location ?? "").Trim(),
            ResultsPerTerm = Math.Clamp(ResultsPerTerm <= 0 ? 1000 : ResultsPerTerm, 1, MaxResultsPerTerm),
            JobsPerBatch = Math.Clamp(
                JobsPerBatch <= 0 ? Crawler.CrawlerOptions.DefaultBatchSize : JobsPerBatch,
                Crawler.CrawlerOptions.MinBatchSize,
                Crawler.CrawlerOptions.MaxBatchSize),
            HoursOld = HoursOld is > 0 ? Math.Clamp(HoursOld.Value, 1, 24 * 365) : null,
            JobType = jobType,
            IndeedCountry = string.IsNullOrWhiteSpace(IndeedCountry) ? "usa" : IndeedCountry.Trim().ToLowerInvariant(),
            FetchDescriptions = true,
            MaxDetailsPerRun = Math.Clamp(MaxDetailsPerRun, 0, 100),
        };
    }

    /// <summary>Locations searched when the options carry no explicit location.</summary>
    public string? ResolveLocation(SearchProfile profile) =>
        !string.IsNullOrWhiteSpace(Location)
            ? Location.Trim()
            : profile.Locations.Count > 0
                ? profile.Locations[0]
                : CountryNames.ForCode(profile.Country);
}

public static class CountryNames
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DE"] = "Germany", ["AT"] = "Austria", ["CH"] = "Switzerland", ["GB"] = "United Kingdom",
        ["UK"] = "United Kingdom", ["IE"] = "Ireland", ["FR"] = "France", ["NL"] = "Netherlands",
        ["BE"] = "Belgium", ["LU"] = "Luxembourg", ["ES"] = "Spain", ["PT"] = "Portugal",
        ["IT"] = "Italy", ["PL"] = "Poland", ["CZ"] = "Czechia", ["SK"] = "Slovakia",
        ["HU"] = "Hungary", ["RO"] = "Romania", ["BG"] = "Bulgaria", ["SE"] = "Sweden",
        ["NO"] = "Norway", ["DK"] = "Denmark", ["FI"] = "Finland", ["EE"] = "Estonia",
        ["LV"] = "Latvia", ["LT"] = "Lithuania", ["GR"] = "Greece", ["TR"] = "Türkiye",
        ["US"] = "United States", ["CA"] = "Canada", ["MX"] = "Mexico", ["BR"] = "Brazil",
        ["AR"] = "Argentina", ["AU"] = "Australia", ["NZ"] = "New Zealand", ["IN"] = "India",
        ["SG"] = "Singapore", ["JP"] = "Japan", ["KR"] = "South Korea", ["CN"] = "China",
        ["IL"] = "Israel", ["AE"] = "United Arab Emirates", ["SA"] = "Saudi Arabia",
        ["ZA"] = "South Africa", ["EG"] = "Egypt", ["NG"] = "Nigeria", ["KE"] = "Kenya",
        ["ID"] = "Indonesia", ["MY"] = "Malaysia", ["PH"] = "Philippines", ["TH"] = "Thailand",
        ["VN"] = "Vietnam", ["BD"] = "Bangladesh", ["PK"] = "Pakistan", ["UA"] = "Ukraine",
        ["RS"] = "Serbia", ["HR"] = "Croatia", ["SI"] = "Slovenia",
    };

    public static string? ForCode(string? code) =>
        string.IsNullOrWhiteSpace(code)
            ? null
            : Names.TryGetValue(code.Trim(), out var name) ? name : null;
}

public static class WorkspaceJson
{
    public static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            WriteIndented = false,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    public static SearchProfile ReadProfile(string? json) =>
        (string.IsNullOrWhiteSpace(json) ? new SearchProfile() : Deserialize<SearchProfile>(json)).Normalized();

    public static SourceOptions ReadSourceOptions(string? json) =>
        (string.IsNullOrWhiteSpace(json) ? new SourceOptions() : Deserialize<SourceOptions>(json)).Normalized();

    public static T Deserialize<T>(string json) where T : new() =>
        JsonSerializer.Deserialize<T>(json, Options) ?? new T();

    public static List<T> ReadList<T>(string? json) =>
        string.IsNullOrWhiteSpace(json) ? [] : JsonSerializer.Deserialize<List<T>>(json, Options) ?? [];

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);
}
