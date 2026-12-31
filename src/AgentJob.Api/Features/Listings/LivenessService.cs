using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Crawler;
using AgentJob.Api.Features.Dtos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentJob.Api.Features.Listings;

public sealed record LivenessCheckRequest(IReadOnlyList<Guid>? ListingIds, int? Limit);

public sealed record LivenessCheckBatchResultDto(int Checked, int Active, int Expired, int Uncertain);

public sealed record LivenessVerdict(string Status, string Reason);

/// <summary>
/// Checks whether a posting URL is still reachable and does not show a closed/expired
/// message. It uses plain HTTP first; blocked or unreadable pages are marked uncertain
/// instead of expired so a temporary barrier never discards a live listing.
/// </summary>
public sealed class LivenessService(
    IDbContextFactory<AgentJobDb> dbFactory,
    TimeProvider time,
    ILogger<LivenessService> logger,
    IOptions<CrawlerOptions>? crawler = null)
{
    /// <summary>One client per proxy address of Settings → Proxy, rotated per read.</summary>
    private readonly ProxyHttpClients _clients = new(CreateHttp, crawler);

    private static readonly Regex ExpiredRegex = new(
        """
        (?:
            \b(?:this|the)\s+(?:job|position|role|posting|vacancy|listing)\s+(?:is\s+)?no\s+longer\s+(?:available|open|active|accepting)
          | \b(?:job|position|vacancy|posting)\s+(?:is\s+)?no\s+longer\s+(?:available|open|active)
          | \bthis\s+job\s+has\s+expired
          | \bjob\s+posting\s+has\s+expired
          | \bno\s+longer\s+accepting\s+applications
          | \bapplications?\s+(?:have|are|is)\s+closed
          | \bthis\s+(?:job|role|position)(?:\s+listing)?\s+is\s+closed\b(?!-)
          | \bthe\s+job\s+you(?:'re|\s+are)\s+(?:looking|searching)\s+for\s+(?:may\s+|might\s+|could\s+)?(?:have\s+|has\s+)?closed
          | \bposition\s+(?:has\s+been\s+)?filled
          | \b(?:job|position|vacancy)\s+not\s+found
          | \bdiese\s+stelle\s+(?:ist\s+)?nicht\s+mehr\s+verfügbar
          | \bbewerbungsfrist\s+(?:ist\s+)?abgelaufen
          | \bjob\s+(?:is\s+)?noch\s+nicht\s+mehr\s+online
        )
        """,
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.IgnorePatternWhitespace);

    private static readonly Regex ScriptStyleRegex = new(
        @"<(script|style)\b[^>]*>[\s\S]*?</\1>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TagRegex = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    private static HttpClient CreateHttp(string? proxy)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            MaxAutomaticRedirections = 8,
            Proxy = proxy is null ? SystemProxySwitch.Instance : CrawlerProxy.For(proxy),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,application/json;q=0.9,*/*;q=0.8");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9,de;q=0.8");
        return client;
    }

    /// <summary>Classifies an HTTP response status and page body as active, expired or uncertain.</summary>
    public static LivenessVerdict Classify(int statusCode, string? body)
    {
        if (statusCode is 404 or 410)
            return new LivenessVerdict("expired", $"Posting page returned HTTP {statusCode}.");
        if (statusCode is 401 or 403 or 429 || statusCode >= 500)
            return new LivenessVerdict("uncertain", $"Posting page returned HTTP {statusCode}; try again later or open it in the browser.");
        if (statusCode is < 200 or >= 400)
            return new LivenessVerdict("uncertain", $"Posting page returned HTTP {statusCode}.");

        var text = VisibleText(body);
        var match = ExpiredRegex.Match(text);
        if (match.Success)
        {
            var phrase = WhitespaceRegex.Replace(match.Value.Trim(), " ");
            if (phrase.Length > 120) phrase = phrase[..120];
            return new LivenessVerdict("expired", $"Posting page says: “{phrase}”.");
        }
        return new LivenessVerdict("active", "Posting page is live.");
    }

    public async Task<LivenessVerdict> CheckUrlAsync(string? url, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
            return new LivenessVerdict("uncertain", "This listing has no valid posting URL to check.");

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await _clients.Next().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var body = "";
            if ((int)response.StatusCode is >= 200 and < 400)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                body = await ReadLimitedAsync(stream, 400_000, timeout.Token);
            }
            return Classify((int)response.StatusCode, body);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new LivenessVerdict("uncertain", "The liveness check timed out.");
        }
        catch (HttpRequestException error)
        {
            logger.LogInformation(error, "Liveness check failed for {Url}", url);
            return new LivenessVerdict("uncertain", "The page could not be reached: " + Shorten(error.Message, 160));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogInformation(error, "Liveness check failed for {Url}", url);
            return new LivenessVerdict("uncertain", "The liveness check failed: " + Shorten(error.Message, 160));
        }
    }

    public async Task<ListingDetailDto> CheckListingAsync(Guid listingId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var listing = await db.Listings.FirstOrDefaultAsync(l => l.Id == listingId, cancellationToken)
            ?? throw new NotFoundException("Listing not found.");
        var verdict = await CheckUrlAsync(PrimaryUrl(listing), cancellationToken);
        Apply(listing, verdict, time.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        return DtoMapper.MapDetail(listing);
    }

    public async Task<LivenessCheckBatchResultDto> CheckWorkspaceAsync(
        Guid workspaceId,
        LivenessCheckRequest? request,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var workspaceExists = await db.Workspaces.AnyAsync(w => w.Id == workspaceId, cancellationToken);
        if (!workspaceExists) throw new NotFoundException("Workspace not found.");

        var query = db.Listings.Where(l => l.WorkspaceId == workspaceId);
        var ids = request?.ListingIds?.Where(id => id != Guid.Empty).Distinct().ToList() ?? [];
        if (ids.Count > 0)
        {
            query = query.Where(l => ids.Contains(l.Id));
        }
        else
        {
            query = query.Where(l => l.Status != "dismissed" && l.Status != "rejected");
        }

        var limit = Math.Clamp(request?.Limit is > 0 ? request.Limit.Value : 50, 1, 200);
        var targets = await query
            .OrderBy(l => l.LivenessCheckedAt == null ? 0 : 1)
            .ThenByDescending(l => l.LastSeenAt)
            .Take(limit)
            .ToListAsync(cancellationToken);

        var verdicts = new ConcurrentDictionary<Guid, LivenessVerdict>();
        await Parallel.ForEachAsync(
            targets.Select(listing => (listing.Id, Url: PrimaryUrl(listing))),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (target, token) =>
            {
                verdicts[target.Id] = await CheckUrlAsync(target.Url, token);
            });

        var now = time.GetUtcNow();
        foreach (var listing in targets)
        {
            if (verdicts.TryGetValue(listing.Id, out var verdict)) Apply(listing, verdict, now);
        }
        await db.SaveChangesAsync(cancellationToken);

        var values = targets.Where(l => verdicts.ContainsKey(l.Id)).Select(l => l.Liveness).ToList();
        return new LivenessCheckBatchResultDto(
            values.Count,
            values.Count(status => status == "active"),
            values.Count(status => status == "expired"),
            values.Count(status => status == "uncertain"));
    }

    private static void Apply(Listing listing, LivenessVerdict verdict, DateTimeOffset now)
    {
        listing.Liveness = verdict.Status;
        listing.LivenessReason = Shorten(verdict.Reason, 400);
        listing.LivenessCheckedAt = now;
    }

    private static string? PrimaryUrl(Listing listing) =>
        !string.IsNullOrWhiteSpace(listing.DirectUrl) ? listing.DirectUrl : listing.JobUrl;

    private static string VisibleText(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        var text = ScriptStyleRegex.Replace(body, " ");
        text = TagRegex.Replace(text, " ");
        text = WebUtility.HtmlDecode(text);
        return WhitespaceRegex.Replace(text, " ").Trim();
    }

    private static async Task<string> ReadLimitedAsync(Stream stream, int maxChars, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var buffer = new char[8192];
        var builder = new StringBuilder();
        while (builder.Length < maxChars)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maxChars - builder.Length)), cancellationToken);
            if (read == 0) break;
            builder.Append(buffer, 0, read);
        }
        return builder.ToString();
    }

    private static string Shorten(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";
}
