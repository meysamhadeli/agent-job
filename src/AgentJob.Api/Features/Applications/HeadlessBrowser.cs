using AgentJob.Api.Features.Common;
using Microsoft.Playwright;

namespace AgentJob.Api.Features.Applications;

/// <summary>
/// Headless Playwright Chromium for the background lookups (page searches and public board page
/// reads). It keeps its own profile, separate from the visible automation browser, and never
/// shows a window: polishing a feed must not pop tabs on the user's desktop. A machine without
/// a Chromium build (and a Playwright driver that cannot start) skips every browser step
/// instead of hanging the scan: the first failure is remembered for a while.
/// </summary>
public sealed class HeadlessBrowser(StoragePaths paths, ILogger<HeadlessBrowser> logger) : IAsyncDisposable
{
    /// <summary>How long starting the Playwright driver and the browser may take at most.</summary>
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(20);

    /// <summary>How long a failed start is remembered: browser steps are skipped meanwhile.</summary>
    private static readonly TimeSpan UnavailableFor = TimeSpan.FromMinutes(10);

    private const string UnavailableMessage = "The headless lookup browser is not available.";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private IPlaywright? _playwright;
    private IBrowserContext? _context;
    private bool _contextClosed;
    private bool? _installed;
    private DateTimeOffset _unavailableUntil;

    /// <summary>True when a Chromium build is installed for the headless lookups to launch.</summary>
    public bool Installed => _installed ??=
        BrowserAutomation.FindChromiumExecutable() is not null || PlaywrightBrowserInstalled();

    /// <summary>
    /// True when the browser can be used right now: installed and not resting after a failed start.
    /// False in the Docker image, which ships no browser, so browser steps are skipped there.
    /// </summary>
    public bool CanLaunch => Installed && DateTimeOffset.UtcNow >= _unavailableUntil;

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
            // No Chromium build means no browser step can work: skip right away instead of
            // starting the Playwright driver only to fail (the container ships no browser).
            if (DateTimeOffset.UtcNow < _unavailableUntil)
                throw new InvalidOperationException(UnavailableMessage);
            if (!Installed)
            {
                _unavailableUntil = DateTimeOffset.UtcNow.Add(UnavailableFor);
                logger.LogInformation("No Chromium build is installed; browser steps are skipped");
                throw new InvalidOperationException(UnavailableMessage);
            }
            try
            {
                _context = await LaunchAsync(cancellationToken);
                return _context;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // A driver or browser that cannot start is not tried again for every listing.
                _unavailableUntil = DateTimeOffset.UtcNow.Add(UnavailableFor);
                logger.LogWarning(
                    error,
                    "Headless lookup browser could not be started; browser steps are skipped for {Minutes:0} min",
                    UnavailableFor.TotalMinutes);
                throw new InvalidOperationException(UnavailableMessage, error);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IBrowserContext> LaunchAsync(CancellationToken cancellationToken)
    {
        // The Playwright driver hangs without telling when its node binary cannot start
        // (a missing shared library in a slim container), so every start step has a deadline.
        _playwright ??= await WithTimeout(Playwright.CreateAsync(), "start the Playwright driver", cancellationToken);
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
        var launched = await WithTimeout(
            _playwright.Chromium.LaunchPersistentContextAsync(profileDirectory, options),
            "launch Chromium",
            cancellationToken);
        await launched.AddInitScriptAsync(BrowserAutomation.DesktopFingerprintScript);
        _contextClosed = false;
        launched.Close += (_, _) =>
        {
            if (ReferenceEquals(_context, launched)) _contextClosed = true;
        };
        launched.SetDefaultTimeout(15000);
        launched.SetDefaultNavigationTimeout(30000);
        return launched;
    }

    private static async Task<T> WithTimeout<T>(Task<T> task, string step, CancellationToken cancellationToken)
    {
        var finished = await Task.WhenAny(task, Task.Delay(StartTimeout, cancellationToken));
        if (finished != task)
        {
            // The abandoned start keeps running: its failure is observed instead of unhandled.
            _ = task.ContinueWith(
                completed => _ = completed.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"Could not {step} within {StartTimeout.TotalSeconds:0} s.");
        }
        return await task;
    }

    /// <summary>
    /// True when a Playwright-managed Chromium directory sits in the browser cache
    /// (PLAYWRIGHT_BROWSERS_PATH or the platform's Playwright default location).
    /// </summary>
    private static bool PlaywrightBrowserInstalled()
    {
        var root = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH");
        if (string.IsNullOrWhiteSpace(root))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            root = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ms-playwright")
                : OperatingSystem.IsMacOS()
                    ? Path.Combine(home, "Library", "Caches", "ms-playwright")
                    : Path.Combine(
                        Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } cache ? cache : Path.Combine(home, ".cache"),
                        "ms-playwright");
        }
        if (!Directory.Exists(root)) return false;
        return HasChromiumIn(root);
    }

    /// <summary>True when a Chromium build directory (<c>chromium-…</c>) sits under the browser cache.</summary>
    public static bool HasChromiumIn(string root)
    {
        try
        {
            return Directory.EnumerateDirectories(root, "chromium*").Any();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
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
