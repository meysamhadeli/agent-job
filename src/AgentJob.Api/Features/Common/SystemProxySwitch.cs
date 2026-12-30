using System.Net;

namespace AgentJob.Api.Features.Common;

/// <summary>
/// The app's outbound clients (board scrapers, AI calls, LinkedIn job pages, company logos,
/// posting pages, liveness) would otherwise read the operating system's proxy settings. A local
/// proxy app (VPN, Docker) that is broken or rate limited answers every request, and LinkedIn then
/// replies HTTP 429 for the whole scan from that shared address, so this proxy always sends the
/// app's calls straight out. Crawler:Proxies is the place to route board traffic through
/// addresses of your own.
/// </summary>
public sealed class SystemProxySwitch : IWebProxy
{
    public static readonly SystemProxySwitch Instance = new();

    private SystemProxySwitch()
    {
    }

    public ICredentials? Credentials { get; set; }

    public Uri? GetProxy(Uri destination) => null;

    public bool IsBypassed(Uri host) => true;
}
