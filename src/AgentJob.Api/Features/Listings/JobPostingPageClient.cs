using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Crawler;
using Microsoft.Extensions.Options;

namespace AgentJob.Api.Features.Listings;

/// <summary>The structured job data a posting page publishes.</summary>
public sealed record JobPostingInfo(string? Title, string? Description);

/// <summary>
/// Reads the posting text of an application page. Applicant-tracking portals (Personio,
/// Softgarden, Greenhouse, join.com, Workday, Recruitee, …) publish the posting as a schema.org
/// JobPosting in their JSON-LD block, carrying the same HTML the board shows. Converting that
/// HTML gives the posting's headings, paragraphs and bullets back — the structure plain board
/// descriptions lose on Indeed and Glassdoor records.
/// </summary>
public partial class JobPostingPageClient(
    ILogger<JobPostingPageClient> logger,
    IOptions<CrawlerOptions>? crawler = null)
{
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
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,*/*;q=0.8");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "de-DE,de;q=0.9,en;q=0.8");
        return client;
    }

    /// <summary>
    /// Reads the structured posting text from the page behind <paramref name="url"/>. Returns
    /// null when the page does not answer or carries no usable JobPosting description.
    /// </summary>
    public virtual async Task<string?> ReadDescriptionAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        try
        {
            using var response = await _clients.Next().GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            var media = response.Content.Headers.ContentType?.MediaType ?? "";
            if (media.Length > 0 && !media.Contains("html", StringComparison.OrdinalIgnoreCase)) return null;
            var html = await ReadLimitedAsync(response, 500_000, cancellationToken);
            return DescriptionFromHtml(html);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException)
        {
            logger.LogDebug("Job posting page {Url} could not be read: {Error}", url, error.Message);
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

    /// <summary>
    /// The posting text inside a page's JSON-LD JobPosting block, converted to the structured
    /// text the reader shows ("## " headings, **bold**, "• " list items and blank lines between
    /// paragraphs). Null when the page has no JobPosting description.
    /// </summary>
    public static string? DescriptionFromHtml(string? pageHtml)
    {
        if (string.IsNullOrWhiteSpace(pageHtml)) return null;
        foreach (Match match in LdJsonTag().Matches(pageHtml))
        {
            var raw = DescriptionFromLdJson(match.Groups[1].Value);
            if (raw is null) continue;
            var text = Normalize(raw);
            if (text is not null) return text;
        }
        return null;
    }

    /// <summary>Finds the JobPosting description in one JSON-LD block.</summary>
    public static string? DescriptionFromLdJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json.Trim());
        }
        catch (JsonException)
        {
            // Some portals leave a trailing comma or wrap the block in comments.
            var trimmed = json.Trim().TrimEnd(';', ',');
            try
            {
                document = JsonDocument.Parse(trimmed);
            }
            catch (JsonException)
            {
                return null;
            }
        }
        using (document)
        {
            return FindDescription(document.RootElement, 0);
        }
    }

    private static string? FindDescription(JsonElement element, int depth)
    {
        if (depth > 6) return null;
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var found = FindDescription(item, depth + 1);
                if (found is not null) return found;
            }
            return null;
        }
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (element.TryGetProperty("@type", out var type) && IsJobPosting(type) &&
            element.TryGetProperty("description", out var description) &&
            description.ValueKind == JsonValueKind.String)
        {
            var text = description.GetString();
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object && property.Value.ValueKind != JsonValueKind.Array)
                continue;
            var found = FindDescription(property.Value, depth + 1);
            if (found is not null) return found;
        }
        return null;
    }

    /// <summary>
    /// The title and description of the schema.org JobPosting a page publishes. Used to check that
    /// an employer page really is the posting of a listing before its URL is stored as the apply
    /// link.
    /// </summary>
    public static JobPostingInfo? PostingFromHtml(string? pageHtml)
    {
        if (string.IsNullOrWhiteSpace(pageHtml)) return null;
        foreach (Match match in LdJsonTag().Matches(pageHtml))
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(match.Groups[1].Value.Trim());
            }
            catch (JsonException)
            {
                try
                {
                    document = JsonDocument.Parse(match.Groups[1].Value.Trim().TrimEnd(';', ','));
                }
                catch (JsonException)
                {
                    continue;
                }
            }
            using (document)
            {
                var posting = FindPosting(document.RootElement, 0);
                if (posting is not null) return posting;
            }
        }
        return null;
    }

    private static JobPostingInfo? FindPosting(JsonElement element, int depth)
    {
        if (depth > 6) return null;
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var found = FindPosting(item, depth + 1);
                if (found is not null) return found;
            }
            return null;
        }
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (element.TryGetProperty("@type", out var type) && IsJobPosting(type))
        {
            string? title = null;
            string? description = null;
            if (element.TryGetProperty("title", out var titleValue) && titleValue.ValueKind == JsonValueKind.String)
                title = titleValue.GetString();
            if (element.TryGetProperty("description", out var descriptionValue) &&
                descriptionValue.ValueKind == JsonValueKind.String)
                description = descriptionValue.GetString();
            if (!string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(description))
                return new JobPostingInfo(title, description);
        }
        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object && property.Value.ValueKind != JsonValueKind.Array)
                continue;
            var found = FindPosting(property.Value, depth + 1);
            if (found is not null) return found;
        }
        return null;
    }

    private static bool IsJobPosting(JsonElement type)
    {
        if (type.ValueKind == JsonValueKind.String)
            return (type.GetString() ?? "").Contains("JobPosting", StringComparison.OrdinalIgnoreCase);
        if (type.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in type.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String &&
                (item.GetString() ?? "").Contains("JobPosting", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// Converts a JSON-LD description (HTML or plain text, sometimes HTML-escaped twice) to the
    /// structured text the reader expects.
    /// </summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (text.Contains("&lt;", StringComparison.Ordinal) ||
            text.Contains("&amp;", StringComparison.Ordinal) ||
            text.Contains("&#", StringComparison.Ordinal))
            text = WebUtility.HtmlDecode(text);
        text = HtmlTag().IsMatch(text)
            ? HtmlToText(text)
            : text.Replace("\r\n", "\n").Replace('\r', '\n');
        text = text.Trim();
        if (text.Length < 80) return null;
        if (text.Length > 20000) text = text[..20000];
        // A portal that publishes its posting as plain text leaves no line breaks, so break the
        // run-on text at sentence boundaries instead of handing the reader one long block.
        return text.Contains('\n') || text.Contains('•') ? text : SplitRunOn(text);
    }

    /// <summary>
    /// Breaks a single run-on paragraph into readable blocks at sentence boundaries, the same
    /// shape the reader shows for postings that carry structure.
    /// </summary>
    public static string SplitRunOn(string text)
    {
        if (text.Length <= 400) return text;
        var sentences = new List<string>();
        var start = 0;
        for (var index = 0; index < text.Length - 1; index++)
        {
            var ch = text[index];
            if (ch != '.' && ch != '!' && ch != '?' && ch != ';' && ch != ':') continue;
            if (text[index + 1] != ' ') continue;
            var word = text[start..(index + 1)].Trim().Split(' ')[^1].TrimEnd('.').ToLowerInvariant();
            if (Abbreviation().IsMatch(word)) continue;
            var next = text[index + 2];
            if (!char.IsUpper(next) && !char.IsDigit(next) && next != '„' && next != '"' && next != '(' && next != '•')
                continue;
            sentences.Add(text[start..(index + 1)].Trim());
            start = index + 2;
        }
        var tail = text[start..].Trim();
        if (tail.Length > 0) sentences.Add(tail);
        if (sentences.Count < 3) return text;
        var builder = new StringBuilder(text.Length + 32);
        var inChunk = 0;
        var size = 0;
        foreach (var sentence in sentences)
        {
            if (inChunk > 0) builder.Append(' ');
            builder.Append(sentence);
            inChunk++;
            size += sentence.Length;
            if (inChunk >= 3 || size >= 480)
            {
                builder.Append("\n\n");
                inChunk = 0;
                size = 0;
            }
        }
        return builder.ToString().Trim();
    }

    /// <summary>
    /// Converts a posting's HTML to the same structured text the reader gets from LinkedIn pages:
    /// "## " section headings, "• " bullet items, numbered list items, "**bold**" inside
    /// paragraphs and a blank line between blocks. A paragraph that is nothing but a short bold
    /// line is how many portals mark a section title, so it becomes a heading; a long bold
    /// paragraph is body text and stays a paragraph.
    /// </summary>
    public static string HtmlToText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var text = html.Replace("\r\n", "\n").Replace('\r', '\n');
        text = BreakTag().Replace(text, "\n");
        text = LinkTag().Replace(text, match =>
        {
            var href = AttributeValue(match.Groups[1].Value, "href");
            var label = TagOnly().Replace(match.Groups[2].Value, "").Trim();
            if (label.Length == 0) return "";
            if (href is null || !href.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return label;
            return $"[{label}]({href})";
        });
        text = BoldOpen().Replace(text, "**");
        text = BoldClose().Replace(text, "**");
        text = HeadingTag().Replace(text, match => "\n\n## " + Plain(match.Groups[2].Value) + "\n\n");
        text = ListItemTag().Replace(text, match =>
        {
            var inner = match.Groups[2].Value.Trim();
            var ordered = OrderAttribute().Match(match.Groups[1].Value).Success;
            return "\n" + (ordered ? "1. " : "• ") + inner + "\n";
        });
        text = TableCellTag().Replace(text, match => match.Groups[1].Value + " · ");
        text = TableRowTag().Replace(text, "\n");
        text = BlockTag().Replace(text, "\n\n");
        text = TagOnly().Replace(text, "");
        text = WebUtility.HtmlDecode(text).Replace('\u00a0', ' ');

        var lines = text.Split('\n').Select(line => Spaces().Replace(line, " ").Trim()).ToList();
        var builder = new StringBuilder(text.Length);
        var blank = 0;
        foreach (var line in lines)
        {
            if (line.Length == 0)
            {
                blank++;
                if (blank > 1 || builder.Length == 0) continue;
                builder.Append('\n');
                continue;
            }
            blank = 0;
            var shown = WholeBold().IsMatch(line) ? AsHeading(line) : line;
            builder.Append(shown).Append('\n');
        }
        return builder.ToString().Trim('\n');
    }

    private static string AsHeading(string line)
    {
        var inner = line[2..^2].Trim();
        if (inner.Length == 0) return inner;
        if (inner.Length > 70 || EndingPunctuation().IsMatch(inner)) return inner;
        return "## " + inner;
    }

    private static string Plain(string html)
    {
        var text = TagOnly().Replace(html, "");
        text = WebUtility.HtmlDecode(text).Replace('\u00a0', ' ');
        return Spaces().Replace(text, " ").Trim().Replace("**", "");
    }

    private static string? AttributeValue(string tag, string name)
    {
        var match = Regex.Match(tag, name + @"\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    [GeneratedRegex(@"<script[^>]*application/ld\+json[^>]*>(.*?)</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LdJsonTag();

    [GeneratedRegex(@"</?(?:p|div|br|ul|ol|li|h[1-6]|strong|em|b|i|span|a|table|tr|td|section)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTag();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BreakTag();

    [GeneratedRegex(@"<a\b([^>]*)>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LinkTag();

    [GeneratedRegex(@"<h([2-6])\b[^>]*>(.*?)</h\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HeadingTag();

    [GeneratedRegex(@"<li\b([^>]*)>(.*?)</li>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ListItemTag();

    [GeneratedRegex(@"type\s*=\s*""?1""?", RegexOptions.IgnoreCase)]
    private static partial Regex OrderAttribute();

    [GeneratedRegex(@"<t[dh]\b[^>]*>(.*?)</t[dh]>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TableCellTag();

    [GeneratedRegex(@"</tr\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex TableRowTag();

    [GeneratedRegex(@"</?(?:p|div|section|article|ul|ol|table|tbody|thead|blockquote)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockTag();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagOnly();

    [GeneratedRegex(@"<strong\b[^>]*>|<b\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BoldOpen();

    [GeneratedRegex(@"</strong\s*>|</b\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex BoldClose();

    [GeneratedRegex(@"^\*\*([^*]+)\*\*$")]
    private static partial Regex WholeBold();

    [GeneratedRegex(@"[.!?:;]$")]
    private static partial Regex EndingPunctuation();

    [GeneratedRegex(@"[ \t]+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^(?:z\.?b|u\.?a|d\.?h|bzw|ca|evtl|ggf|inkl|zzgl|etc|nr|abs|dr|prof|st|str|vgl|engl|usw|sog|max|min|tel|m/w/d|w/m/d|d/m/w|inc|ltd|gmbh|co|ag|kg)$")]
    private static partial Regex Abbreviation();
}
