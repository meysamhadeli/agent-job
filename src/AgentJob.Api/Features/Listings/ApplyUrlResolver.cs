using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Applications;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Crawler;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace AgentJob.Api.Features.Listings;

/// <summary>
/// Finds the employer's own posting page for a listing that only carries a board link, so the
/// desk's Apply button leaves the job board. LinkedIn hides the external apply link from guests,
/// so the chain runs the other way round: the public LinkedIn company page names the employer
/// website, that site names its careers page, and the careers page names the posting — whose URL
/// is only stored after the page confirms it with its schema.org JobPosting data. When the site
/// crawl finds nothing (a careers area built in script, or a posting only a portal lists), a web
/// search for the posting title names candidate pages, checked the same way.
/// </summary>
public partial class ApplyUrlResolver(
    ILogger<ApplyUrlResolver> logger,
    LinkedInJobPageClient? pages = null,
    TimeProvider? time = null,
    HeadlessBrowser? browser = null,
    IOptions<CrawlerOptions>? crawler = null)
{
    /// <summary>One client per proxy address of Settings → Proxy, rotated per read.</summary>
    private readonly ProxyHttpClients _clients = new(CreateClient, crawler);
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, CompanySite> sites = new(StringComparer.Ordinal);

    /// <summary>How long a crawled company site is remembered before it is read again.</summary>
    private static readonly TimeSpan SiteAge = TimeSpan.FromHours(6);

    /// <summary>Careers pages read per company and posting pages checked per listing.</summary>
    private const int MaxCareerPages = 3;
    private const int MaxPostingChecks = 3;

    /// <summary>
    /// Links of a page: the address and the visible label, which is what carries the posting title
    /// on careers pages.
    /// </summary>
    public sealed record PageLink(string Url, string Label);

    /// <summary>The job links a company site published during one crawl.</summary>
    private sealed class CompanySite
    {
        public string? Website { get; set; }
        public List<PageLink> Jobs { get; } = [];
        public DateTimeOffset At { get; set; }
    }

    /// <summary>
    /// True when the listing has no apply page of its own yet and was not looked up recently:
    /// the board link is all it carries. A lookup that found nothing is repeated after
    /// <see cref="RecheckAge"/> since an employer publishes a posting a little later.
    /// </summary>
    public static bool NeedsLookup(Listing listing, DateTimeOffset? now = null) =>
        string.IsNullOrWhiteSpace(listing.DirectUrl) &&
        CompanyWebsiteLogoClient.ApplyPageFor(listing) is null &&
        (listing.ApplyUrlCheckedAt is null ||
         (now is not null && now.Value - listing.ApplyUrlCheckedAt.Value > RecheckAge));

    /// <summary>How long an unanswered lookup is remembered before it is tried again.</summary>
    private static readonly TimeSpan RecheckAge = TimeSpan.FromDays(7);

    /// <summary>
    /// Looks up the employer posting page of every listing in <paramref name="listings"/> that has
    /// none, and stores it as the listing's direct URL. A listing whose posting could not be found
    /// is remembered as checked so the next pass does not crawl the same site again. Returns the
    /// number of listings that got a direct URL. Employers are processed in parallel (one crawl of
    /// a company site at a time), because the cost is waiting for other hosts, not CPU.
    /// </summary>
    public async Task<int> FillAsync(
        IReadOnlyList<Listing> listings,
        LookupBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        var pagesBudget = budget ?? new LookupBudget(60, TimeSpan.FromSeconds(60), clock);
        var updated = 0;
        var looked = 0;
        var pending = listings.Where(listing => NeedsLookup(listing, clock.GetUtcNow())).ToList();
        if (pending.Count == 0) return 0;
        // Listings of the same employer share one company site crawl, so they stay together and
        // keep their order; different employers are looked up at the same time.
        var groups = pending
            .GroupBy(listing => CompanyLogoService.CompanyKey(listing.Company ?? "") is { Length: > 0 } key
                ? key
                : listing.Id.ToString())
            .ToList();
        // A web search and a few page reads per listing take up to a couple of minutes, so the
        // allowance also ends the work already running: otherwise the slowest lookup keeps the
        // whole scan waiting long after the budget ran out.
        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (pagesBudget.Window > TimeSpan.Zero) window.CancelAfter(pagesBudget.Remaining);
        try
        {
            await Parallel.ForEachAsync(
                groups,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = LookupParallelism,
                    CancellationToken = window.Token,
                },
                async (group, token) =>
                {
                    foreach (var listing in group)
                    {
                        if (pagesBudget.Exhausted) return;
                        token.ThrowIfCancellationRequested();
                        Interlocked.Increment(ref looked);
                        try
                        {
                            var lookup = await WebsiteAsync(listing, pagesBudget, token);
                            // A blocked or exhausted lookup is tried again later instead of being
                            // written down as "no employer page".
                            if (!lookup.Decided) continue;
                            listing.ApplyUrlCheckedAt = clock.GetUtcNow();
                            var website = lookup.Website;
                            if (website is not null) listing.CompanyUrlDirect ??= website;
                            var url = website is null
                                ? null
                                : await PostingAsync(website, listing, pagesBudget, token);
                            // A site that publishes no findable posting page (or none was known at all)
                            // still may have the posting indexed elsewhere, so the title is searched.
                            // Only a page whose own JobPosting data names the same role is stored: Apply
                            // has to open the job posting, never a careers overview or the site itself.
                            url ??= await SearchPostingAsync(listing, website, pagesBudget, token);
                            if (url is null) continue;
                            listing.DirectUrl = url;
                            Interlocked.Increment(ref updated);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception error)
                        {
                            logger.LogDebug("Apply page for {Title} at {Company} could not be found: {Error}",
                                listing.Title, listing.Company, error.Message);
                        }
                    }
                });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The allowance ran out: what was found so far is kept and the rest is looked up by the
            // background polish.
        }
        if (looked > 0)
            logger.LogInformation(
                "Apply page lookup checked {Looked} listing(s) in {Requests} request(s) and found {Updated} employer page(s)",
                looked, pagesBudget.Used, updated);
        return updated;
    }

    /// <summary>How many employers are looked up at the same time.</summary>
    private const int LookupParallelism = 4;

    /// <summary>
    /// The employer website for a listing: the one already stored, or the website the public
    /// LinkedIn company page links to. Read once per company and remembered for the run.
    /// <see cref="WebsiteLookup.Decided"/> is false when the answer is not final (LinkedIn blocked
    /// the company page or the request budget ran out), so the listing stays unmarked.
    /// </summary>
    private async Task<WebsiteLookup> WebsiteAsync(Listing listing, LookupBudget budget, CancellationToken cancellationToken)
    {
        var known = CompanyWebsiteLogoClient.DomainFrom(listing.CompanyUrlDirect);
        if (known is not null) return new WebsiteLookup("https://" + known + "/", true);
        var key = CompanyLogoService.CompanyKey(listing.Company);
        if (key.Length > 0 && sites.TryGetValue(key, out var cached) && cached.Website is { Length: > 0 } website)
            return new WebsiteLookup(website, true);
        if (pages is null) return new WebsiteLookup(null, true);
        if (string.IsNullOrWhiteSpace(listing.CompanyUrl) ||
            LinkedInJobPageClient.CompanySlug(listing.CompanyUrl) is null) return new WebsiteLookup(null, true);
        if (!budget.TryUse()) return new WebsiteLookup(null, false);
        var result = await pages.FetchCompanyAsync(listing.CompanyUrl, cancellationToken);
        if (result.Status is LinkedInPageStatus.RateLimited or LinkedInPageStatus.Failed)
            return new WebsiteLookup(null, false);
        var found = result.Status == LinkedInPageStatus.Ok ? SiteUrl(result.Data?.CompanyWebsite) : null;
        if (found is not null && key.Length > 0) SiteFor(key).Website = found;
        return new WebsiteLookup(found, true);
    }

    /// <summary>The employer website a listing resolved to, and whether the lookup was conclusive.</summary>
    private sealed record WebsiteLookup(string? Website, bool Decided);

    /// <summary>
    /// The employer website as an absolute address, or null when it is not a website (bundled
    /// back into a site URL the company page sometimes only names by host). Link shorteners are
    /// not a website either: they lead nowhere on their own.
    /// </summary>
    private static string? SiteUrl(string? website)
    {
        if (string.IsNullOrWhiteSpace(website)) return null;
        var text = website.Trim();
        if (!text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
            !text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) text = "https://" + text;
        var host = CompanyWebsiteLogoClient.DomainFrom(text);
        if (host is null) return null;
        if (ShortenerHosts.Contains(host)) return null;
        return text.EndsWith('/') ? text : text + "/";
    }

    /// <summary>Hosts that only redirect and so do not name the employer's own website.</summary>
    private static readonly HashSet<string> ShortenerHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "bit.ly", "tinyurl.com", "t.co", "lnkd.in", "goo.gl", "ow.ly", "buff.ly", "is.gd",
        "shorturl.at", "rb.gy", "cutt.ly", "t1p.de", "x.gd",
    };

    private CompanySite SiteFor(string key)
    {
        var site = sites.GetOrAdd(key, _ => new CompanySite());
        if (site.At != default && clock.GetUtcNow() - site.At > SiteAge)
        {
            site.Jobs.Clear();
            site.At = default;
        }
        return site;
    }

    /// <summary>
    /// The employer posting page on <paramref name="website"/>: the careers page is crawled once
    /// per company, the best matching job link is read and its JobPosting data has to name the
    /// same role before the URL is accepted.
    /// </summary>
    private async Task<string?> PostingAsync(
        string website,
        Listing listing,
        LookupBudget budget,
        CancellationToken cancellationToken)
    {
        var host = CompanyWebsiteLogoClient.DomainFrom(website);
        if (host is null) return null;
        var key = CompanyLogoService.CompanyKey(listing.Company);
        var site = SiteFor(key.Length > 0 ? key : host);
        if (site.At == default)
        {
            await CrawlAsync(website, host, site, budget, cancellationToken);
            site.At = clock.GetUtcNow();
        }
        if (site.Jobs.Count == 0) return null;

        var ranked = site.Jobs
            .Select(link => (Link: link, Score: TitleMatch(listing.Title, link.Label + " " + SlugText(link.Url))))
            .Where(entry => entry.Score >= 0.6)
            .OrderByDescending(entry => entry.Score)
            .Select(entry => entry.Link)
            .DistinctBy(link => link.Url)
            .Take(MaxPostingChecks)
            .ToList();
        foreach (var link in ranked)
        {
            if (!budget.TryUse()) break;
            var page = await FetchAsync(link.Url, cancellationToken);
            if (page is null) continue;
            var posting = JobPostingPageClient.PostingFromHtml(page.Html);
            if (posting is null) continue;
            var score = TitleMatch(listing.Title, posting.Title ?? link.Label);
            if (score < 0.5) continue;
            return page.Url;
        }
        return null;
    }

    /// <summary>True when the headless lookup browser is available to search the web.</summary>
    protected virtual bool CanSearch => browser is not null;

    /// <summary>
    /// Searches the web for the posting title and accepts the first result that is a real posting
    /// page of the employer: the page's structured job data has to name the same role, and the
    /// result has to sit on the employer's own site or a known applicant portal — an aggregator
    /// that republishes other companies' ads is not the employer's application page.
    /// </summary>
    private async Task<string?> SearchPostingAsync(
        Listing listing,
        string? website,
        LookupBudget budget,
        CancellationToken cancellationToken)
    {
        if (!CanSearch) return null;
        var query = SearchQuery(listing);
        if (query.Length == 0) return null;
        if (!budget.TryUse()) return null;
        var results = await SearchAsync(query, cancellationToken);
        var employerHost = CompanyWebsiteLogoClient.DomainFrom(website);
        var checks = 0;
        foreach (var result in results)
        {
            if (checks >= MaxPostingChecks) break;
            if (!IsEmployerPostingHost(result.Url, employerHost, listing.Company)) continue;
            if (TitleMatch(listing.Title, result.Label + " " + SlugText(result.Url)) < 0.4) continue;
            if (!budget.TryUse()) break;
            checks++;
            var page = await FetchAsync(result.Url, cancellationToken);
            if (page is null) continue;
            var posting = JobPostingPageClient.PostingFromHtml(page.Html);
            if (posting is null) continue;
            var score = TitleMatch(listing.Title, posting.Title ?? result.Label);
            if (score < 0.5) continue;
            return page.Url;
        }
        return null;
    }

    /// <summary>
    /// The search phrase for a posting: the title in quotes plus the employer name, since a bare
    /// title returns postings of other companies with the same words.
    /// </summary>
    public static string SearchQuery(Listing listing)
    {
        var title = (listing.Title ?? "").Replace("*", " ").Trim();
        if (title.Length == 0) return "";
        var company = (listing.Company ?? "").Split('|', ',')[0].Trim();
        var parts = new List<string> { "\"" + title + "\"" };
        if (company.Length > 0) parts.Add(company);
        return string.Join(' ', parts);
    }

    /// <summary>
    /// Runs the search in the automation browser: DuckDuckGo answers with the plain result links,
    /// Bing is the fallback and keeps its targets behind a redirect that is decoded here. Both
    /// refuse plain HTTP clients, which is why the browser is used.
    /// </summary>
    protected virtual async Task<List<PageLink>> SearchAsync(string query, CancellationToken cancellationToken)
    {
        if (browser is null) return [];
        var results = new List<PageLink>();
        var escaped = Uri.EscapeDataString(query);
        IPage? page = null;
        try
        {
            page = await browser.OpenPageAsync(cancellationToken);
            foreach (var (url, selector) in new[]
            {
                ($"https://duckduckgo.com/?q={escaped}&kl=de-de", "a[data-testid='result-title-a']"),
                ($"https://www.bing.com/search?q={escaped}&setlang=de", "li.b_algo h2 a"),
            })
            {
                try
                {
                    await page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 12000 });
                    await page.WaitForSelectorAsync(selector, new PageWaitForSelectorOptions { Timeout = 5000 });
                    var found = await page.EvalOnSelectorAllAsync<string[]>(selector, "els => els.map(e => (e.href||'') + '\\t' + (e.innerText||'').trim())");
                    foreach (var row in found)
                    {
                        var split = row.IndexOf('\t');
                        var href = DecodeSearchLink(split < 0 ? row : row[..split]);
                        var label = split < 0 ? "" : row[(split + 1)..];
                        if (href.Length == 0) continue;
                        results.Add(new PageLink(href, label));
                    }
                }
                catch (Exception error) when (error is PlaywrightException or TimeoutException)
                {
                    logger.LogDebug("Search for {Query} on {Url} gave nothing: {Error}", query, url, error.Message);
                }
                if (results.Count > 0) break;
            }
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException or InvalidOperationException)
        {
            logger.LogDebug("The apply page search for {Query} could not run: {Error}", query, error.Message);
        }
        finally
        {
            await browser.ClosePageAsync(page);
        }
        return results;
    }

    /// <summary>
    /// The target of a search result link: the address as is, or decoded out of Bing's
    /// <c>/ck/a?…&amp;u=a1&lt;base64&gt;</c> redirect.
    /// </summary>
    public static string DecodeSearchLink(string? href)
    {
        if (string.IsNullOrWhiteSpace(href)) return "";
        var text = href.Trim();
        if (text.Contains("bing.com/ck/a", StringComparison.OrdinalIgnoreCase))
        {
            var index = text.IndexOf("&u=a1", StringComparison.Ordinal);
            if (index >= 0)
            {
                var value = text[(index + 5)..];
                var end = value.IndexOf('&');
                if (end >= 0) value = value[..end];
                try
                {
                    var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(PadBase64(value)));
                    if (decoded.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return decoded;
                }
                catch (FormatException)
                {
                    return "";
                }
            }
            return "";
        }
        if (text.StartsWith("/url?q=", StringComparison.Ordinal))
        {
            text = Uri.UnescapeDataString(text[7..].Split('&')[0]);
        }
        return text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? text
            : "";
    }

    private static string PadBase64(string value)
    {
        var clean = value.Replace('-', '+').Replace('_', '/');
        return clean.PadRight(clean.Length + (4 - clean.Length % 4) % 4, '=');
    }

    /// <summary>
    /// Reads the employer website and its careers pages once and remembers every job link they
    /// publish. Nothing here is fatal: a site that blocks the read or publishes no jobs simply
    /// yields no further link.
    /// </summary>
    private async Task CrawlAsync(
        string website,
        string host,
        CompanySite site,
        LookupBudget budget,
        CancellationToken cancellationToken)
    {
        if (!budget.TryUse()) return;
        // The company page sometimes names a deep link (an imprint page, for example): the crawl
        // starts at the site origin so the navigation with the careers entry is in reach.
        var root = await FetchAsync(Origin(website) ?? website, cancellationToken);
        if (root is null) return;
        var links = Links(root.Html, root.Url);
        AddJobs(site, links, host);

        var careerPages = new List<string>();
        foreach (var link in links)
        {
            if (careerPages.Count >= MaxCareerPages) break;
            if (!IsCareerPage(link.Url, link.Label, host)) continue;
            if (careerPages.Contains(link.Url, StringComparer.OrdinalIgnoreCase)) continue;
            careerPages.Add(link.Url);
        }
        // A home page that names no careers area (or builds its menu in script) still usually
        // answers on the common addresses. Two are tried so the budget stays small.
        if (careerPages.Count == 0)
        {
            var origin = Origin(root.Url) ?? Root(host);
            foreach (var path in CommonCareerPaths)
            {
                if (careerPages.Count >= 2) break;
                careerPages.Add(origin + path);
            }
        }
        foreach (var address in careerPages)
        {
            if (!budget.TryUse()) break;
            var page = await FetchAsync(address, cancellationToken);
            if (page is null) continue;
            AddJobs(site, Links(page.Html, page.Url), host);
        }
    }

    /// <summary>Addresses employers commonly publish their job list on, in likely order.</summary>
    private static readonly string[] CommonCareerPaths =
        ["karriere", "careers", "jobs", "career", "en/career", "en/careers"];

    private static string? Origin(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? $"{uri.Scheme}://{uri.Authority}/"
            : null;

    private static string Root(string host) => "https://" + host + "/";

    private static void AddJobs(CompanySite site, List<PageLink> links, string host)
    {
        foreach (var link in links)
        {
            if (site.Jobs.Count >= 400) return;
            if (link.Label.Length < 4) continue;
            if (!IsJobHost(link.Url, host)) continue;
            if (site.Jobs.Any(existing => string.Equals(existing.Url, link.Url, StringComparison.OrdinalIgnoreCase)))
                continue;
            site.Jobs.Add(link);
        }
    }

    /// <summary>
    /// True when a search result can carry the employer's own posting page: the employer site
    /// itself, a known applicant portal, or — when no company website is known — a host that
    /// carries the employer's brand name.
    /// </summary>
    public static bool IsEmployerPostingHost(string url, string? host, string? company)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        if (CompanyWebsiteLogoClient.IsJobBoardHost(url)) return false;
        if (host is not null && IsJobHost(url, host)) return true;
        if (AtsDetector.Detect(url).Length > 0) return true;
        var brand = BrandLabel(uri.Host);
        if (brand is null || string.IsNullOrWhiteSpace(company)) return false;
        var employer = Compact(company);
        return employer.Contains(Compact(brand), StringComparison.Ordinal);
    }

    /// <summary>A name reduced to its letters and digits, for brand comparisons.</summary>
    private static string Compact(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var character in text.Normalize(NormalizationForm.FormKC).ToLowerInvariant())
            if (char.IsLetterOrDigit(character)) builder.Append(character);
        return builder.ToString();
    }

    /// <summary>
    /// True when a link is on the employer's own site (any subdomain) or on a known applicant
    /// tracking portal that publishes the employer's postings.
    /// </summary>
    public static bool IsJobHost(string url, string host)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        if (CompanyWebsiteLogoClient.IsJobBoardHost(url)) return false;
        var target = uri.Host.ToLowerInvariant();
        if (target == host || target.EndsWith("." + host, StringComparison.Ordinal) ||
            host.EndsWith("." + target, StringComparison.Ordinal)) return true;
        // Employers publish their jobs on a sibling domain as often as on a subdomain
        // (careers.example.com next to example.de), so the brand label is compared too.
        var brand = BrandLabel(host);
        if (brand is not null && brand == BrandLabel(target)) return true;
        return AtsDetector.Detect(url).Length > 0;
    }

    /// <summary>
    /// The brand label of a host: "berenberg" for both "careers.berenberg.com" and
    /// "www.berenberg.de". Null for hosts too short to be a brand.
    /// </summary>
    public static string? BrandLabel(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return null;
        var parts = host.ToLowerInvariant().TrimEnd('.').Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        var index = parts.Length - 2;
        // Second-level country domains (example.co.uk): the brand sits one label further up.
        if (parts.Length >= 3 && parts[^1].Length == 2 && parts[^2] is "co" or "com" or "org" or "net" or "ac") index--;
        var brand = parts[index];
        return brand.Length >= 4 ? brand : null;
    }

    /// <summary>
    /// True when a link leads to the employer's job list: the address or its label names a
    /// careers area.
    /// </summary>
    public static bool IsCareerPage(string url, string? label, string host)
    {
        if (!IsJobHost(url, host)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        // A careers subdomain (careers.example.com, jobs.example.de) is a job list whatever its
        // path or label says.
        if (CareerWords().IsMatch(uri.Host.ToLowerInvariant())) return true;
        var haystack = (uri.AbsolutePath + "/" + uri.Query + " " + (label ?? "")).ToLowerInvariant();
        return CareerWords().IsMatch(haystack);
    }

    /// <summary>
    /// The labels and addresses of the links on a page, resolved to absolute URLs and stripped of
    /// markup.
    /// </summary>
    public static List<PageLink> Links(string? html, string baseUrl)
    {
        var links = new List<PageLink>();
        if (string.IsNullOrWhiteSpace(html)) return links;
        foreach (Match match in AnchorTag().Matches(html))
        {
            var href = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
            if (href.Length == 0 || href.StartsWith('#') || href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
                href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
                href.StartsWith("tel:", StringComparison.OrdinalIgnoreCase)) continue;
            var label = WebUtility.HtmlDecode(Tags().Replace(match.Groups[2].Value, " "));
            label = Spaces().Replace(label, " ").Trim();
            var resolved = Resolve(href, baseUrl);
            if (resolved is null) continue;
            links.Add(new PageLink(resolved, label));
        }
        return links;
    }

    private static string? Resolve(string href, string baseUrl)
    {
        if (Uri.TryCreate(href, UriKind.Absolute, out var absolute))
            return absolute.Scheme is "http" or "https" ? absolute.ToString() : null;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var root)) return null;
        return Uri.TryCreate(root, href, out var combined) && combined.Scheme is "http" or "https"
            ? combined.ToString()
            : null;
    }

    /// <summary>
    /// How well the words of a posting title appear in the text of a candidate link. Answers 0
    /// when the listing has no title to compare against.
    /// </summary>
    public static double TitleMatch(string? title, string? candidate)
    {
        var wanted = Tokens(title);
        if (wanted.Count == 0) return 0;
        var offered = Tokens(candidate);
        if (offered.Count == 0) return 0;
        var matched = 0;
        foreach (var token in wanted)
            if (offered.Any(other => token == other ||
                (token.Length >= 5 && other.Length >= 5 &&
                 (token.StartsWith(other, StringComparison.Ordinal) || other.StartsWith(token, StringComparison.Ordinal)))))
                matched++;
        return (double)matched / wanted.Count;
    }

    /// <summary>The distinctive words of a job title, without seniority noise or gender markers.</summary>
    public static HashSet<string> Tokens(string? text)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text)) return tokens;
        foreach (Match match in Word().Matches(text.Normalize(NormalizationForm.FormKC).ToLowerInvariant()))
        {
            var word = match.Value;
            if (word.Length < 2) continue;
            if (NoiseWords.Contains(word)) continue;
            tokens.Add(word);
        }
        return tokens;
    }

    private static string SlugText(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? uri.AbsolutePath.Replace('-', ' ').Replace('_', ' ').Replace('/', ' ')
            : url;

    /// <summary>Words of a job ad title that carry no meaning for matching.</summary>
    private static readonly HashSet<string> NoiseWords = new(StringComparer.Ordinal)
    {
        "der", "die", "das", "den", "dem", "des", "und", "oder", "mit", "fur", "fuer", "bei", "als", "von",
        "zum", "zur", "im", "in", "am", "an", "auf", "aus", "ein", "eine", "einen", "einem", "einer",
        "the", "and", "or", "with", "for", "of", "to", "at", "a", "an", "m", "w", "d", "f", "x", "gn",
        "mwd", "mwdx", "div", "gmbh", "ag", "se", "kg", "und", "all", "remote", "hybrid",
    };

    protected virtual Task<FetchedPage?> FetchAsync(string url, CancellationToken cancellationToken) => FetchPageAsync(url, cancellationToken);

    private async Task<FetchedPage?> FetchPageAsync(string url, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        try
        {
            using var response = await _clients.Next().GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            var media = response.Content.Headers.ContentType?.MediaType ?? "";
            if (media.Length > 0 && !media.Contains("html", StringComparison.OrdinalIgnoreCase)) return null;
            var html = await ReadLimitedAsync(response, 500_000, cancellationToken);
            var finalUrl = response.RequestMessage?.RequestUri?.ToString() ?? url;
            return html.Length == 0 ? null : new FetchedPage(html, finalUrl);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException)
        {
            logger.LogDebug("Apply page candidate {Url} could not be read: {Error}", url, error.Message);
            return null;
        }
    }

    private static async Task<string> ReadLimitedAsync(
        HttpResponseMessage response,
        int maxChars,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8, false);
        var builder = new StringBuilder();
        var buffer = new char[16_384];
        while (builder.Length < maxChars)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maxChars - builder.Length)), cancellationToken);
            if (read <= 0) break;
            builder.Append(buffer, 0, read);
        }
        return builder.ToString();
    }

    private static HttpClient CreateClient(string? proxy)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            Proxy = proxy is null ? SystemProxySwitch.Instance : CrawlerProxy.For(proxy),
        };
        // Employer career sites are slow (large pages, many redirects), so the request holds
        // longer than the other page readers.
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,*/*;q=0.8");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "de-DE,de;q=0.9,en;q=0.8");
        return client;
    }

    /// <summary>A page read for the apply link lookup, with the address it ended up on.</summary>
    public sealed record FetchedPage(string Html, string Url);

    [GeneratedRegex("""<a\s[^>]*href\s*=\s*"([^"]+)"[^>]*>(.*?)</a>""", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AnchorTag();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Word();

    [GeneratedRegex(@"karriere|career|jobs?\b|jobangebot|stellen|stellenangebot|vacanc|bewerb|recruit|offene|position|join-us|work-with-us")]
    private static partial Regex CareerWords();
}
