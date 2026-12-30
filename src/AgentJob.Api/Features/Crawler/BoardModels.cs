using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentJob.Api.Features.Listings;

namespace AgentJob.Api.Features.Crawler;

/// <summary>What one board scraper collected: the jobs plus its error and warning messages.</summary>
public sealed record BoardScrapeResult(List<CrawlerJob> Jobs, List<string> Warnings, string? Error = null);

/// <summary>Raised for a board request that returned an error status or unreadable JSON.</summary>
public sealed class BoardRequestException(string message) : Exception(message);

/// <summary>
/// The country table and Indeed constants: canonical names, aliases and Indeed country
/// codes/subdomains/languages.
/// </summary>
public static class JobBoardCountries
{
    private static readonly string[] CanonicalValues =
    [
        "argentina", "australia", "austria", "bahrain", "belgium", "brazil", "canada", "chile", "china",
        "colombia", "costa rica", "czech republic", "denmark", "ecuador", "egypt", "finland", "france",
        "germany", "greece", "hong kong", "hungary", "india", "indonesia", "ireland", "israel", "italy",
        "japan", "kuwait", "luxembourg", "malaysia", "mexico", "morocco", "netherlands", "new zealand",
        "nigeria", "norway", "oman", "pakistan", "panama", "peru", "philippines", "poland", "portugal",
        "qatar", "romania", "saudi arabia", "singapore", "south africa", "south korea", "spain", "sweden",
        "switzerland", "taiwan", "thailand", "türkiye", "ukraine", "united arab emirates", "uk", "usa",
        "uruguay", "venezuela", "vietnam",
    ];

    private static readonly HashSet<string> Known = new(CanonicalValues, StringComparer.Ordinal);

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["czechia"] = "czech republic",
        ["turkey"] = "türkiye",
        ["uae"] = "united arab emirates",
        ["united kingdom"] = "uk",
        ["us"] = "usa",
        ["united states"] = "usa",
    };

    private static readonly Dictionary<string, string> IndeedCodes = new(StringComparer.Ordinal)
    {
        ["argentina"] = "AR", ["australia"] = "AU", ["austria"] = "AT", ["bahrain"] = "BH", ["belgium"] = "BE",
        ["brazil"] = "BR", ["canada"] = "CA", ["chile"] = "CL", ["china"] = "CN", ["colombia"] = "CO",
        ["costa rica"] = "CR", ["czech republic"] = "CZ", ["denmark"] = "DK", ["ecuador"] = "EC",
        ["egypt"] = "EG", ["finland"] = "FI", ["france"] = "FR", ["germany"] = "DE", ["greece"] = "GR",
        ["hong kong"] = "HK", ["hungary"] = "HU", ["india"] = "IN", ["indonesia"] = "ID", ["ireland"] = "IE",
        ["israel"] = "IL", ["italy"] = "IT", ["japan"] = "JP", ["kuwait"] = "KW", ["luxembourg"] = "LU",
        ["malaysia"] = "MY", ["mexico"] = "MX", ["morocco"] = "MA", ["netherlands"] = "NL",
        ["new zealand"] = "NZ", ["nigeria"] = "NG", ["norway"] = "NO", ["oman"] = "OM", ["pakistan"] = "PK",
        ["panama"] = "PA", ["peru"] = "PE", ["philippines"] = "PH", ["poland"] = "PL", ["portugal"] = "PT",
        ["qatar"] = "QA", ["romania"] = "RO", ["saudi arabia"] = "SA", ["singapore"] = "SG",
        ["south africa"] = "ZA", ["south korea"] = "KR", ["spain"] = "ES", ["sweden"] = "SE",
        ["switzerland"] = "CH", ["taiwan"] = "TW", ["thailand"] = "TH", ["türkiye"] = "TR",
        ["ukraine"] = "UA", ["united arab emirates"] = "AE", ["uk"] = "GB", ["usa"] = "US",
        ["uruguay"] = "UY", ["venezuela"] = "VE", ["vietnam"] = "VN",
    };

    private static readonly Dictionary<string, string> Languages = new(StringComparer.Ordinal)
    {
        ["AR"] = "es", ["AT"] = "de", ["BE"] = "nl", ["BR"] = "pt", ["CH"] = "de", ["CL"] = "es",
        ["CN"] = "zh", ["CO"] = "es", ["CR"] = "es", ["CZ"] = "cs", ["DE"] = "de", ["DK"] = "da",
        ["EC"] = "es", ["ES"] = "es", ["FI"] = "fi", ["FR"] = "fr", ["GR"] = "el", ["HU"] = "hu",
        ["ID"] = "id", ["IL"] = "he", ["IT"] = "it", ["JP"] = "ja", ["KR"] = "ko", ["LU"] = "fr",
        ["MA"] = "fr", ["MX"] = "es", ["NL"] = "nl", ["NO"] = "nb", ["PA"] = "es", ["PE"] = "es",
        ["PL"] = "pl", ["PT"] = "pt", ["RO"] = "ro", ["SE"] = "sv", ["TH"] = "th", ["TR"] = "tr",
        ["TW"] = "zh", ["UA"] = "uk", ["UY"] = "es", ["VE"] = "es", ["VN"] = "vi",
    };

    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim().ToLowerInvariant();
        if (Aliases.TryGetValue(text, out var alias)) text = alias;
        return Known.Contains(text) ? text : null;
    }

    /// <summary>Displays the location for one country value.</summary>
    public static string? Display(string? country)
    {
        if (string.IsNullOrWhiteSpace(country)) return null;
        var raw = country.Trim();
        var canonical = Normalize(raw);
        if (canonical is null) return raw;
        if (canonical is "usa" or "uk") return canonical.ToUpperInvariant();
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(canonical);
    }

    public static string? IndeedCode(string? country)
    {
        var canonical = Normalize(country);
        return canonical is not null && IndeedCodes.TryGetValue(canonical, out var code) ? code : null;
    }

    public static string? CountryFromIndeedCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        foreach (var (country, countryCode) in IndeedCodes)
            if (string.Equals(countryCode, code.Trim(), StringComparison.OrdinalIgnoreCase)) return country;
        return null;
    }

    public static string IndeedLanguage(string code) =>
        Languages.TryGetValue(code, out var language) ? language : "en";

    public static string IndeedSubdomain(string country, string code)
    {
        var canonical = Normalize(country);
        if (canonical is "malaysia") return "malaysia";
        if (canonical is "uk") return "uk";
        if (canonical is "usa") return "www";
        return code.ToLowerInvariant();
    }

    public static bool IsUsa(string? country) => Normalize(country) is "usa";

    public static bool IsJapan(string? country) => Normalize(country) is "japan";
}

/// <summary>The JobType values and the Indeed/Xing code tables.</summary>
public static class JobBoardJobTypes
{
    public static readonly IReadOnlySet<string> Values = new HashSet<string>(StringComparer.Ordinal)
    {
        "fulltime", "parttime", "contract", "temporary", "internship", "perdiem", "other", "volunteer",
    };

    public const string PermanentKey = "5QWDV";
    public const string RemoteKey = "DSQF7";
    public const string HybridKey = "PAXZC";

    private static readonly Dictionary<string, string[]> IndeedCodes = new(StringComparer.Ordinal)
    {
        ["fulltime"] = ["CF3CP"],
        ["parttime"] = ["75GKK"],
        ["contract"] = ["NJXCK", "T9BXE", "T65DZ"],
        ["internship"] = ["VDTG7"],
        ["temporary"] = ["4HKF7", "CJWTS"],
        ["perdiem"] = ["TQKYQ"],
        ["volunteer"] = ["UXQZ8"],
    };

    private static readonly Dictionary<string, string> IndeedByCode =
        IndeedCodes.SelectMany(pair => pair.Value.Select(code => (code, pair.Key)))
            .ToDictionary(item => item.code, item => item.Key, StringComparer.Ordinal);

    public static string[] IndeedKeysFor(string? jobType) =>
        jobType is not null && IndeedCodes.TryGetValue(jobType, out var keys) ? keys : [];

    public static string? IndeedTypeFromKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        return IndeedByCode.TryGetValue(key, out var type) ? type : null;
    }

    public static string? TypeFromValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim().ToLowerInvariant();
        return Values.Contains(text) ? text : null;
    }

    /// <summary>Maps a schema.org employmentType value ("FULL_TIME", "PART_TIME", …) to a job type.</summary>
    public static string? XingTypeFromEmploymentType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var key = value.Trim().ToLowerInvariant().Replace("_", "").Replace("-", "").Replace(" ", "");
        return key switch
        {
            "fulltime" => "fulltime",
            "parttime" => "parttime",
            "contractor" or "contract" => "contract",
            "temporary" => "temporary",
            "intern" or "internship" => "internship",
            "perdiem" => "perdiem",
            "volunteer" => "volunteer",
            "other" => "other",
            _ => null,
        };
    }

    /// <summary>LinkedIn employment type conversion (lowercase, hyphens removed).</summary>
    public static string? LinkedInType(string? employmentType)
    {
        if (string.IsNullOrWhiteSpace(employmentType)) return null;
        var text = employmentType.Trim().ToLowerInvariant().Replace("-", "", StringComparison.Ordinal);
        return Values.Contains(text) ? text : null;
    }
}

/// <summary>Text helpers shared by the board scrapers.</summary>
public static partial class JobBoardText
{
    private static readonly HashSet<string> RemoteKeywords = new(StringComparer.Ordinal)
    {
        "remote", "work from home", "wfh",
    };

    public static string? StripTags(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var text = WebUtility.HtmlDecode(TagOnly().Replace(html, " ")).Replace('\u00a0', ' ');
        text = Spaces().Replace(text, " ").Trim();
        return text.Length == 0 ? null : text;
    }

    public static (string? Description, string? Emails) DescriptionFields(string? html)
    {
        if (html is null) return (null, null);
        var text = JobPostingPageClient.HtmlToText(html).Trim();
        if (text.Length == 0) text = "";
        var emails = ExtractEmails(html);
        return (text.Length == 0 ? null : text, emails);
    }

    public static (string? Description, string? Emails) LinkedInDescriptionFields(string? html)
    {
        if (html is null) return (null, null);
        var text = LinkedInJobPageClient.HtmlToText(html).Trim();
        var emails = ExtractEmails(html);
        return (text.Length == 0 ? null : text, emails);
    }

    public static string? ExtractEmails(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emails = new List<string>();
        foreach (Match match in Email().Matches(text))
            if (seen.Add(match.Value)) emails.Add(match.Value);
        return emails.Count == 0 ? null : string.Join(", ", emails);
    }

    /// <summary>Parses a LinkedIn location card into a display string.</summary>
    public static string? ParseLinkedInLocation(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var value = text.Trim();
        var parts = value.Split(", ", StringSplitOptions.None);
        if (parts.Length == 3) return JoinLocation(parts[0], parts[1], parts[2]);
        if (parts.Length == 2)
        {
            var city = parts[0];
            var last = parts[1];
            if (StateCode().IsMatch(last)) return JoinLocation(city, last, "usa");
            return JoinLocation(city, null, last);
        }
        return JobBoardCountries.Normalize(value) is null ? value : JobBoardCountries.Display(value);
    }

    public static string? IndeedLocation(string? city, string? state, string? countryCode)
    {
        var country = countryCode is not null
            ? JobBoardCountries.CountryFromIndeedCode(countryCode) ?? countryCode
            : null;
        return JoinLocation(city, state, country);
    }

    public static string? JoinLocation(string? city, string? state, string? country)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(city)) parts.Add(city.Trim());
        if (!string.IsNullOrWhiteSpace(state)) parts.Add(state.Trim());
        if (!string.IsNullOrWhiteSpace(country))
        {
            var shown = JobBoardCountries.Display(country);
            if (!string.IsNullOrWhiteSpace(shown)) parts.Add(shown);
        }
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    public static bool IsLinkedInRemote(string title, string? location)
    {
        var text = (title + " " + (location ?? "")).ToLowerInvariant();
        return RemoteKeywords.Any(keyword => text.Contains(keyword, StringComparison.Ordinal));
    }

    public static string TitleCase(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(value.Trim().ToLowerInvariant());
    }

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagOnly();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}")]
    private static partial Regex Email();

    [GeneratedRegex(@"^[A-Z]{2}$")]
    private static partial Regex StateCode();
}

/// <summary>Annualises and serialises CrawlerJob records.</summary>
public static class CrawlerJobMapper
{
    private static readonly Dictionary<string, decimal> AnnualFactors = new(StringComparer.Ordinal)
    {
        ["hourly"] = 2080,
        ["daily"] = 260,
        ["weekly"] = 52,
        ["monthly"] = 12,
        ["yearly"] = 1,
    };

    public static CrawlerJob Annualise(CrawlerJob job)
    {
        var interval = job.SalaryInterval?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(interval) || interval == "yearly" || !AnnualFactors.TryGetValue(interval, out var factor))
            return job;
        return job with
        {
            SalaryInterval = "yearly",
            SalaryMin = job.SalaryMin is null ? null : Math.Round(job.SalaryMin.Value * factor, 2),
            SalaryMax = job.SalaryMax is null ? null : Math.Round(job.SalaryMax.Value * factor, 2),
        };
    }

    public static CrawlerJob WithRawJson(CrawlerJob job)
    {
        var row = new Dictionary<string, object?>();
        void Add(string name, object? value)
        {
            if (value is null) return;
            if (value is string text && string.IsNullOrWhiteSpace(text)) return;
            row[name] = value;
        }

        Add("id", job.Id);
        Add("site", job.Site);
        Add("job_url", job.JobUrl);
        Add("job_url_direct", job.JobUrlDirect);
        Add("title", job.Title);
        Add("company", job.Company);
        Add("location", job.Location);
        Add("date_posted", job.DatePosted?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Add("job_type", job.JobType);
        var hasPay = job.SalaryMin is not null || job.SalaryMax is not null;
        Add("salary_source", hasPay ? job.SalarySource ?? "direct_data" : null);
        Add("interval", job.SalaryInterval);
        Add("min_amount", job.SalaryMin);
        Add("max_amount", job.SalaryMax);
        Add("currency", job.SalaryCurrency);
        row["is_remote"] = job.IsRemote;
        Add("job_level", job.JobLevel);
        Add("job_function", job.JobFunction);
        Add("listing_type", job.ListingType);
        Add("emails", job.Emails);
        Add("description", job.Description);
        Add("company_industry", job.CompanyIndustry);
        Add("company_url", job.CompanyUrl);
        Add("company_logo", job.CompanyLogo);
        Add("company_url_direct", job.CompanyUrlDirect);
        Add("company_addresses", job.CompanyAddresses);
        Add("company_num_employees", job.CompanyNumEmployees);
        Add("company_revenue", job.CompanyRevenue);
        Add("company_description", job.CompanyDescription);
        Add("skills", job.Skills);
        Add("experience_range", job.ExperienceRange);
        Add("company_rating", job.CompanyRating);
        Add("company_reviews_count", job.CompanyReviewsCount);
        Add("vacancy_count", job.VacancyCount);
        Add("work_from_home_type", job.WorkFromHomeType);
        return job with { RawJson = JsonSerializer.Serialize(row) };
    }
}

/// <summary>Board failure messages shared by the direct scrapers.</summary>
public static class JobBoardErrors
{
    /// <summary>
    /// Indeed answers HTTP 403/429 with "Indeed does not provide services in your region." when
    /// the network's country isn't served. Retrying is pointless: the address itself is refused,
    /// so the scan reports this as a board error instead of a rate limit it waits out.
    /// </summary>
    public static string? RegionBlock(string? body) =>
        body is not null && body.Contains("does not provide services in your region", StringComparison.OrdinalIgnoreCase)
            ? "it does not provide services in your region (this network is outside its countries); add a proxy in a supported country in Settings → Proxy"
            : null;

    public static string StatusError(int code, string? body = null)
    {
        if (RegionBlock(body) is { } region) return region;
        return $"response status code {code}{(code is 403 or 429 ? " (blocked: use a proxy)" : "")}";
    }
}

/// <summary>Tolerant readers for the JSON board responses.</summary>
public static class JobBoardJson
{
    public static JsonElement? Child(JsonElement? parent, string name)
    {
        if (parent is not { ValueKind: JsonValueKind.Object } element) return null;
        if (!element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Undefined ? null : value;
    }

    public static string? String(JsonElement? parent, string name)
    {
        var value = Child(parent, name);
        if (value is null) return null;
        return value.Value.ValueKind switch
        {
            JsonValueKind.String => value.Value.GetString(),
            JsonValueKind.Number => value.Value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    public static decimal? Number(JsonElement? parent, string name)
    {
        var value = Child(parent, name);
        if (value is null) return null;
        if (value.Value.ValueKind == JsonValueKind.Number && value.Value.TryGetDecimal(out var number)) return number;
        if (value.Value.ValueKind == JsonValueKind.String &&
            decimal.TryParse(value.Value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    public static int? Int(JsonElement? parent, string name)
    {
        var number = Number(parent, name);
        return number is null ? null : (int)Math.Round(number.Value);
    }

    public static long? Long(JsonElement? parent, string name)
    {
        var number = Number(parent, name);
        return number is null ? null : (long)Math.Round(number.Value);
    }

    public static bool Bool(JsonElement? parent, string name) =>
        Child(parent, name) is { ValueKind: JsonValueKind.True };

    public static IEnumerable<JsonElement> Array(JsonElement? parent, string name)
    {
        var value = Child(parent, name);
        if (value is { ValueKind: JsonValueKind.Array })
            foreach (var item in value.Value.EnumerateArray())
                yield return item;
    }

    public static string? Raw(JsonElement? value)
    {
        if (value is null) return null;
        return value.Value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => value.Value.GetString(),
            _ => value.Value.GetRawText(),
        };
    }

    public static string? RawText(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => element.GetString(),
            _ => element.GetRawText(),
        };
}
