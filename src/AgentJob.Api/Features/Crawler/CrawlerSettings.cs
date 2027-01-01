using System.Text.Json;
using Microsoft.Extensions.Options;

namespace AgentJob.Api.Features.Crawler;

/// <summary>
/// Backend-only job-crawler tuning. There is no dialog for it any more: the batch size is a
/// workspace setting (<see cref="SourceOptions"/>), and the retry count, the LinkedIn page
/// gaps and the pause after a rate limit live in appsettings.json's Crawler section. The DTO
/// survives so the settings endpoint and <c>/api/health</c> can report the live values.
/// </summary>
public sealed record CrawlerSettingsDto(
    int LinkedInPageDelayMilliseconds,
    int LinkedInPageBudgetSeconds,
    int RateLimitCooldownMinutes,
    int SearchBudgetMinutes)
{
    /// <summary>Keeps every value inside the range the scan pipeline can work with.</summary>
    public CrawlerSettingsDto Normalized() => new(
        Clamp(LinkedInPageDelayMilliseconds, 0, 60000),
        Clamp(LinkedInPageBudgetSeconds, 0, 3600),
        Clamp(RateLimitCooldownMinutes, 0, 120),
        Clamp(SearchBudgetMinutes, 0, 240));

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
        options.LinkedInPageDelayMilliseconds,
        options.LinkedInPageBudgetSeconds,
        options.RateLimitCooldownMinutes,
        options.SearchBudgetMinutes);

    public static CrawlerOptions ToOptions(CrawlerOptions defaults, CrawlerSettingsDto settings)
    {
        var clean = settings.Normalized();
        // The fields the settings file does not carry stay on the shipped values.
        return new CrawlerOptions
        {
            Proxies = defaults.Proxies.ToList(),
            UserAgent = defaults.UserAgent,
            LinkedInSearchPageDelayMilliseconds = defaults.LinkedInSearchPageDelayMilliseconds,
            LinkedInPageDelayMilliseconds = clean.LinkedInPageDelayMilliseconds,
            LinkedInPageBudgetSeconds = clean.LinkedInPageBudgetSeconds,
            LinkedInDetailMinScore = defaults.LinkedInDetailMinScore,
            RateLimitRetryCount = defaults.RateLimitRetryCount,
            RateLimitRetryDelaySeconds = defaults.RateLimitRetryDelaySeconds,
            RateLimitCooldownMinutes = clean.RateLimitCooldownMinutes,
            SearchBudgetMinutes = clean.SearchBudgetMinutes,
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
