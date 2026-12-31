using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Crawler;
using Microsoft.Extensions.Options;

namespace AgentJob.Api.Features.Listings;

/// <summary>Facts read from a public LinkedIn job page.</summary>
public sealed record LinkedInPageData(
    string? Description,
    string? CompanyLogo,
    string? JobLevel,
    string? JobType,
    string? JobFunction,
    string? CompanyIndustry,
    string? CompanyUrl = null,
    string? PostedText = null,
    string? ApplicantsText = null,
    int? ApplicantsCount = null,
    string? ListingType = null,
    string? WorkFromHomeType = null,
    string? CompanyWebsite = null,
    bool? EasyApply = null);

public enum LinkedInPageStatus
{
    Ok,
    NotFound,
    RateLimited,
    Failed,
}

public sealed record LinkedInPageResult(
    LinkedInPageStatus Status,
    LinkedInPageData? Data,
    string? Error = null,
    TimeSpan? RetryAfter = null);

/// <summary>
/// Reads the public LinkedIn job page for one posting. LinkedIn preview records carry no company
/// logo or description for LinkedIn, and the guest search API rate-limits aggressively, so the
/// listing page itself is the only place those details can be filled in. Callers are responsible
/// for spacing the requests and stopping on HTTP 429.
/// </summary>
public partial class LinkedInJobPageClient(
    ILogger<LinkedInJobPageClient> logger,
    LinkedInPageBrowser? browser = null,
    IOptions<CrawlerOptions>? crawler = null)
{
    /// <summary>
    /// One client per proxy address of Settings → Proxy: the page reads leave through the same
    /// exit the board search uses instead of the address the board just throttled.
    /// </summary>
    private readonly ProxyHttpClients _clients = new(CreateClient, crawler);

    /// <summary>
    /// Until when the plain requests are known to answer HTTP 429, so the automation browser is
    /// asked first instead of burning a request on a block that is already there.
    /// </summary>
    private DateTimeOffset _browserUntil = DateTimeOffset.MinValue;

    /// <summary>
    /// True when the automation browser can take a blocked page read right now. False in the
    /// Docker image (no Chromium): a 429 then ends the read instead of being retried.
    /// </summary>
    public virtual bool CanUseBrowser => browser?.CanRead == true;

    private static HttpClient CreateClient(string? proxy)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            // Short-lived connections: a pooled connection that LinkedIn has throttled keeps
            // answering HTTP 429 for its whole lifetime, while a fresh one walks past the block.
            PooledConnectionLifetime = TimeSpan.FromSeconds(20),
            // Never replay cookies: once LinkedIn hands out a bot-check or session cookie, reusing
            // it makes every later request fail with HTTP 999.
            UseCookies = false,
            Proxy = proxy is null ? SystemProxySwitch.Instance : CrawlerProxy.For(proxy),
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

    /// <summary>
    /// Drops the pooled connections after a rate limit, so the next read starts on a new
    /// connection instead of the one LinkedIn just answered with HTTP 429.
    /// </summary>
    private void ResetConnections() => _clients.Reset();

    /// <summary>Extracts the numeric LinkedIn job id from a listing's URL or external id.</summary>
    public static string? JobIdFrom(Listing listing)
    {
        if (!string.IsNullOrWhiteSpace(listing.JobUrl))
        {
            var urlMatch = ViewPath().Match(listing.JobUrl);
            if (urlMatch.Success) return urlMatch.Groups[1].Value;
        }
        if (!string.IsNullOrWhiteSpace(listing.ExternalId))
        {
            // LinkedIn ids are stored as "li-4503080338".
            var idMatch = DigitRun().Match(listing.ExternalId);
            if (idMatch.Success) return idMatch.Value;
        }
        return null;
    }

    public virtual async Task<LinkedInPageResult> FetchAsync(string jobId, CancellationToken cancellationToken = default)
    {
        var guestUrl = $"https://www.linkedin.com/jobs-guest/jobs/api/jobPosting/{jobId}";
        // LinkedIn's bot wall blocks this client's plain requests for a stretch of time after a
        // few reads, while the automation browser loads the same public fragment every time.
        // Once blocked, the browser is asked first and the plain client is only retried later.
        if (browser is { CanRead: true } && DateTimeOffset.UtcNow < _browserUntil)
        {
            var viaBrowser = await FetchInBrowserAsync(guestUrl, jobId, 429, Parse, cancellationToken);
            if (viaBrowser is { Status: LinkedInPageStatus.Ok }) return viaBrowser;
        }
        // The public guest posting fragment carries the same details as the job page (description,
        // logo, criteria, posting age, applicants) and answers in about a second instead of being
        // bounced to the sign-in wall, so it is read first. The job page stays the fallback.
        var guest = await FetchUrlAsync(guestUrl, jobId, Parse, cancellationToken);
        if (guest.Status is LinkedInPageStatus.Ok or LinkedInPageStatus.RateLimited) return guest;
        var page = await FetchUrlAsync($"https://www.linkedin.com/jobs/view/{jobId}", jobId, Parse, cancellationToken);
        return page.Status == LinkedInPageStatus.Ok ? page : guest;
    }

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
        var website = ParseCompanyWebsite(html);
        if (logo is null && website is null) return null;
        return new LinkedInPageData(null, logo, null, null, null, null, CompanyWebsite: website);
    }

    /// <summary>
    /// Reads the employer website a public LinkedIn company page links to. The page keeps the link
    /// behind its redirect endpoint (<c>?url=…&amp;trk=about_website</c>), so the target is decoded
    /// out of it. LinkedIn's own links are never returned.
    /// </summary>
    public static string? ParseCompanyWebsite(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var normalized = html.Replace("\\/", "/").Replace("\\u0026", "&");
        foreach (Match match in WebsiteLink().Matches(normalized))
        {
            var href = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
            var target = href;
            var index = href.IndexOf("url=", StringComparison.OrdinalIgnoreCase);
            if (index >= 0 && href.Contains("redir/redirect", StringComparison.OrdinalIgnoreCase))
            {
                var value = href[(index + 4)..];
                var end = value.IndexOf('&');
                if (end >= 0) value = value[..end];
                target = Uri.UnescapeDataString(value);
            }
            if (!target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                !target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) continue;
            if (target.Contains("linkedin.com", StringComparison.OrdinalIgnoreCase)) continue;
            if (target.Contains("licdn.com", StringComparison.OrdinalIgnoreCase)) continue;
            var query = target.IndexOf('?');
            if (query > 0) target = target[..query];
            return target.Trim();
        }
        return null;
    }

    private async Task<LinkedInPageResult> FetchUrlAsync(
        string url,
        string label,
        Func<string, LinkedInPageData?> parse,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _clients.Next().GetAsync(url, HttpCompletionOption.ResponseContentRead, cancellationToken);
            var code = (int)response.StatusCode;
            if (code is 429 or 999)
            {
                // LinkedIn's 429 is a JavaScript challenge page (Cloudflare), not a hard wall: the
                // automation browser runs the challenge and loads the same public page, so it is
                // tried before the read is given up as rate limited. The Retry-After header, when
                // LinkedIn sends one, tells the caller how long the block lasts.
                var retryAfter = response.Headers.RetryAfter?.Delta;
                ResetConnections();
                _browserUntil = DateTimeOffset.UtcNow.AddMinutes(10);
                var challenged = await FetchInBrowserAsync(url, label, code, parse, cancellationToken);
                if (challenged is not null) return challenged;
                logger.LogWarning(
                    "LinkedIn page {Label} answered HTTP {Code}{RetryAfter}",
                    label,
                    code,
                    retryAfter is null ? "" : $" (retry after {retryAfter.Value.TotalSeconds:0} s)");
                return new LinkedInPageResult(LinkedInPageStatus.RateLimited, null, $"HTTP {code}", retryAfter);
            }
            if (response.StatusCode == HttpStatusCode.NotFound) return new LinkedInPageResult(LinkedInPageStatus.NotFound, null, "HTTP 404");
            if (!response.IsSuccessStatusCode)
            {
                // LinkedIn rejects direct HttpClient calls with 403 from its bot wall; the
                // automation browser loads the same public page.
                var viaBrowser = await FetchInBrowserAsync(url, label, code, parse, cancellationToken);
                if (viaBrowser is not null) return viaBrowser;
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
            // The plain client is working again: stop going through the browser first.
            _browserUntil = DateTimeOffset.MinValue;
            return new LinkedInPageResult(LinkedInPageStatus.Ok, data);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            logger.LogDebug("LinkedIn page {Label} timed out", label);
            return new LinkedInPageResult(LinkedInPageStatus.Failed, null, "The request timed out.");
        }
        catch (HttpRequestException error)
        {
            logger.LogDebug("LinkedIn page {Label} request failed: {Error}", label, error.Message);
            return new LinkedInPageResult(LinkedInPageStatus.Failed, null, error.Message);
        }
    }

    private async Task<LinkedInPageResult?> FetchInBrowserAsync(
        string url,
        string label,
        int code,
        Func<string, LinkedInPageData?> parse,
        CancellationToken cancellationToken)
    {
        if (browser is not { CanRead: true }) return null;
        logger.LogInformation("LinkedIn page {Label} answered HTTP {Code}; reading it in the automation browser", label, code);
        var html = await browser.FetchHtmlAsync(url, cancellationToken);
        if (string.IsNullOrWhiteSpace(html)) return null;
        var data = parse(html);
        return data is null
            ? new LinkedInPageResult(LinkedInPageStatus.NotFound, null, "The page had no readable details.")
            : new LinkedInPageResult(LinkedInPageStatus.Ok, data);
    }

    /// <summary>Reads logo, description, criteria, posting age and applicant count out of a LinkedIn job page.</summary>
    public static LinkedInPageData? Parse(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var logo = ParseLogo(html);
        var description = ParseDescription(html);
        var criteria = ParseCriteria(html);
        var postedText = ParsePostedText(html);
        var applicantsText = ParseApplicantsText(html);
        var listingType = ParseListingType(html);
        var workMode = ParseWorkMode(html, description);
        var easyApply = ParseEasyApply(html);
        if (logo is null && description is null && criteria.Count == 0 && postedText is null &&
            applicantsText is null && listingType is null && workMode is null) return null;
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
            ParseCompanyUrl(html),
            postedText,
            applicantsText,
            ParseApplicantCount(applicantsText),
            listingType,
            workMode,
            EasyApply: easyApply);
    }

    /// <summary>
    /// Reads the apply button of the public job page: LinkedIn shows "Easy Apply" for postings
    /// applied to on LinkedIn and an offsite apply link for postings on the employer's site.
    /// </summary>
    public static bool? ParseEasyApply(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        if (html.Contains("apply-link-onsite", StringComparison.OrdinalIgnoreCase) ||
            html.Contains("apply-button__onsite-apply-icon", StringComparison.OrdinalIgnoreCase) ||
            html.Contains("Easy Apply", StringComparison.OrdinalIgnoreCase)) return true;
        if (html.Contains("apply-link-offsite", StringComparison.OrdinalIgnoreCase) ||
            html.Contains("apply-button__offsite-apply-icon", StringComparison.OrdinalIgnoreCase)) return false;
        return null;
    }

    /// <summary>Reads the relative age shown at the top of the page, for example "2 weeks ago".</summary>
    private static string? ParsePostedText(string html)
    {
        var match = PostedTimeText().Match(html);
        if (!match.Success) return null;
        return Trim(WebUtility.HtmlDecode(Tags().Replace(match.Groups[1].Value, " ")));
    }

    /// <summary>Reads the applicant caption, for example "136 applicants" or "Over 100 people clicked apply".</summary>
    private static string? ParseApplicantsText(string html)
    {
        var match = ApplicantsCaption().Match(html);
        if (!match.Success) return null;
        return Trim(WebUtility.HtmlDecode(Tags().Replace(match.Groups[1].Value, " ")));
    }

    /// <summary>Reads "136 applicants" or "Over 100 people clicked apply" into a number.</summary>
    public static int? ParseApplicantCount(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = ApplicantNumber().Match(text);
        if (!match.Success) return null;
        var digits = match.Groups[1].Value.Replace(",", "").Replace(".", "").Trim();
        return int.TryParse(digits, out var value) ? value : null;
    }

    private static string? ParseListingType(string html)
    {
        var end = html.IndexOf("description__text", StringComparison.OrdinalIgnoreCase);
        var top = end > 0 ? html[..end] : html[..Math.Min(html.Length, 40000)];
        if (top.Contains("Promoted by hirer", StringComparison.OrdinalIgnoreCase) ||
            top.Contains("topcard__flavor--promoted", StringComparison.OrdinalIgnoreCase))
            return "promoted";
        foreach (Match match in MetadataSpan().Matches(top))
        {
            var text = WebUtility.HtmlDecode(Tags().Replace(match.Groups[1].Value, " "));
            if (text.Contains("promoted", StringComparison.OrdinalIgnoreCase)) return "promoted";
            if (text.Contains("sponsored", StringComparison.OrdinalIgnoreCase)) return "sponsored";
        }
        return null;
    }

    private static string? ParseWorkMode(string html, string? description)
    {
        var match = TopcardLocation().Match(html);
        if (match.Success)
        {
            var text = WebUtility.HtmlDecode(Tags().Replace(match.Groups[1].Value, " "));
            var explicitMode = MatchWorkMode(text);
            if (explicitMode is not null) return explicitMode;
        }
        // The public job page has no workplace-type chip; the posting text is where German roles
        // usually state "hybrid". Remote/on-site stay unguess unless the page states them.
        if (!string.IsNullOrWhiteSpace(description) && HybridWord().IsMatch(description)) return "hybrid";
        return null;
    }

    private static string? MatchWorkMode(string text)
    {
        if (text.Contains("hybrid", StringComparison.OrdinalIgnoreCase)) return "hybrid";
        if (text.Contains("remote", StringComparison.OrdinalIgnoreCase)) return "remote";
        if (text.Contains("on-site", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("onsite", StringComparison.OrdinalIgnoreCase)) return "onsite";
        return null;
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

    /// <summary>
    /// Converts the job description HTML to readable plain text that keeps the posting's
    /// structure, like the LinkedIn page shows it: standalone bold lines and headings become
    /// "## " lines, inline bold becomes **text**, list items become "• " lines and blocks are
    /// separated by a blank line.
    /// </summary>
    public static string HtmlToText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var text = html;
        text = BreakPair().Replace(text, "\n\n");
        text = BreakTag().Replace(text, "\n");
        text = ListItemTag().Replace(text, "\n• ");
        text = ListItemClose().Replace(text, "\n");
        text = ListClose().Replace(text, "\n");
        text = ParagraphClose().Replace(text, "\n\n");
        text = ParagraphOpen().Replace(text, "\n");
        text = HeadingOpen().Replace(text, "\n## ");
        text = HeadingClose().Replace(text, "\n\n");
        text = BoldOpen().Replace(text, "\u0001");
        text = BoldClose().Replace(text, "\u0002");
        text = ClosingBlockTag().Replace(text, "\n");
        text = Tags().Replace(text, " ");
        text = WebUtility.HtmlDecode(text).Replace('\u00a0', ' ');
        // A bold span standing on its own line is how LinkedIn marks section headings.
        text = BoldHeadingSpan().Replace(text, match => "\n## " + Whitespace().Replace(match.Groups["t"].Value, " ").Trim() + "\n");
        text = BoldSpan().Replace(text, "**$1**");
        text = BoldMarker().Replace(text, "");
        var builder = new StringBuilder(text.Length);
        var blank = 0;
        var previous = "";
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
            // Bullet items belong to one list even when the page splits them across paragraphs.
            var bullet = line.StartsWith("• ", StringComparison.Ordinal);
            if (blank > 0 && bullet && previous.StartsWith("• ", StringComparison.Ordinal) &&
                builder.Length >= 2 && builder[^1] == '\n' && builder[^2] == '\n')
                builder.Length--;
            blank = 0;
            previous = line;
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
    [GeneratedRegex(@"<span[^>]*class=""[^""]*posted-time-ago__text[^""]*""[^>]*>(.*?)</span>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex PostedTimeText();

    [GeneratedRegex(@"<(?:figcaption|span|div)[^>]*class=""[^""]*num-applicants__caption[^""]*""[^>]*>(.*?)</(?:figcaption|span|div)>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ApplicantsCaption();

    [GeneratedRegex(@"(?:over|under)?\s*([\d][\d.,]*)\s*(?:applicants|people)", RegexOptions.IgnoreCase)]
    private static partial Regex ApplicantNumber();

    [GeneratedRegex(@"<span[^>]*class=""[^""]*topcard__flavor--bullet[^""]*""[^>]*>(.*?)</span>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TopcardLocation();

    [GeneratedRegex(@"<span[^>]*class=""[^""]*topcard__flavor--metadata[^""]*""[^>]*>(.*?)</span>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex MetadataSpan();

    [GeneratedRegex(@"\bhybrid(?:e[rs]?|es)?\s+(?:work|works|working|workplace|office|model|modell|role|position|setup|set-up|arbeiten|arbeitsmodell|arrangement)\b|\b(?:work|working|office|model|modell)\s+(?:is\s+|can\s+be\s+)?hybrid\b", RegexOptions.IgnoreCase)]
    private static partial Regex HybridWord();
    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BreakTag();

    [GeneratedRegex(@"<li[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ListItemTag();

    [GeneratedRegex(@"</(p|div|li|ul|ol|h[1-6]|tr|section)>", RegexOptions.IgnoreCase)]
    private static partial Regex ClosingBlockTag();

    [GeneratedRegex(@"<br\s*/?>\s*<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BreakPair();

    [GeneratedRegex(@"</li\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex ListItemClose();

    [GeneratedRegex(@"</(?:ul|ol)\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex ListClose();

    [GeneratedRegex(@"</p\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex ParagraphClose();

    [GeneratedRegex(@"<p(?:\s[^>]*)?>", RegexOptions.IgnoreCase)]
    private static partial Regex ParagraphOpen();

    [GeneratedRegex(@"<h[1-6](?:\s[^>]*)?>", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingOpen();

    [GeneratedRegex(@"</h[1-6]\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingClose();

    [GeneratedRegex(@"<(?:strong|b)(?:\s[^>]*)?>", RegexOptions.IgnoreCase)]
    private static partial Regex BoldOpen();

    [GeneratedRegex(@"</(?:strong|b)\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex BoldClose();

    [GeneratedRegex(@"(?:(?<=\n)|\A)[ \t]*\u0001(?<t>[^\u0002]+)\u0002[ \t]*(?=\n|\z)", RegexOptions.Singleline)]
    private static partial Regex BoldHeadingSpan();

    [GeneratedRegex(@"\u0001([^\u0002\n]+)\u0002")]
    private static partial Regex BoldSpan();

    [GeneratedRegex(@"[\u0001\u0002]")]
    private static partial Regex BoldMarker();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"[ \t]+")]
    private static partial Regex Spaces();

    [GeneratedRegex("href=\"([^\"]*trk=about_website[^\"]*)\"")]
    private static partial Regex WebsiteLink();
}

/// <summary>Copies facts read from a LinkedIn job page onto a stored listing.</summary>
public static class LinkedInPageMapping
{
    /// <summary>
    /// True when a description keeps the posting's structure (paragraph breaks, headings or
    /// bullet lines). LinkedIn descriptions can arrive as one run-on text, so this tells
    /// a structured LinkedIn page read apart from a flattened record.
    /// </summary>
    public static bool LooksStructured(string? text) =>
        !string.IsNullOrWhiteSpace(text) && (text.Contains('\n') || text.Contains('•'));

    public static void Apply(Listing listing, LinkedInPageData data, bool includeDescription)
    {
        if (!string.IsNullOrWhiteSpace(data.CompanyLogo)) listing.CompanyLogo = data.CompanyLogo;
        if (!string.IsNullOrWhiteSpace(data.CompanyUrl) && string.IsNullOrWhiteSpace(listing.CompanyUrl))
            listing.CompanyUrl = data.CompanyUrl;
        if (includeDescription && !string.IsNullOrWhiteSpace(data.Description) &&
            (string.IsNullOrWhiteSpace(listing.Description) ||
             (!LooksStructured(listing.Description) && LooksStructured(data.Description))))
            listing.Description = data.Description;
        if (!string.IsNullOrWhiteSpace(data.JobLevel) && string.IsNullOrWhiteSpace(listing.JobLevel))
            listing.JobLevel = data.JobLevel;
        if (!string.IsNullOrWhiteSpace(data.JobType) && string.IsNullOrWhiteSpace(listing.JobType))
            listing.JobType = data.JobType;
        if (!string.IsNullOrWhiteSpace(data.JobFunction) && string.IsNullOrWhiteSpace(listing.JobFunction))
            listing.JobFunction = data.JobFunction;
        if (!string.IsNullOrWhiteSpace(data.CompanyIndustry) && string.IsNullOrWhiteSpace(listing.CompanyIndustry))
            listing.CompanyIndustry = data.CompanyIndustry;
        if (!string.IsNullOrWhiteSpace(data.PostedText) && string.IsNullOrWhiteSpace(listing.PostedText))
            listing.PostedText = data.PostedText;
        if (!string.IsNullOrWhiteSpace(data.ApplicantsText))
        {
            // Applicant counts grow over time, so a newer page read replaces the old caption.
            listing.ApplicantsText = data.ApplicantsText;
            listing.ApplicantsCount = data.ApplicantsCount;
        }
        if (!string.IsNullOrWhiteSpace(data.ListingType) && string.IsNullOrWhiteSpace(listing.ListingType))
            listing.ListingType = data.ListingType;
        if (!string.IsNullOrWhiteSpace(data.WorkFromHomeType) && string.IsNullOrWhiteSpace(listing.WorkFromHomeType))
            listing.WorkFromHomeType = data.WorkFromHomeType;
        if (data.EasyApply is not null) listing.EasyApply = data.EasyApply;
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
        SetIfMissing(root, "posted_text", data.PostedText);
        SetIfMissing(root, "applicants_text", data.ApplicantsText);
        SetIfMissing(root, "listing_type", data.ListingType);
        SetIfMissing(root, "work_from_home_type", data.WorkFromHomeType);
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
