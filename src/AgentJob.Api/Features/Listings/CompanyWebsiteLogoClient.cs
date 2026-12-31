using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Crawler;
using Microsoft.Extensions.Options;

namespace AgentJob.Api.Features.Listings;

/// <summary>What an application page on an ATS portal reveals about the employer.</summary>
public sealed record ApplyPageInfo(string? Logo, string? CompanyWebsite);

/// <summary>
/// Finds a company picture for employers whose board record carries none. Indeed and Glassdoor
/// leave <c>company_logo</c> empty for many small employers, so the picture comes from:
/// 1. the employer's own website (apple-touch-icon / icon link, then the public favicon services),
/// 2. the application page on an ATS portal (Personio, Greenhouse, join.com, Ashby, …), whose
///    page header carries the employer's uploaded logo — the same picture the boards show.
/// Board and social hosts are never used: their icon is the portal's logo.
/// </summary>
public partial class CompanyWebsiteLogoClient(
    ILogger<CompanyWebsiteLogoClient> logger,
    IOptions<CrawlerOptions>? crawler = null)
{
    /// <summary>
    /// Board, social and applicant-tracking hosts: their icon is the portal's logo, not the
    /// employer's, so a URL on these hosts is never used to find a company picture.
    /// </summary>
    private static readonly string[] IgnoredHosts =
    [
        "indeed.com", "linkedin.com", "glassdoor.com", "stepstone.de", "stepstone.at", "stepstone.ch",
        "xing.com", "kununu.com", "monster.com", "ziprecruiter.com", "google.com", "facebook.com",
        "twitter.com", "x.com", "instagram.com", "youtube.com", "github.com", "microsoft.com",
        "softgarden.de", "softgarden.io", "heyrecruit.de", "personio.de", "personio.com",
        "greenhouse.io", "lever.co", "smartrecruiters.com", "workday.com", "myworkdayjobs.com",
        "successfactors.com", "successfactors.eu", "sap.com", "taleo.net", "icims.com",
        "jobvite.com", "recruitee.com", "join.com", "onlyfy.com", "dpersonnel.com",
        "bewerber-portal.de", "jobware.de", "kimeta.de", "jobvector.de", "honeypot.io",
        "experteer.com", "absolventa.de", "stellenanzeigen.de", "meinestadt.de", "jobbörse.de",
    ];

    /// <summary>Job boards and social profiles: a link on these hosts is never an employer page.</summary>
    private static readonly string[] BoardHosts =
    [
        "indeed.com", "linkedin.com", "glassdoor.com", "stepstone.de", "stepstone.at", "stepstone.ch",
        "xing.com", "kununu.com", "monster.com", "ziprecruiter.com", "google.com", "facebook.com",
        "twitter.com", "x.com", "instagram.com", "youtube.com",
    ];

    /// <summary>Image URLs from these hosts are badges or widgets, not the employer's logo.</summary>
    private static readonly string[] IgnoredImageHosts = ["kununu.com", "widgets.kununu.com", "static.softgarden.de"];

    /// <summary>
    /// Words that mark a picture as decoration rather than the company mark. "social" alone is
    /// not enough: Personio keeps the employer logo under /logos/{id}/social/, so only the
    /// explicit social-share variants are rejected.
    /// </summary>
    private static readonly string[] BannerWords =
        ["banner", "header", "cover", "hero", "ogimages", "wide", "share", "org-theme-social", "share-Image"];

    /// <summary>One client per proxy address of Settings → Proxy, rotated per read.</summary>
    private readonly ProxyHttpClients _clients = new(CreateClient, crawler);

    private static HttpClient CreateClient(string? proxy)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            Proxy = proxy is null ? SystemProxySwitch.Instance : CrawlerProxy.For(proxy),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,image/*,*/*;q=0.8");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "de-DE,de;q=0.9,en;q=0.8");
        return client;
    }

    /// <summary>
    /// The company website host for a listing URL. Board links, social profiles and ATS portals
    /// return null: their icon is the portal's logo, not the employer's.
    /// </summary>
    public static string? DomainFrom(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var text = url.Trim();
        if (text.StartsWith("//", StringComparison.Ordinal)) text = "https:" + text;
        if (!text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return null;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return null;
        var host = uri.Host.ToLowerInvariant().TrimEnd('.');
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
        if (host.Length < 4 || !host.Contains('.')) return null;
        foreach (var ignored in IgnoredHosts)
            if (host == ignored || host.EndsWith("." + ignored, StringComparison.Ordinal)) return null;
        return host;
    }

    /// <summary>
    /// The company's own website host for a listing: the employer site the board recorded, or
    /// the apply page host when it carries the employer's name (career subdomains of the
    /// company). Third-party ATS portals return null so their icon never becomes the logo.
    /// </summary>
    public static string? CompanySiteFor(Listing listing)
    {
        var direct = DomainFrom(listing.CompanyUrlDirect);
        if (direct is not null) return direct;
        var apply = ApplyPageFor(listing);
        var host = DomainFrom(apply);
        if (host is not null && HostMatchesCompany(host, listing.Company)) return host;
        return null;
    }

    /// <summary>
    /// True when the host shares a distinctive word with the company name: "loco-soft.at" for
    /// "Loco-Soft Austria", "karriere.d-velop.de" for "d.velop AG". Third-party hosts such as
    /// "k62872.coveto.de" or "jobs.ashbyhq.com" never match.
    /// </summary>
    public static bool HostMatchesCompany(string? domain, string? company)
    {
        if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(company)) return false;
        var host = domain.ToLowerInvariant();
        var parts = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var labels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            if (part.Length < 4 || part is "www" or "com" or "net" or "org" or "jobs" or "job" or "karriere"
                or "career" or "careers" or "bewerbung" or "recruiting" or "portal" or "stellenangebote")
                continue;
            labels.Add(part);
        }
        if (labels.Count == 0) return false;
        var normalized = new StringBuilder();
        foreach (var ch in company.Normalize(NormalizationForm.FormKC).ToLowerInvariant())
            normalized.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
        foreach (var word in normalized.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.Length < 4) continue;
            if (word is "gmbh" or "deutschland" or "germany" or "group" or "holding" or "international" or "software" or "solutions" or "systems" or "technologies" or "services" or "consulting" or "digital" or "company") continue;
            foreach (var label in labels)
            {
                // "velop" in "dvelop"? The host drops punctuation: check either direction.
                if (label == word || label.Contains(word, StringComparison.Ordinal) || word.Contains(label, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True when a URL sits on a job board or social profile rather than on an employer or an
    /// applicant tracking portal: those links are never the employer's own posting page.
    /// </summary>
    public static bool IsJobBoardHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var text = url.Trim();
        if (text.StartsWith("//", StringComparison.Ordinal)) text = "https:" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.ToLowerInvariant();
        foreach (var board in BoardHosts)
            if (host == board || host.EndsWith("." + board, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// The application page a listing opens (an external ATS portal for board listings). Returns
    /// null when the only known links are the job board pages themselves.
    /// </summary>
    public static string? ApplyPageFor(Listing listing)
    {
        foreach (var candidate in new[] { listing.DirectUrl, listing.JobUrl })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var text = candidate.Trim();
            if (!text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                !text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) continue;
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) continue;
            var host = uri.Host.ToLowerInvariant();
            var board = false;
            foreach (var ignored in BoardHosts)
                if (host == ignored || host.EndsWith("." + ignored, StringComparison.Ordinal))
                {
                    board = true;
                    break;
                }
            if (board) continue;
            return text;
        }
        return null;
    }

    /// <summary>
    /// Reads an application page on an ATS portal: the employer logo it shows, and the company
    /// website the page's structured job data names (used when the page carries no logo image).
    /// </summary>
    public virtual async Task<ApplyPageInfo?> ReadApplyPageAsync(string url, CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await _clients.Next().GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            var finalUrl = response.RequestMessage?.RequestUri?.ToString() ?? url;
            var html = await ReadLimitedAsync(response, 400_000, cancellationToken);
            return new ApplyPageInfo(
                ResolveLogoFromHtml(html, finalUrl),
                ResolveCompanyWebsiteFromHtml(html, finalUrl));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException)
        {
            logger.LogDebug("Apply page {Url} could not be read for a logo: {Error}", url, error.Message);
            return null;
        }
    }

    /// <summary>
    /// Picks the employer logo out of a page: a logo image wins, then the employer logo the job
    /// posting's structured data names, then an og:image/twitter:image that is a logo. Widgets,
    /// badges, banners and social share pictures are rejected so the avatar shows the company.
    /// </summary>
    public static string? ResolveLogoFromHtml(string? html, string? baseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var candidates = new List<(int Score, string Href)>();
        foreach (Match match in ImageTag().Matches(html))
        {
            var tag = match.Value;
            var src = WebUtility.HtmlDecode(AttributeValue(tag, "src") ?? "").Trim();
            if (src.Length == 0 || src.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
            var resolved = Resolve(src, baseUrl);
            if (resolved is null || !IsUsableImage(resolved)) continue;
            var path = resolved.ToLowerInvariant();
            if (path.Contains("benefit") || path.Contains("icon") || path.Contains("frame") || path.Contains("sprite")) continue;
            if (!path.Contains("logo")) continue;
            if (BannerWords.Any(word => path.Contains(word))) continue;
            var score = 80;
            if (path.Contains("logo-l") || path.Contains("logo_l") || path.Contains("logo-400") || path.Contains("400x400")) score += 10;
            if (path.Contains("logo-s") || path.Contains("logo_s") || path.Contains("logo-32") || path.Contains("logo-16")) score -= 20;
            candidates.Add((score, resolved));
        }
        // Structured job data (JSON-LD hiringOrganization.logo) and the portal's own logo field:
        // Ashby, Greenhouse and others render the company mark only from that data.
        foreach (Match match in LdJsonTag().Matches(html))
        {
            var script = match.Groups["v"].Value.Replace("\\/", "/").Replace("\\u0026", "&");
            foreach (Match logo in StructuredLogo().Matches(script))
            {
                var value = WebUtility.HtmlDecode(logo.Groups["v"].Value).Trim();
                var resolved = Resolve(value, baseUrl);
                if (resolved is null || !IsUsableImage(resolved)) continue;
                if (BannerWords.Any(word => resolved.Contains(word, StringComparison.OrdinalIgnoreCase))) continue;
                candidates.Add((70, resolved));
            }
        }
        foreach (Match logo in StructuredLogo().Matches(html))
        {
            // Portals also embed the logo in their own JSON payload, not only in JSON-LD.
            var value = WebUtility.HtmlDecode(logo.Groups["v"].Value.Replace("\\/", "/")).Trim();
            var resolved = Resolve(value, baseUrl);
            if (resolved is null || !IsUsableImage(resolved)) continue;
            if (!resolved.Contains("logo", StringComparison.OrdinalIgnoreCase)) continue;
            if (BannerWords.Any(word => resolved.Contains(word, StringComparison.OrdinalIgnoreCase))) continue;
            candidates.Add((65, resolved));
        }
        foreach (Match match in MetaImageTag().Matches(html))
        {
            var value = WebUtility.HtmlDecode(AttributeValue(match.Value, "content") ?? "").Trim();
            if (value.Length == 0 || value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
            var resolved = Resolve(value, baseUrl);
            if (resolved is null || !IsUsableImage(resolved)) continue;
            var lower = resolved.ToLowerInvariant();
            // Only a picture the page itself labels as a logo is safe: social share images and
            // header banners are decoration, not the company mark.
            var score = 0;
            if (lower.Contains("logo")) score = 60;
            else if (lower.Contains("favicon_apple")) score = 55;
            if (score == 0) continue;
            if (BannerWords.Any(word => lower.Contains(word))) continue;
            candidates.Add((score, resolved));
        }
        if (candidates.Count == 0) return null;
        return candidates.OrderByDescending(item => item.Score).ThenBy(item => item.Href.Length).First().Href;
    }

    /// <summary>
    /// The employer's own website as the job posting's structured data states it
    /// (hiringOrganization.sameAs), so a posting without a company link still finds its logo.
    /// </summary>
    public static string? ResolveCompanyWebsiteFromHtml(string? html, string? baseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var text = html.Replace("\\/", "/");
        foreach (Match match in SameAs().Matches(text))
        {
            var value = WebUtility.HtmlDecode(match.Groups["v"].Value).Trim();
            var resolved = Resolve(value, baseUrl);
            var domain = DomainFrom(resolved);
            if (domain is not null) return $"https://{domain}/";
        }
        return null;
    }

    private static bool IsUsableImage(string url)
    {
        if (url.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)) return false;
        if (url.Contains("tracker", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var ignored in IgnoredImageHosts)
            if (url.Contains(ignored, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>
    /// Finds a square company picture URL for a website domain: the site's own touch icon when
    /// it declares one, otherwise the public favicon services. Returns null when nothing works.
    /// </summary>
    public virtual async Task<string?> FindAsync(string domain, CancellationToken cancellationToken = default)
    {
        var site = domain.Contains("://", StringComparison.Ordinal) ? domain : $"https://{domain}/";
        var icon = await FindSiteIconAsync(site, cancellationToken);
        if (icon is not null) return icon;
        if (await ExistsAsync($"https://www.google.com/s2/favicons?domain={Uri.EscapeDataString(domain)}&sz=128", cancellationToken))
            return $"https://www.google.com/s2/favicons?domain={Uri.EscapeDataString(domain)}&sz=128";
        var duckDuckGo = $"https://icons.duckduckgo.com/ip3/{Uri.EscapeDataString(domain)}.ico";
        if (await ExistsAsync(duckDuckGo, cancellationToken)) return duckDuckGo;
        return null;
    }

    private async Task<string?> FindSiteIconAsync(string siteUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _clients.Next().GetAsync(siteUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            var html = await ReadLimitedAsync(response, 300_000, cancellationToken);
            return ResolveIconFromHtml(html, siteUrl);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException)
        {
            logger.LogDebug("Company website {Url} could not be read for a logo: {Error}", siteUrl, error.Message);
            return null;
        }
    }

    private async Task<bool> ExistsAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _clients.Next().GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode) return false;
            var type = response.Content.Headers.ContentType?.MediaType ?? "";
            return type.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException)
        {
            return false;
        }
    }

    private static async Task<string> ReadLimitedAsync(HttpResponseMessage response, int limit, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var buffer = new char[8192];
        var builder = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
        {
            builder.Append(buffer, 0, read);
            if (builder.Length >= limit) break;
        }
        return builder.ToString();
    }

    /// <summary>
    /// Reads the best square company icon out of a page's head: apple-touch-icon first (usually
    /// the clean logo at 180 px), then a plain icon link, skipping tiny 16/32 px favicons when a
    /// larger one exists.
    /// </summary>
    public static string? ResolveIconFromHtml(string? html, string? baseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var candidates = new List<(int Score, string Href)>();
        foreach (Match match in LinkTag().Matches(html))
        {
            var tag = match.Value;
            var rel = AttributeValue(tag, "rel")?.ToLowerInvariant() ?? "";
            if (!rel.Contains("icon", StringComparison.Ordinal)) continue;
            var href = WebUtility.HtmlDecode(AttributeValue(tag, "href") ?? "").Trim();
            if (href.Length == 0) continue;
            var resolved = Resolve(href, baseUrl);
            if (resolved is null) continue;
            var score = ScoreRel(rel, tag, resolved);
            if (score > 0) candidates.Add((score, resolved));
        }
        if (candidates.Count == 0) return null;
        return candidates.OrderByDescending(item => item.Score).ThenBy(item => item.Href.Length).First().Href;
    }

    private static int ScoreRel(string rel, string tag, string resolved)
    {
        var score = rel.Contains("apple-touch-icon", StringComparison.Ordinal) ? 100 : 40;
        foreach (Match size in SizeAttribute().Matches(tag))
        {
            foreach (var part in size.Groups["v"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var dims = part.Split('x');
                if (dims.Length == 2 && int.TryParse(dims[0], out var width) && int.TryParse(dims[1], out var height))
                    score += Math.Min(width, height) / 10;
            }
        }
        if (resolved.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) score += 15;
        if (resolved.EndsWith(".ico", StringComparison.OrdinalIgnoreCase)) score -= 10;
        // A tiny default favicon says little about the company; only use it when nothing else exists.
        if (score <= 30) return 10;
        return score;
    }

    private static string? Resolve(string href, string? baseUrl)
    {
        if (href.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return null;
        if (href.StartsWith("//", StringComparison.Ordinal)) return "https:" + href;
        if (href.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return href;
        if (href.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "https://" + href[7..];
        if (baseUrl is null) return null;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var root)) return null;
        return Uri.TryCreate(root, href, out var combined) ? combined.ToString() : null;
    }

    private static string? AttributeValue(string tag, string name)
    {
        var match = Regex.Match(tag, $@"\s{Regex.Escape(name)}\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s>]+))",
            RegexOptions.IgnoreCase);
        return match.Success ? match.Groups["v"].Value : null;
    }

    [GeneratedRegex(@"<link\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex LinkTag();

    [GeneratedRegex(@"<img\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ImageTag();

    [GeneratedRegex(@"<script\b[^>]*application/ld\+json[^>]*>(?<v>.*?)</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LdJsonTag();

    [GeneratedRegex("\"(?:logo|logoUrl|logoSquareImageUrl|companyLogo)\"\\s*:\\s*\"(?<v>https?://[^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex StructuredLogo();

    [GeneratedRegex("\"sameAs\"\\s*:\\s*\"(?<v>https?://[^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex SameAs();

    [GeneratedRegex(@"<meta\b[^>]*(?:property|name)\s*=\s*[""'](?:og:image|twitter:image)[""'][^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex MetaImageTag();

    [GeneratedRegex(@"\ssizes\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s>]+))", RegexOptions.IgnoreCase)]
    private static partial Regex SizeAttribute();
}
