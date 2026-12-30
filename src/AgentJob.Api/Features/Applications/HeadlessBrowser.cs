using AgentJob.Api.Features.Common;
using Microsoft.Playwright;

namespace AgentJob.Api.Features.Applications;

/// <summary>
/// Headless Playwright Chromium for the background lookups (page searches and public board page
/// reads). It keeps its own profile, separate from the visible automation browser, and never
/// shows a window: polishing a feed must not pop tabs on the user's desktop.
/// </summary>
public sealed class HeadlessBrowser(StoragePaths paths, ILogger<HeadlessBrowser> logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IPlaywright? _playwright;
    private IBrowserContext? _context;
    private bool _contextClosed;

    public async Task<IPage> OpenPageAsync(CancellationToken cancellationToken = default)
    {
        var context = await GetContextAsync(cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var page = await context.NewPageAsync();
            page.SetDefaultTimeout(15000);
            page.SetDefaultNavigationTimeout(30000);
            return page;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClosePageAsync(IPage? page)
    {
        if (page is null) return;
        try
        {
            if (!page.IsClosed) await page.CloseAsync();
        }
        catch (PlaywrightException) { /* already closed */ }
    }

    private async Task<IBrowserContext> GetContextAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_context is not null && !_contextClosed && _context.Browser?.IsConnected != false)
                return _context;
            if (_context is not null)
            {
                try { await _context.CloseAsync(); } catch { /* already gone */ }
                _context = null;
            }

            _playwright ??= await Playwright.CreateAsync();
            var profileDirectory = Path.Combine(paths.DataDirectory, "lookup-profile");
            Directory.CreateDirectory(profileDirectory);

            var bundled = BrowserAutomation.FindChromiumExecutable();
            var options = new BrowserTypeLaunchPersistentContextOptions
            {
                Channel = null,
                Headless = true,
                Locale = "en-US",
                UserAgent = BrowserAutomation.BuildDesktopUserAgent(bundled),
                Args =
                [
                    "--no-first-run",
                    "--no-default-browser-check",
                    "--disable-blink-features=AutomationControlled",
                ],
            };
            if (bundled is not null) options.ExecutablePath = bundled;
            var launched = await _playwright.Chromium.LaunchPersistentContextAsync(profileDirectory, options);
            await launched.AddInitScriptAsync(BrowserAutomation.DesktopFingerprintScript);
            _context = launched;
            _contextClosed = false;
            launched.Close += (_, _) =>
            {
                if (ReferenceEquals(_context, launched)) _contextClosed = true;
            };
            launched.SetDefaultTimeout(15000);
            launched.SetDefaultNavigationTimeout(30000);
            return launched;
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Headless lookup browser could not be started");
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_context is not null) await _context.CloseAsync();
        }
        catch { /* shutting down */ }
        try
        {
            _playwright?.Dispose();
        }
        catch { /* shutting down */ }
    }
}
