using System.Text.Json;
using Microsoft.Extensions.Options;

namespace AgentJob.Api.Features.Crawler;

/// <summary>
/// Editable job-crawler settings, saved from the settings dialog's Job crawler tab. The defaults
/// come from appsettings.json's Crawler section and are tuned for LinkedIn's guest search: a 50-job
/// batch (saved to the feed as soon as it arrives), a 7 s gap between LinkedIn page reads and two
/// retries after a 429 with growing pauses.
/// </summary>
public sealed record CrawlerSettingsDto(
    int LinkedInResultsPerRequest,
    int LinkedInSearchPageDelayMilliseconds,
    int LinkedInPageDelayMilliseconds,
    int LinkedInPageBudgetSeconds,
    int RateLimitRetryCount,
    int RateLimitRetryDelaySeconds,
    int RateLimitCooldownMinutes,
    int SearchBudgetMinutes,
    int BatchParallelism = CrawlerOptions.DefaultBatchParallelism)
{
    /// <summary>Keeps every value inside the range the scan pipeline can work with.</summary>
    public CrawlerSettingsDto Normalized() => new(
        Math.Clamp(LinkedInResultsPerRequest, CrawlerOptions.MinBatchSize, CrawlerOptions.MaxResultsPerRequest),
        Clamp(LinkedInSearchPageDelayMilliseconds, 0, 60000),
        Clamp(LinkedInPageDelayMilliseconds, 0, 60000),
        Clamp(LinkedInPageBudgetSeconds, 0, 3600),
        Clamp(RateLimitRetryCount, 0, 10),
        Clamp(RateLimitRetryDelaySeconds, 0, 600),
        Clamp(RateLimitCooldownMinutes, 0, 120),
        Clamp(SearchBudgetMinutes, 0, 240),
        // Rows saved before this setting existed carry no value: keep the shipped default.
        Clamp(BatchParallelism <= 0 ? CrawlerOptions.DefaultBatchParallelism : BatchParallelism, 1, CrawlerOptions.MaxBatchParallelism));

    private static int Clamp(int value, int min, int max) => Math.Clamp(value, min, max);
}

/// <summary>
/// The live crawler options: the appsettings.json values with the settings dialog's overrides on
/// top. The proxies come from the general settings' Proxy tab (<see cref="ApplyProxies"/>). Every
/// consumer resolves <see cref="IOptions{CrawlerOptions}"/>, which points at this store, so a
/// change saved in the desk applies to the next scan without an app restart.
/// </summary>
public sealed class CrawlerSettingsStore(CrawlerOptions defaults)
{
    private readonly CrawlerOptions _defaults = defaults;
    private volatile IReadOnlyList<string> _proxies = [];
    private CrawlerSettingsDto? _settings;
    private volatile CrawlerOptions _current = defaults;

    public CrawlerOptions Current => _current;

    /// <summary>What appsettings.json ships; the dialog offers it as "Use recommended defaults".</summary>
    public CrawlerSettingsDto Defaults => ToDto(_defaults);

    public CrawlerSettingsDto Settings => ToDto(_current);

    /// <summary>Rebuilds the live options from the shipped defaults plus the saved settings.</summary>
    public void Apply(CrawlerSettingsDto? settings)
    {
        _settings = settings;
        Rebuild();
    }

    /// <summary>Applies the proxy list saved in the general settings' Proxy tab.</summary>
    public void ApplyProxies(bool enabled, IReadOnlyList<string>? proxies)
    {
        _proxies = enabled ? CleanProxies(proxies) : [];
        Rebuild();
    }

    private void Rebuild()
    {
        var options = _settings is null
            ? ToOptions(_defaults, ToDto(_defaults))
            : ToOptions(_defaults, _settings.Normalized());
        options.Proxies = _proxies.ToList();
        _current = options;
    }

    public static IReadOnlyList<string> CleanProxies(IEnumerable<string?>? values) =>
        (values ?? [])
            .Select(value => (value ?? "").Trim())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static CrawlerSettingsDto ToDto(CrawlerOptions options) => new(
        options.LinkedInResultsPerRequest,
        options.LinkedInSearchPageDelayMilliseconds,
        options.LinkedInPageDelayMilliseconds,
        options.LinkedInPageBudgetSeconds,
        options.RateLimitRetryCount,
        options.RateLimitRetryDelaySeconds,
        options.RateLimitCooldownMinutes,
        options.SearchBudgetMinutes,
        options.BatchParallelism);

    public static CrawlerOptions ToOptions(CrawlerOptions defaults, CrawlerSettingsDto settings)
    {
        var clean = settings.Normalized();
        // The fields the settings file does not carry stay on the shipped values.
        return new CrawlerOptions
        {
            Proxies = defaults.Proxies.ToList(),
            LinkedInResultsPerRequest = clean.LinkedInResultsPerRequest,
            LinkedInSearchPageDelayMilliseconds = clean.LinkedInSearchPageDelayMilliseconds,
            UserAgent = defaults.UserAgent,
            LinkedInPageDelayMilliseconds = clean.LinkedInPageDelayMilliseconds,
            LinkedInPageBudgetSeconds = clean.LinkedInPageBudgetSeconds,
            RateLimitRetryCount = clean.RateLimitRetryCount,
            RateLimitRetryDelaySeconds = clean.RateLimitRetryDelaySeconds,
            RateLimitCooldownMinutes = clean.RateLimitCooldownMinutes,
            SearchBudgetMinutes = clean.SearchBudgetMinutes,
            BatchParallelism = clean.BatchParallelism,
            LinkedInLogoRequestsPerRun = defaults.LinkedInLogoRequestsPerRun,
            LinkedInLogoBudgetSeconds = defaults.LinkedInLogoBudgetSeconds,
            WebsiteLogoRequestsPerRun = defaults.WebsiteLogoRequestsPerRun,
            WebsiteLogoBudgetSeconds = defaults.WebsiteLogoBudgetSeconds,
            DescriptionPageRequestsPerRun = defaults.DescriptionPageRequestsPerRun,
            DescriptionPageBudgetSeconds = defaults.DescriptionPageBudgetSeconds,
        };
    }

    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web);
}

/// <summary>Makes every <c>IOptions&lt;CrawlerOptions&gt;.Value</c> read the store's live options.</summary>
public sealed class LiveCrawlerOptions(CrawlerSettingsStore store) : IOptions<CrawlerOptions>
{
    public CrawlerOptions Value => store.Current;
}
