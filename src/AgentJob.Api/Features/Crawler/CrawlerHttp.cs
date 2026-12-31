using AgentJob.Api.Features.Common;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace AgentJob.Api.Features.Crawler;

public sealed record CrawlerHttpRequest(
    HttpMethod Method,
    string Url,
    IReadOnlyDictionary<string, string>? Headers = null,
    string? Body = null,
    string? ContentType = null,
    bool ClearCookies = false,
    bool AllowAutoRedirect = true);

public sealed record CrawlerHttpResult(int StatusCode, string Body, string? Error = null, string? FinalUrl = null,
    string? Proxy = null, TimeSpan? RetryAfter = null);

/// <summary>HTTP transport of one board scraper.</summary>
public interface ICrawlerHttp
{
    /// <summary>True when more than one distinct proxy is configured; the scraper skips its page pause then.</summary>
    bool Rotates { get; }

    /// <summary>
    /// The exit address every request of this transport uses ("" for the direct connection, one
    /// proxy address otherwise). Empty when the proxies rotate, since then each request leaves
    /// through a different one.
    /// </summary>
    string Address => "";

    Task<CrawlerHttpResult> SendAsync(CrawlerHttpRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Drops the session cookies: LinkedIn answers HTTP 999 when a bot-check cookie is replayed,
    /// so a refused request starts over with a clean jar.
    /// </summary>
    void ResetCookies() { }
}

/// <summary>
/// Direct HTTP session: each request goes through the next
/// configured proxy, a 429 (or a 403 with proxies) tries the next address, and connection failures
/// rotate to the next proxy. Cookies stay in one session jar, except for LinkedIn which clears them
/// on every request. The app always bypasses the operating system proxy (SystemProxySwitch).
/// </summary>
public sealed class CrawlerHttpSession(
    CrawlerOptions options,
    IReadOnlyList<string> proxies,
    ILogger? logger = null) : ICrawlerHttp
{
    private const int MaxAttempts = 3;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private CookieContainer _cookies = new();
    private readonly ConcurrentDictionary<(string Proxy, bool Cookies, bool Redirect), HttpClient> _clients = new();
    private int _proxyIndex = -1;

    public bool Rotates => proxies.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;

    public void ResetCookies()
    {
        _cookies = new CookieContainer();
        foreach (var key in _clients.Keys.Where(key => key.Cookies).ToList())
            if (_clients.TryRemove(key, out var client)) client.Dispose();
    }

    public string Address
    {
        get
        {
            var distinct = proxies.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return distinct.Count == 1 ? distinct[0] : "";
        }
    }

    public async Task<CrawlerHttpResult> SendAsync(CrawlerHttpRequest request, CancellationToken cancellationToken = default)
    {
        string? lastError = null;
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var proxy = proxies.Count == 0 ? null : proxies[NextProxyIndex() % proxies.Count];
            CrawlerHttpResult result;
            try
            {
                result = await SendOnceAsync(request, proxy, cancellationToken);
                result = result with { Proxy = proxy };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // A timed-out request is not retried inside the session; the scan's throttle
                // handling waits a cooldown and asks the batch again.
                return new CrawlerHttpResult(0, "", "The request timed out");
            }
            catch (HttpRequestException error)
            {
                lastError = proxy is null
                    ? $"Max retries exceeded (connection failed: {error.Message})"
                    : $"ProxyError: Unable to connect to proxy {proxy}: {error.Message}";
                // Only a rotating proxy set gives the next attempt another address: retrying the
                // same dead one right away would only fail again.
                if (Rotates && attempt < MaxAttempts - 1)
                {
                    logger?.LogDebug("Board request through proxy {Proxy} failed: {Error}", proxy, error.Message);
                    continue;
                }
                return new CrawlerHttpResult(0, "", lastError);
            }

            if (result.Error is not null)
            {
                lastError = result.Error;
                if (Rotates && attempt < MaxAttempts - 1) continue;
                return result;
            }

            var retryable = result.StatusCode == 429 || (result.StatusCode == 403 && proxies.Count > 0);
            if (retryable && Rotates && attempt < MaxAttempts - 1)
            {
                // A rotating proxy gives the next attempt a new exit address.
                logger?.LogDebug("Board answered HTTP {Code} through proxy {Proxy}; retrying on the next proxy", result.StatusCode, proxy);
                continue;
            }
            // Without proxies a 429 is returned straight away: the scan already pauses 30 s, 60 s
            // and then cools the board down, so hammering the same address again immediately would
            // only extend the rate limit.
            return result;
        }
        return new CrawlerHttpResult(0, "", lastError ?? "The board request failed");
    }

    private int NextProxyIndex() => Interlocked.Increment(ref _proxyIndex);

    private async Task<CrawlerHttpResult> SendOnceAsync(
        CrawlerHttpRequest request,
        string? proxy,
        CancellationToken cancellationToken)
    {
        var client = Client(proxy, !request.ClearCookies, request.AllowAutoRedirect);
        using var message = new HttpRequestMessage(request.Method, request.Url)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        message.Headers.ExpectContinue = false;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (request.Headers is not null)
            foreach (var (key, value) in request.Headers)
                if (!string.IsNullOrWhiteSpace(value)) headers[key] = value;
        // Boards that publish their own user agent (Indeed's GraphQL endpoint only answers the
        // mobile app string) must not be overridden with the configured desktop Chrome agent.
        if (!string.IsNullOrWhiteSpace(options.UserAgent) && !headers.ContainsKey("user-agent"))
            headers["user-agent"] = options.UserAgent;
        foreach (var (key, value) in headers)
        {
            if (key.Equals("content-type", StringComparison.OrdinalIgnoreCase)) continue;
            message.Headers.TryAddWithoutValidation(key, value);
        }

        if (request.Body is not null)
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(request.Body));
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(request.ContentType ?? "application/json");
            message.Content = content;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseContentRead, timeout.Token);
        var body = await response.Content.ReadAsStringAsync(timeout.Token);
        return new CrawlerHttpResult(
            (int)response.StatusCode,
            body,
            null,
            response.RequestMessage?.RequestUri?.ToString(),
            proxy,
            response.Headers.RetryAfter?.Delta);
    }

    /// <summary>
    /// One HttpClient per (proxy, cookie mode, redirect mode): a fresh client per request would
    /// repeat the TCP and TLS handshake on every board page, which is both slower and easier for
    /// the board to spot than a session that keeps its connection alive.
    /// </summary>
    private HttpClient Client(string? proxy, bool useCookies, bool allowRedirect)
    {
        var key = (proxy ?? "", useCookies, allowRedirect);
        return _clients.GetOrAdd(key, _ =>
        {
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                AllowAutoRedirect = allowRedirect,
                MaxAutomaticRedirections = 5,
                UseCookies = useCookies,
                CookieContainer = useCookies ? _cookies : new CookieContainer(),
                Proxy = proxy is null ? SystemProxySwitch.Instance : CrawlerProxy.For(proxy),
                UseProxy = true,
                ConnectTimeout = TimeSpan.FromSeconds(6),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            };
            return new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        });
    }
}
