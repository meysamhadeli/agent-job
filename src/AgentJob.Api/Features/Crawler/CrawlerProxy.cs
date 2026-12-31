using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Options;

namespace AgentJob.Api.Features.Crawler;

/// <summary>
/// Builds the WebProxy for one address configured in Settings → Proxy. A loopback address means
/// the machine the API runs on; inside a container that is the container itself, so it is
/// rewritten to host.docker.internal, where a proxy started on the host (a VPN client's local
/// port, say) is actually reachable. Without proxies the app bypasses the operating system proxy
/// (SystemProxySwitch), so the desktop's own proxy setting never leaks into a board request.
/// </summary>
public static class CrawlerProxy
{
    /// <summary>The host a loopback proxy is rewritten to when the API runs in a container.</summary>
    public const string HostGateway = "host.docker.internal";

    /// <summary>True when the API runs in a container: a loopback proxy is then the host's, not ours.</summary>
    public static readonly bool InContainer =
        File.Exists("/.dockerenv") || File.Exists("/run/.containerenv");

    private static readonly string[] LoopbackHosts = ["127.0.0.1", "localhost", "::1", "[::1]", "0.0.0.0"];

    /// <summary>The address a configured proxy is actually reached at in this process.</summary>
    public static string Normalize(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0 || !InContainer) return text;
        var scheme = text.Contains("://", StringComparison.Ordinal) ? text : "http://" + text;
        if (!Uri.TryCreate(scheme, UriKind.Absolute, out var uri)) return text;
        if (!LoopbackHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase)) return text;
        var builder = new UriBuilder(uri) { Host = HostGateway };
        return builder.Uri.ToString().TrimEnd('/');
    }

    /// <summary>The WebProxy for a configured address, credentials included.</summary>
    public static WebProxy For(string value)
    {
        var text = Normalize(value);
        if (!text.Contains("://", StringComparison.Ordinal)) text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return new WebProxy(text);
        var proxy = new WebProxy(uri);
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var parts = uri.UserInfo.Split(':', 2);
            proxy.Credentials = new NetworkCredential(
                Uri.UnescapeDataString(parts[0]),
                parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "");
        }
        return proxy;
    }

    /// <summary>The host part of a configured address, after the container rewrite.</summary>
    public static string HostOf(string value)
    {
        var text = Normalize(value);
        if (!text.Contains("://", StringComparison.Ordinal)) text = "http://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) ? uri.Host : "";
    }
}

/// <summary>
/// Hands out the HttpClients the page lookups use (LinkedIn job pages, ATS posting pages, company
/// websites). They leave through the proxy list saved in Settings → Proxy and rotate per request,
/// like the board search, so a description or a logo is not read through the exit address the
/// board just answered HTTP 429 to. Without proxies the operating system proxy is bypassed.
/// </summary>
public sealed class ProxyHttpClients(
    Func<string?, HttpClient> build,
    IOptions<CrawlerOptions>? options = null) : IDisposable
{
    private readonly ConcurrentDictionary<string, HttpClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private int _index = -1;

    /// <summary>The next configured proxy address, or the direct connection when none is set.</summary>
    public string? NextAddress()
    {
        var proxies = options?.Value.Proxies ?? [];
        if (proxies.Count == 0) return null;
        var pick = (int)((uint)Interlocked.Increment(ref _index) % (uint)proxies.Count);
        return proxies[pick];
    }

    public HttpClient Next() => Client(NextAddress());

    public HttpClient Client(string? proxy) =>
        _clients.GetOrAdd(proxy ?? "", key => build(string.IsNullOrEmpty(key) ? null : key));

    /// <summary>
    /// Drops every pooled connection: a connection the board has throttled keeps answering HTTP
    /// 429 for its whole lifetime, while a fresh one walks past the block.
    /// </summary>
    public void Reset()
    {
        var old = new List<HttpClient>();
        foreach (var key in _clients.Keys.ToList())
            if (_clients.TryRemove(key, out var client)) old.Add(client);
        if (old.Count == 0) return;
        // The old pool is dropped long after the reads that were in flight on it finished:
        // disposing it right away failed those reads with a disposed client, which lost whole
        // pages while several were read side by side.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            foreach (var client in old) client.Dispose();
        });
    }

    public void Dispose()
    {
        foreach (var client in _clients.Values) client.Dispose();
        _clients.Clear();
    }
}
