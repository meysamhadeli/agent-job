using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentJob.Api.Data;

namespace AgentJob.Api.Features.Listings;

/// <summary>Facts read from a public LinkedIn job page.</summary>
public sealed record LinkedInPageData(
    string? Description,
    string? CompanyLogo,
    string? JobLevel,
    string? JobType,
    string? JobFunction,
    string? CompanyIndustry,
    string? CompanyUrl = null);

public enum LinkedInPageStatus
{
    Ok,
    NotFound,
    RateLimited,
    Failed,
}

public sealed record LinkedInPageResult(LinkedInPageStatus Status, LinkedInPageData? Data, string? Error = null);

/// <summary>
/// Reads the public LinkedIn job page for one posting. JobSpy's preview records carry no company
/// logo or description for LinkedIn, and the guest search API rate-limits aggressively, so the
/// listing page itself is the only place those details can be filled in. Callers are responsible
/// for spacing the requests and stopping on HTTP 429.
/// </summary>
public partial class LinkedInJobPageClient(ILogger<LinkedInJobPageClient> logger)
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            // Never replay cookies: once LinkedIn hands out a bot-check or session cookie, reusing
            // it makes every later request fail with HTTP 999.
            UseCookies = false,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "Accept",
            "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9,de;q=0.8");
        return client;
    }

    /// <summary>Extracts the numeric LinkedIn job id from a listing's URL or JobSpy external id.</summary>
    public static string? JobIdFrom(Listing listing)
    {
        if (!string.IsNullOrWhiteSpace(listing.JobUrl))
        {
            var urlMatch = ViewPath().Match(listing.JobUrl);
            if (urlMatch.Success) return urlMatch.Groups[1].Value;
        }
        if (!string.IsNullOrWhiteSpace(listing.ExternalId))
        {
            // JobSpy stores LinkedIn ids as "li-4503080338".
            var idMatch = DigitRun().Match(listing.ExternalId);
            if (idMatch.Success) return idMatch.Value;
        }
        return null;
    }

    public virtual Task<LinkedInPageResult> FetchAsync(string jobId, CancellationToken cancellationToken = default) =>
        FetchUrlAsync($"https://www.linkedin.com/jobs/view/{jobId}", jobId, Parse, cancellationToken);

    /// <summary>
    /// Reads the company logo from a public LinkedIn company page
    /// (for example https://de.linkedin.com/company/hannover-re).
    /// </summary>
    public virtual Task<LinkedInPageResult> FetchCompanyAsync(string companyUrl, CancellationToken cancellationToken = default)
    {
        var clean = companyUrl.Split('?')[0].Trim();
        if (!clean.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) clean = "https://" + clean;
        return FetchUrlAsync(clean, clean, ParseCompanyData, cancellationToken);
    }

    private static LinkedInPageData? ParseCompanyData(string html)
    {
        var logo = ParseCompanyLogo(html);
        return logo is null ? null : new LinkedInPageData(null, logo, null, null, null, null);
    }

    private async Task<LinkedInPageResult> FetchUrlAsync(
        string url,
        string label,
        Func<string, LinkedInPageData?> parse,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseContentRead, cancellationToken);
            var code = (int)response.StatusCode;
            if (code is 429 or 999)
            {
                logger.LogWarning("LinkedIn page {Label} answered HTTP {Code}", label, code);
                return new LinkedInPageResult(LinkedInPageStatus.RateLimited, null, $"HTTP {code}");
            }
            if (response.StatusCode == HttpStatusCode.NotFound) return new LinkedInPageResult(LinkedInPageStatus.NotFound, null, "HTTP 404");
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("LinkedIn page {Label} answered HTTP {Code}", label, code);
                return new LinkedInPageResult(LinkedInPageStatus.Failed, null, $"HTTP {code}");
            }
            var html = await response.Content.ReadAsStringAsync(cancellationToken);
            var data = parse(html);
            if (data is null)
            {
                logger.LogDebug("LinkedIn page {Label} had no readable details", label);
                return new LinkedInPageResult(LinkedInPageStatus.NotFound, null, "The page had no readable details.");
            }
            return new LinkedInPageResult(LinkedInPageStatus.Ok, data);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new LinkedInPageResult(LinkedInPageStatus.Failed, null, "The request timed out.");
        }
        catch (HttpRequestException error)
        {
            return new LinkedInPageResult(LinkedInPageStatus.Failed, null, error.Message);
        }
    }

    /// <summary>Reads logo, description and job criteria out of a LinkedIn job page.</summary>
    public static LinkedInPageData? Parse(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var logo = ParseLogo(html);
        var description = ParseDescription(html);
        var criteria = ParseCriteria(html);
        if (logo is null && description is null && criteria.Count == 0) return null;
        criteria.TryGetValue("seniority level", out var level);
        criteria.TryGetValue("employment type", out var employment);
        criteria.TryGetValue("job function", out var function);
        criteria.TryGetValue("industries", out var industries);
        return new LinkedInPageData(
            description,
            logo,
            level?.ToLowerInvariant(),
            MapJobType(employment),
            function?.ToLowerInvariant(),
            industries,
            ParseCompanyUrl(html));
    }

    /// <summary>Reads the company page link the job page points at.</summary>
    private static string? ParseCompanyUrl(string html)
    {
        var normalized = html.Replace("\\/", "/");
        foreach (Match match in CompanyLink().Matches(normalized))
        {
            var url = WebUtility.HtmlDecode(match.Value).Trim();
            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return url.Split('?')[0];
        }
        return null;
    }

    /// <summary>
    /// Reads a company logo URL out of a public LinkedIn company page. The logo appears both in
    /// img tags and in the page's JSON data, with escaped slashes in the latter.
    /// </summary>
    public static string? ParseCompanyLogo(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var normalized = html.Replace("\\/", "/").Replace("\\u0026", "&");
        string? fallback = null;
        foreach (Match match in LogoUrl().Matches(normalized))
        {
            var url = WebUtility.HtmlDecode(match.Value).Trim();
            if (!url.Contains("company-logo", StringComparison.OrdinalIgnoreCase)) continue;
            if (url.Contains("company-logo_200_200", StringComparison.OrdinalIgnoreCase) ||
                url.Contains("company-logo_400_400", StringComparison.OrdinalIgnoreCase))
                return url;
            fallback ??= url;
        }
        return fallback;
    }

    /// <summary>Extracts the company slug from a LinkedIn company URL.</summary>
    public static string? CompanySlug(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var match = CompanyPath().Match(url);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string? ParseLogo(string html)
    {
        foreach (Match match in ImageTag().Matches(html))
        {
            var url = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
            if (!url.Contains("licdn.com", StringComparison.OrdinalIgnoreCase)) continue;
            if (!url.Contains("company-logo", StringComparison.OrdinalIgnoreCase)) continue;
            return url;
        }
        return null;
    }

    private static string? ParseDescription(string html)
    {
        const string marker = "show-more-less-html__markup";
        var index = html.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return null;
        var open = html.IndexOf('>', index);
        if (open < 0) return null;
        var start = open + 1;
        // Find the closing tag of the description container, allowing nested elements.
        var depth = 1;
        var position = start;
        while (position < html.Length)
        {
            var nextOpen = html.IndexOf("<div", position, StringComparison.OrdinalIgnoreCase);
            var nextClose = html.IndexOf("</div", position, StringComparison.OrdinalIgnoreCase);
            if (nextClose < 0) break;
            if (nextOpen >= 0 && nextOpen < nextClose)
            {
                depth++;
                position = nextOpen + 4;
                continue;
            }
            depth--;
            if (depth == 0) return Trim(HtmlToText(html[start..nextClose]));
            position = nextClose + 5;
        }
        var sectionEnd = html.IndexOf("</section", start, StringComparison.OrdinalIgnoreCase);
        var fallback = sectionEnd > start ? html[start..sectionEnd] : html[start..Math.Min(html.Length, start + 20000)];
        return Trim(HtmlToText(fallback));
    }

    private static Dictionary<string, string> ParseCriteria(string html)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in CriteriaItem().Matches(html))
        {
            var label = WebUtility.HtmlDecode(Tags().Replace(match.Groups[1].Value, " ")).Trim().ToLowerInvariant();
            var value = Trim(WebUtility.HtmlDecode(Tags().Replace(match.Groups[2].Value, " ")));
            if (label.Length == 0 || string.IsNullOrWhiteSpace(value) || result.ContainsKey(label)) continue;
            result[label] = value;
        }
        return result;
    }

    private static string? MapJobType(string? employmentType)
    {
        if (string.IsNullOrWhiteSpace(employmentType)) return null;
        var text = employmentType.ToLowerInvariant();
        if (text.Contains("full")) return "fulltime";
        if (text.Contains("part")) return "parttime";
        if (text.Contains("intern")) return "internship";
        if (text.Contains("contract")) return "contract";
        if (text.Contains("temp")) return "temporary";
        return null;
    }

    /// <summary>Converts the job description HTML to readable plain text.</summary>
    public static string HtmlToText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var text = html;
        text = BreakTag().Replace(text, "\n");
        text = ListItemTag().Replace(text, "• ");
        text = ClosingBlockTag().Replace(text, "\n");
        text = Tags().Replace(text, " ");
        text = WebUtility.HtmlDecode(text).Replace('\u00a0', ' ');
        var builder = new StringBuilder(text.Length);
        var blank = 0;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = Spaces().Replace(rawLine, " ").Trim();
            if (line.Length == 0)
            {
                blank++;
                if (blank > 1) continue;
                builder.Append('\n');
                continue;
            }
            blank = 0;
            builder.Append(line).Append('\n');
        }
        return builder.ToString().Trim('\n');
    }

    private static string? Trim(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var value = text.Trim();
        return value.Length > 20000 ? value[..20000] : value;
    }

    [GeneratedRegex(@"/jobs/view/(\d+)")]
    private static partial Regex ViewPath();

    [GeneratedRegex(@"\d{6,}")]
    private static partial Regex DigitRun();

    [GeneratedRegex(@"<img[^>]*data-delayed-url=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex ImageTag();

    [GeneratedRegex(@"https://media\.licdn\.com/[^""''\s<>\\]+", RegexOptions.IgnoreCase)]
    private static partial Regex LogoUrl();

    [GeneratedRegex(@"https://[a-z0-9\-]+\.linkedin\.com/company/[^""''\s<>\\]+", RegexOptions.IgnoreCase)]
    private static partial Regex CompanyLink();

    [GeneratedRegex(@"/company/([^/?#]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CompanyPath();

    [GeneratedRegex(
        @"<h3[^>]*description__job-criteria-subheader[^>]*>(.*?)</h3>\s*<span[^>]*>(.*?)</span>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CriteriaItem();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BreakTag();

    [GeneratedRegex(@"<li[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ListItemTag();

    [GeneratedRegex(@"</(p|div|li|ul|ol|h[1-6]|tr|section)>", RegexOptions.IgnoreCase)]
    private static partial Regex ClosingBlockTag();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"[ \t]+")]
    private static partial Regex Spaces();
}

/// <summary>Copies facts read from a LinkedIn job page onto a stored listing.</summary>
public static class LinkedInPageMapping
{
    public static void Apply(Listing listing, LinkedInPageData data, bool includeDescription)
    {
        if (!string.IsNullOrWhiteSpace(data.CompanyLogo)) listing.CompanyLogo = data.CompanyLogo;
        if (!string.IsNullOrWhiteSpace(data.CompanyUrl) && string.IsNullOrWhiteSpace(listing.CompanyUrl))
            listing.CompanyUrl = data.CompanyUrl;
        if (includeDescription && string.IsNullOrWhiteSpace(listing.Description) && !string.IsNullOrWhiteSpace(data.Description))
            listing.Description = data.Description;
        if (!string.IsNullOrWhiteSpace(data.JobLevel) && string.IsNullOrWhiteSpace(listing.JobLevel))
            listing.JobLevel = data.JobLevel;
        if (!string.IsNullOrWhiteSpace(data.JobType) && string.IsNullOrWhiteSpace(listing.JobType))
            listing.JobType = data.JobType;
        if (!string.IsNullOrWhiteSpace(data.CompanyIndustry) && string.IsNullOrWhiteSpace(listing.CompanyIndustry))
            listing.CompanyIndustry = data.CompanyIndustry;
        listing.RawJson = MergeRawJson(listing.RawJson, data);
    }

    /// <summary>
    /// Adds the job criteria that the listing reader shows to the stored raw record. The preview
    /// record from the LinkedIn search does not contain them.
    /// </summary>
    public static string MergeRawJson(string? rawJson, LinkedInPageData data)
    {
        JsonObject? root = null;
        if (!string.IsNullOrWhiteSpace(rawJson))
        {
            try
            {
                root = JsonNode.Parse(rawJson) as JsonObject;
            }
            catch (JsonException)
            {
                root = null;
            }
        }
        root ??= new JsonObject();
        SetIfMissing(root, "company_logo", data.CompanyLogo);
        SetIfMissing(root, "company_url", data.CompanyUrl);
        SetIfMissing(root, "job_level", data.JobLevel);
        SetIfMissing(root, "job_function", data.JobFunction);
        SetIfMissing(root, "company_industry", data.CompanyIndustry);
        return root.ToJsonString();
    }

    private static void SetIfMissing(JsonObject root, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (root.TryGetPropertyValue(name, out var existing) && existing is not null)
        {
            var text = existing.ToString();
            if (!string.IsNullOrWhiteSpace(text) && text != "null") return;
        }
        root[name] = value;
    }
}
