using System.Diagnostics;
using System.Text.Json;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Settings;
using Microsoft.Playwright;

namespace AgentJob.Api.Features.Applications;

/// <summary>
/// Owns the visible Playwright bundled Chromium session used for applications and outreach.
/// It never attaches to the user's installed Google Chrome. The persistent profile keeps
/// sign-ins between runs; every task opens and closes its own page.
/// </summary>
public sealed class BrowserAutomation(
    SettingsService settings,
    StoragePaths paths,
    ILogger<BrowserAutomation> logger) : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Mask the automation markers Playwright leaves on a Chromium page.</summary>
    internal const string DesktopFingerprintScript = """
        Object.defineProperty(navigator, 'webdriver', { get: () => undefined });
        Object.defineProperty(navigator, 'languages', { get: () => ['en-US', 'en'] });
        Object.defineProperty(navigator, 'plugins', { get: () => [1, 2, 3, 4, 5] });
        """;

    internal static string BuildDesktopUserAgent(string? executablePath)
    {
        var major = 131;
        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            try
            {
                var version = FileVersionInfo.GetVersionInfo(executablePath).ProductVersion ?? "";
                var parsed = int.TryParse(new string(version.TakeWhile(char.IsDigit).ToArray()), out var number) ? number : 0;
                if (parsed >= 100) major = parsed;
            }
            catch (Exception)
            {
                // Fall back to a common Chrome version when the file version is unreadable.
            }
        }
        return $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{major}.0.0.0 Safari/537.36";
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private IPlaywright? _playwright;
    private IBrowserContext? _context;
    private bool _contextClosed;
    private bool? _headless;

    public string? LastError { get; private set; }
    public string? ProfileDirectory { get; private set; }

    /// <summary>
    /// True when Playwright reports that the page, browser context, or browser window
    /// was closed (typically because the user closed the visible automation window).
    /// </summary>
    public static bool IsTargetClosedError(Exception error)
    {
        if (error is not PlaywrightException && error is not ObjectDisposedException && error is not InvalidOperationException)
            return false;
        var message = error.Message ?? "";
        return message.Contains("has been closed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("target closed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("browser closed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("page closed", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IPage> OpenPageAsync(CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < 2; attempt++)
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
            catch (PlaywrightException error) when (attempt == 0 && IsTargetClosedError(error))
            {
                // The user closed the automation browser between calls; relaunch it once.
            }
            finally
            {
                _gate.Release();
            }
            await ResetContextAsync(cancellationToken);
        }
        throw new PlaywrightException("The automation browser could not be opened.");
    }

    private async Task ResetContextAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var old = _context;
            _context = null;
            _contextClosed = true;
            if (old is not null)
            {
                try { await old.CloseAsync(); } catch { /* already gone */ }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IBrowserContext> GetContextAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_context is not null && !_contextClosed && _context.Browser?.IsConnected != false)
            {
                return _context;
            }
            if (_context is not null)
            {
                try { await _context.CloseAsync(); } catch { /* already gone */ }
                _context = null;
            }

            _playwright ??= await Playwright.CreateAsync();
            var current = await settings.GetAsync(cancellationToken);
            var profileDirectory = string.IsNullOrWhiteSpace(current.ChromeProfilePath)
                ? paths.DefaultChromeProfileDirectory
                : Path.GetFullPath(Path.IsPathRooted(current.ChromeProfilePath)
                    ? current.ChromeProfilePath
                    : Path.Combine(paths.DataDirectory, current.ChromeProfilePath));
            Directory.CreateDirectory(profileDirectory);
            ProfileDirectory = profileDirectory;
            _headless = current.BrowserHeadless;
            ClearRestoreSession(profileDirectory);

            var bundled = FindChromiumExecutable();
            var options = new BrowserTypeLaunchPersistentContextOptions
            {
                // Always use Playwright's bundled Chromium. Never attach to the user's installed Google Chrome.
                Channel = null,
                Headless = current.BrowserHeadless,
                AcceptDownloads = true,
                Locale = "en-US",
                // A normal desktop Chrome user agent and no automation flag: LinkedIn serves its
                // sign-up wall to the default Playwright agent, which makes its public job pages
                // unreachable even before any account is needed.
                UserAgent = BuildDesktopUserAgent(bundled),
                Args =
                [
                    "--start-maximized",
                    "--no-first-run",
                    "--no-default-browser-check",
                    "--disable-blink-features=AutomationControlled",
                    "--disable-features=IsolateOrigins,site-per-process",
                ],
            };
            if (bundled is not null)
            {
                options.ExecutablePath = bundled;
                logger.LogInformation("Using bundled Playwright Chromium at {Path}", bundled);
            }
            var launched = await _playwright.Chromium.LaunchPersistentContextAsync(profileDirectory, options);
            await launched.AddInitScriptAsync(DesktopFingerprintScript);
            _context = launched;
            _contextClosed = false;
            launched.Close += (_, _) =>
            {
                if (ReferenceEquals(_context, launched)) _contextClosed = true;
            };
            launched.SetDefaultTimeout(15000);
            launched.SetDefaultNavigationTimeout(30000);
            launched.Page += (_, page) =>
            {
                page.SetDefaultTimeout(15000);
                page.SetDefaultNavigationTimeout(30000);
            };
            LastError = null;
            return launched;
        }
        catch (Exception error)
        {
            LastError = error.Message;
            logger.LogWarning(error, "Browser session could not be started");
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Returns the executable of a Playwright-managed Chromium build already present in the
    /// browser cache (never the user's installed Google Chrome). When Playwright's exact
    /// expected build is missing, the newest installed build is reused instead of failing or
    /// falling back to the system browser.
    /// </summary>
    internal static string? FindChromiumExecutable()
    {
        var configured = Environment.GetEnvironmentVariable("PLAYWRIGHT_CHROMIUM_EXECUTABLE");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return configured;

        var root = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH");
        if (string.IsNullOrWhiteSpace(root))
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            root = Path.Combine(local, "ms-playwright");
        }
        if (!Directory.Exists(root))
            return null;

        var candidates = new List<(int Build, string Path)>();
        foreach (var directory in Directory.EnumerateDirectories(root, "chromium-*"))
        {
            var name = Path.GetFileName(directory);
            if (!int.TryParse(name["chromium-".Length..], out var build))
                continue;
            foreach (var relative in new[] { "chrome-win64/chrome.exe", "chrome-win/chrome.exe", "chrome-linux/chrome", "chrome-mac/Chromium.app/Contents/MacOS/Chromium" })
            {
                var executable = Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(executable))
                {
                    candidates.Add((build, executable));
                    break;
                }
            }
        }
        return candidates.Count == 0 ? null : candidates.OrderByDescending(candidate => candidate.Build).First().Path;
    }

    /// <summary>
    /// Removes stale "restore previous tabs" data from the automation profile so every launch
    /// starts clean rather than reopening tabs from an earlier crashed session.
    /// </summary>
    private static void ClearRestoreSession(string profileDirectory)
    {
        var profile = Path.Combine(profileDirectory, "Default");
        if (!Directory.Exists(profile))
            return;
        try
        {
            var sessions = Path.Combine(profile, "Sessions");
            if (Directory.Exists(sessions))
                Directory.Delete(sessions, recursive: true);
            foreach (var name in new[] { "Current Session", "Current Tabs", "Last Session", "Last Tabs" })
            {
                var file = Path.Combine(profile, name);
                if (File.Exists(file))
                    File.Delete(file);
            }
        }
        catch { /* files may be locked; restoring tabs is only cosmetic */ }
    }

    public async Task<PageSnapshot> ReadPageAsync(IPage page, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded,
                new PageWaitForLoadStateOptions { Timeout = 15000 });
        }
        catch (Exception error) when (error is not OperationCanceledException) { /* the page may already be interactive */ }
        try
        {
            await page.WaitForLoadStateAsync(LoadState.NetworkIdle,
                new PageWaitForLoadStateOptions { Timeout = 700 });
        }
        catch (Exception error) when (error is not OperationCanceledException) { /* long-polling pages never become idle */ }

        var frames = page.Frames;
        PageSnapshot? merged = null;
        foreach (var frame in frames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (frame.IsDetached) continue;
            var frameUrl = frame.Url ?? "";
            if (frameUrl.StartsWith("chrome-extension:", StringComparison.OrdinalIgnoreCase) ||
                frameUrl.StartsWith("devtools:", StringComparison.OrdinalIgnoreCase) ||
                frameUrl.StartsWith("chrome:", StringComparison.OrdinalIgnoreCase)) continue;
            var index = IndexOfFrame(frames, frame);
            var prefix = $"fr{index}-";
            string? json;
            try
            {
                json = await frame.EvaluateAsync<string>(BrowserScripts.ReadPage, prefix);
            }
            catch (Exception error) when (error is PlaywrightException or TimeoutException)
            {
                if (IsTargetClosedError(error)) throw;
                continue;
            }
            if (string.IsNullOrWhiteSpace(json)) continue;
            PageSnapshot? part;
            try
            {
                part = JsonSerializer.Deserialize<PageSnapshot>(json, JsonOptions);
            }
            catch (JsonException)
            {
                continue;
            }
            if (part is null) continue;
            merged = merged is null ? part : MergeSnapshots(merged, part);
        }

        if (merged is null) return new PageSnapshot { Url = page.Url };
        var mainUrl = page.Url;
        return mainUrl.Length > 0 ? merged with { Url = mainUrl } : merged;
    }

    private static int IndexOfFrame(IReadOnlyList<IFrame> frames, IFrame frame)
    {
        for (var i = 0; i < frames.Count; i++)
        {
            if (ReferenceEquals(frames[i], frame)) return i;
        }
        return 0;
    }

    private static PageSnapshot MergeSnapshots(PageSnapshot first, PageSnapshot next)
    {
        var body = first.BodyText;
        if (next.BodyText.Length > 0)
        {
            body = body.Length == 0 ? next.BodyText : body + "\n" + next.BodyText;
            if (body.Length > 30000) body = body[..30000];
        }
        return first with
        {
            BodyText = body,
            HasPassword = first.HasPassword || next.HasPassword,
            CaptchaSuspected = first.CaptchaSuspected || next.CaptchaSuspected,
            AutoCaptchaPending = first.AutoCaptchaPending || next.AutoCaptchaPending,
            AutoCaptchaSolved = first.AutoCaptchaSolved || next.AutoCaptchaSolved,
            LoginSuspected = first.LoginSuspected || next.LoginSuspected,
            SuccessSuspected = first.SuccessSuspected || next.SuccessSuspected,
            AlreadyApplied = first.AlreadyApplied || next.AlreadyApplied,
            Fields = [.. first.Fields, .. next.Fields],
            Controls = [.. first.Controls, .. next.Controls],
            Title = first.Title.Length > 0 ? first.Title : next.Title,
        };
    }

    /// <summary>Frame index encoded in a field or control key ("fr2-f3" → 2).</summary>
    public static int ParseFrameIndex(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || !key.StartsWith("fr", StringComparison.Ordinal)) return 0;
        var dash = key.IndexOf('-');
        if (dash <= 2) return 0;
        return int.TryParse(key.AsSpan(2, dash - 2), out var index) && index >= 0 ? index : 0;
    }

    /// <summary>Returns the frame that owns a key created by the page reading script.</summary>
    public static IFrame FrameAt(IPage page, string key)
    {
        var frames = page.Frames;
        var index = ParseFrameIndex(key);
        if (index >= 0 && index < frames.Count) return frames[index];
        return page.MainFrame;
    }

    /// <summary>
    /// Waits for a self-solving captcha widget (FriendlyCaptcha, Altcha, invisible Turnstile)
    /// to finish in any frame. Returns immediately when no such widget is on the page.
    /// </summary>
    public async Task<AutoCaptchaWait> WaitForAutoCaptchaAsync(IPage page, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var timeoutMs = (int)Math.Clamp(timeout.TotalMilliseconds, 1000, 30000);
        AutoCaptchaWait? merged = null;
        foreach (var frame in page.Frames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (frame.IsDetached) continue;
            string? json;
            try
            {
                json = await frame.EvaluateAsync<string>(BrowserScripts.WaitForAutoCaptcha, timeoutMs);
            }
            catch (Exception error) when (error is PlaywrightException or TimeoutException)
            {
                if (IsTargetClosedError(error)) throw;
                continue;
            }
            if (string.IsNullOrWhiteSpace(json)) continue;
            AutoCaptchaWait? part;
            try
            {
                part = JsonSerializer.Deserialize<AutoCaptchaWait>(json, JsonOptions);
            }
            catch (JsonException)
            {
                continue;
            }
            if (part is null || !part.Present) continue;
            merged = merged is null ? part : merged with
            {
                Solved = merged.Solved && part.Solved,
                WaitedMs = Math.Max(merged.WaitedMs, part.WaitedMs),
                Stages = [.. merged.Stages ?? [], .. part.Stages ?? []],
            };
        }
        return merged ?? new AutoCaptchaWait(false, false, 0);
    }

    public async Task<bool> ClickControlAsync(IPage page, string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var frame = FrameAt(page, key);
            var clicked = await frame.EvaluateAsync<bool>(BrowserScripts.ClickControl, key);
            if (!clicked) return false;
            try
            {
                await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded,
                    new PageWaitForLoadStateOptions { Timeout = 8000 });
            }
            catch (Exception error) when (error is not OperationCanceledException) { /* in-page dialogs do not reload */ }
            return true;
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException)
        {
            if (IsTargetClosedError(error)) throw;
            return false;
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

    public async Task<bool> ProbeAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _playwright ??= await Playwright.CreateAsync();
            LastError = null;
            return true;
        }
        catch (Exception error)
        {
            LastError = error.Message;
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public bool IsHeadlessConfigured => _headless ?? false;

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
        _context = null;
        _playwright = null;
        _gate.Dispose();
    }
}
