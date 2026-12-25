using System.Globalization;
using System.Text.Json;

namespace AgentJob.Api.JobSpy;

public sealed record McpServerInfo(string Name, string Version);

public sealed record JobSpySearchRequest
{
    public string SearchTerm { get; init; } = "";
    public string? Location { get; init; }
    public List<string> Sites { get; init; } = ["linkedin"];
    public int ResultsWanted { get; init; } = 25;
    public int Offset { get; init; }
    public int? HoursOld { get; init; }
    public bool RemoteOnly { get; init; }
    public bool EasyApplyOnly { get; init; }
    public string? JobType { get; init; }
    public string IndeedCountry { get; init; } = "usa";
    public bool FetchDescriptions { get; init; }
}

public sealed record JobSpySearchResponse(
    string SearchId,
    Dictionary<string, int> Counts,
    List<JobSpyJob> Jobs,
    Dictionary<string, string> Errors,
    Dictionary<string, List<string>> Warnings);

public sealed record JobSpyDetailsResponse(List<JobSpyJob> Jobs, List<string> NotFound);

public sealed record JobSpyJob
{
    public string Id { get; init; } = "";
    public string Site { get; init; } = "";
    public string JobUrl { get; init; } = "";
    public string? JobUrlDirect { get; init; }
    public string Title { get; init; } = "";
    public string Company { get; init; } = "";
    public string? Location { get; init; }
    public DateOnly? DatePosted { get; init; }
    public string? DatePostedText { get; init; }
    public string? JobType { get; init; }
    public bool IsRemote { get; init; }
    public string? JobLevel { get; init; }
    public string? JobFunction { get; init; }
    public string? Description { get; init; }
    public string? Emails { get; init; }
    public string? Skills { get; init; }
    public string? CompanyUrl { get; init; }
    public string? CompanyIndustry { get; init; }
    public string? CompanyLogo { get; init; }
    public string? SalarySource { get; init; }
    public string? SalaryInterval { get; init; }
    public decimal? SalaryMin { get; init; }
    public decimal? SalaryMax { get; init; }
    public string? SalaryCurrency { get; init; }
    public string? WorkFromHomeType { get; init; }
    public string? ExperienceRange { get; init; }
    public string RawJson { get; init; } = "{}";
}

/// <summary>Maps JobSpy's JSON records to typed jobs, tolerating missing and mistyped fields.</summary>
public static class JobSpyParser
{
    public static JobSpySearchResponse ParseSearch(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JobSpyMcpException("JobSpy returned an unexpected search response.");

        var searchId = ReadString(root, "search_id") ?? "";
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("counts", out var countsElement) && countsElement.ValueKind == JsonValueKind.Object)
            foreach (var property in countsElement.EnumerateObject())
                if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var count))
                    counts[property.Name] = count;

        var jobs = new List<JobSpyJob>();
        if (root.TryGetProperty("jobs", out var jobsElement) && jobsElement.ValueKind == JsonValueKind.Array)
            foreach (var item in jobsElement.EnumerateArray()) jobs.Add(ParseJob(item));

        var errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("errors", out var errorsElement) && errorsElement.ValueKind == JsonValueKind.Object)
            foreach (var property in errorsElement.EnumerateObject())
            {
                var value = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()
                    : property.Value.GetRawText();
                if (!string.IsNullOrWhiteSpace(value)) errors[property.Name] = value;
            }

        var warnings = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("warnings", out var warningsElement) && warningsElement.ValueKind == JsonValueKind.Object)
            foreach (var property in warningsElement.EnumerateObject())
            {
                var list = new List<string>();
                if (property.Value.ValueKind == JsonValueKind.Array)
                    foreach (var item in property.Value.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                            list.Add(item.GetString()!);
                if (list.Count > 0) warnings[property.Name] = list;
            }

        return new JobSpySearchResponse(searchId, counts, jobs, errors, warnings);
    }

    public static JobSpyDetailsResponse ParseDetails(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JobSpyMcpException("JobSpy returned an unexpected details response.");
        var jobs = new List<JobSpyJob>();
        if (root.TryGetProperty("jobs", out var jobsElement) && jobsElement.ValueKind == JsonValueKind.Array)
            foreach (var item in jobsElement.EnumerateArray()) jobs.Add(ParseJob(item));
        var notFound = new List<string>();
        if (root.TryGetProperty("not_found", out var notFoundElement) && notFoundElement.ValueKind == JsonValueKind.Array)
            foreach (var item in notFoundElement.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) notFound.Add(item.GetString()!);
        return new JobSpyDetailsResponse(jobs, notFound);
    }

    public static JobSpyJob ParseJob(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return new JobSpyJob();
        var raw = element.GetRawText();
        var dateText = ReadString(element, "date_posted");
        return new JobSpyJob
        {
            Id = ReadString(element, "id") ?? "",
            Site = (ReadString(element, "site") ?? "").ToLowerInvariant(),
            JobUrl = ReadString(element, "job_url") ?? "",
            JobUrlDirect = NullIfEmpty(ReadString(element, "job_url_direct")),
            Title = ReadString(element, "title") ?? "",
            Company = ReadString(element, "company") ?? "",
            Location = NullIfEmpty(ReadString(element, "location")),
            DatePostedText = NullIfEmpty(dateText),
            DatePosted = ParseDate(dateText),
            JobType = NullIfEmpty(ReadString(element, "job_type")),
            IsRemote = ReadBool(element, "is_remote"),
            JobLevel = NullIfEmpty(ReadString(element, "job_level")),
            JobFunction = NullIfEmpty(ReadString(element, "job_function")),
            Description = NullIfEmpty(ReadString(element, "description")),
            Emails = ReadJoined(element, "emails"),
            Skills = ReadJoined(element, "skills"),
            CompanyUrl = NullIfEmpty(ReadString(element, "company_url")),
            CompanyIndustry = NullIfEmpty(ReadString(element, "company_industry")),
            CompanyLogo = NullIfEmpty(ReadString(element, "company_logo")),
            SalarySource = NullIfEmpty(ReadString(element, "salary_source")),
            SalaryInterval = NullIfEmpty(ReadString(element, "interval")),
            SalaryMin = ReadDecimal(element, "min_amount"),
            SalaryMax = ReadDecimal(element, "max_amount"),
            SalaryCurrency = NullIfEmpty(ReadString(element, "currency")),
            WorkFromHomeType = NullIfEmpty(ReadString(element, "work_from_home_type")),
            ExperienceRange = NullIfEmpty(ReadString(element, "experience_range")),
            RawJson = raw,
        };
    }

    public static DateOnly? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
            return exact;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            return DateOnly.FromDateTime(parsed.UtcDateTime);
        if (text.Contains("ago", StringComparison.OrdinalIgnoreCase))
        {
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && int.TryParse(parts[0], out var amount))
            {
                var unit = parts[1].ToLowerInvariant();
                var today = DateOnly.FromDateTime(DateTime.UtcNow);
                if (unit.StartsWith("hour", StringComparison.Ordinal) || unit.StartsWith("minute", StringComparison.Ordinal)) return today;
                if (unit.StartsWith("day", StringComparison.Ordinal)) return today.AddDays(-amount);
                if (unit.StartsWith("week", StringComparison.Ordinal)) return today.AddDays(-7 * amount);
                if (unit.StartsWith("month", StringComparison.Ordinal)) return today.AddMonths(-amount);
            }
        }
        return null;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? ReadString(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    private static string? ReadJoined(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Array)
        {
            var items = value.EnumerateArray()
                .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : item.GetRawText())
                .Where(item => !string.IsNullOrWhiteSpace(item)).ToList();
            return items.Count == 0 ? null : string.Join(", ", items);
        }
        return NullIfEmpty(ReadString(element, name));
    }

    private static bool ReadBool(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out var value)) return false;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String => bool.TryParse(value.GetString(), out var parsed) && parsed,
            _ => false,
        };
    }

    private static decimal? ReadDecimal(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String &&
            decimal.TryParse(value.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value)) return true;
        foreach (var property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        value = default;
        return false;
    }
}
