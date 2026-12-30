using System.Text.Json;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Crawler;
using Microsoft.EntityFrameworkCore;

namespace AgentJob.Api.Features.Settings;

public sealed record AppSettingsDto(
    bool TelegramEnabled,
    string TelegramBotToken,
    string TelegramChatId,
    bool TelegramNotifyScans,
    bool TelegramNotifyStrongMatches,
    string ApplicationMode,
    bool AutoCoverLetter,
    bool AutoAttachResume,
    int AutoApplyDailyLimit,
    int OutreachDailyLimit,
    bool BrowserHeadless,
    string ChromeProfilePath,
    bool AiEnabled,
    string AiBaseUrl,
    string AiApiKey,
    string AiModel,
    string AutofillFieldPatternsJson,
    string AutofillOptionSynonymsJson,
    CrawlerSettingsDto Crawler,
    CrawlerSettingsDto CrawlerDefaults,
    bool ProxyEnabled,
    IReadOnlyList<string> Proxies);

public sealed record UpdateAppSettingsRequest(
    bool? TelegramEnabled,
    string? TelegramBotToken,
    string? TelegramChatId,
    bool? TelegramNotifyScans,
    bool? TelegramNotifyStrongMatches,
    string? ApplicationMode,
    bool? AutoCoverLetter,
    bool? AutoAttachResume,
    int? AutoApplyDailyLimit,
    int? OutreachDailyLimit,
    bool? BrowserHeadless,
    string? ChromeProfilePath,
    bool? AiEnabled,
    string? AiBaseUrl,
    string? AiApiKey,
    string? AiModel,
    string? AutofillFieldPatternsJson,
    string? AutofillOptionSynonymsJson,
    CrawlerSettingsDto? Crawler = null,
    bool? ProxyEnabled = null,
    IReadOnlyList<string>? Proxies = null);

/// <summary>The general proxy settings: whether the saved proxies are used and the list itself.</summary>
public sealed record ProxySettings(bool Enabled, IReadOnlyList<string> Proxies);

public sealed record TelegramTestRequest(string? BotToken, string? ChatId);

public sealed record TelegramTestResponse(bool Ok, string Message);

public sealed class SettingsService(
    IDbContextFactory<AgentJobDb> dbFactory,
    CrawlerSettingsStore? crawler = null)
{
    private const string TelegramEnabledKey = "TelegramEnabled";
    private const string TelegramTokenKey = "TelegramBotToken";
    private const string TelegramChatIdKey = "TelegramChatId";
    private const string TelegramNotifyScansKey = "TelegramNotifyScans";
    private const string TelegramNotifyStrongKey = "TelegramNotifyStrongMatches";
    private const string ApplicationModeKey = "ApplicationMode";
    private const string AutoCoverLetterKey = "AutoCoverLetter";
    private const string AutoAttachResumeKey = "AutoAttachResume";
    private const string AutoApplyDailyLimitKey = "AutoApplyDailyLimit";
    private const string OutreachDailyLimitKey = "OutreachDailyLimit";
    private const string BrowserHeadlessKey = "BrowserHeadless";
    private const string ChromeProfilePathKey = "ChromeProfilePath";
    private const string AiEnabledKey = "AiEnabled";
    private const string AiBaseUrlKey = "AiBaseUrl";
    private const string AiApiKeyKey = "AiApiKey";
    private const string AiModelKey = "AiModel";
    private const string AutofillFieldPatternsKey = "AutofillFieldPatterns";
    private const string AutofillOptionSynonymsKey = "AutofillOptionSynonyms";
    private const string CrawlerSettingsKey = "CrawlerSettings";
    private const string ProxyEnabledKey = "ProxyEnabled";
    private const string ProxyListKey = "ProxyList";

    public const string DefaultAutofillFieldPatternsJson = "{}";
    public const string DefaultAutofillOptionSynonymsJson =
        "{\"yes\":[\"ja\",\"oui\",\"sí\",\"sì\",\"da\",\"tak\"],\"no\":[\"nein\",\"non\",\"nicht\",\"ne\",\"nie\"]}";

    public async Task<AppSettingsDto> GetAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.AppSettings.AsNoTracking().ToDictionaryAsync(row => row.Key, row => row.Value, cancellationToken);
        var mode = rows.GetValueOrDefault(ApplicationModeKey, "collect").Trim().ToLowerInvariant();
        // Review mode was removed; a workspace still set to it moves to auto apply.
        if (mode == "review") mode = "auto";
        if (mode is not ("collect" or "auto")) mode = "collect";
        var proxy = ReadProxySettings(rows);
        return new AppSettingsDto(
            ReadBool(rows, TelegramEnabledKey, false),
            rows.GetValueOrDefault(TelegramTokenKey, ""),
            rows.GetValueOrDefault(TelegramChatIdKey, ""),
            ReadBool(rows, TelegramNotifyScansKey, true),
            ReadBool(rows, TelegramNotifyStrongKey, true),
            mode,
            ReadBool(rows, AutoCoverLetterKey, true),
            ReadBool(rows, AutoAttachResumeKey, true),
            ReadInt(rows, AutoApplyDailyLimitKey, 5, 0, 100),
            ReadInt(rows, OutreachDailyLimitKey, 10, 0, 200),
            ReadBool(rows, BrowserHeadlessKey, false),
            rows.GetValueOrDefault(ChromeProfilePathKey, ""),
            ReadBool(rows, AiEnabledKey, false),
            rows.GetValueOrDefault(AiBaseUrlKey, "https://api.openai.com/v1"),
            rows.GetValueOrDefault(AiApiKeyKey, ""),
            rows.GetValueOrDefault(AiModelKey, "gpt-4o-mini"),
            rows.GetValueOrDefault(AutofillFieldPatternsKey, DefaultAutofillFieldPatternsJson),
            rows.GetValueOrDefault(AutofillOptionSynonymsKey, DefaultAutofillOptionSynonymsJson),
            crawler?.Settings ?? CrawlerSettingsStore.ToDto(new CrawlerOptions()),
            crawler?.Defaults ?? CrawlerSettingsStore.ToDto(new CrawlerOptions()),
            proxy.Enabled,
            proxy.Proxies);
    }

    /// <summary>
    /// The proxy settings saved in the general settings' Proxy tab. A database written before the
    /// tab existed kept its proxies on the CrawlerSettings row; those are picked up as long as the
    /// new rows are absent, so an existing setup keeps working.
    /// </summary>
    public static async Task<ProxySettings> ReadProxySettingsAsync(AgentJobDb db, CancellationToken cancellationToken = default)
    {
        var keys = new[] { ProxyEnabledKey, ProxyListKey, CrawlerSettingsKey };
        var rows = await db.AppSettings.AsNoTracking()
            .Where(row => keys.Contains(row.Key))
            .ToDictionaryAsync(row => row.Key, row => row.Value, cancellationToken);
        return ReadProxySettings(rows);
    }

    private static ProxySettings ReadProxySettings(Dictionary<string, string> rows)
    {
        if (rows.ContainsKey(ProxyListKey))
        {
            var list = ParseProxyList(rows[ProxyListKey]);
            var enabled = rows.TryGetValue(ProxyEnabledKey, out var raw) && bool.TryParse(raw, out var parsed)
                ? parsed
                : list.Count > 0;
            return new ProxySettings(enabled, list);
        }
        if (rows.TryGetValue(CrawlerSettingsKey, out var crawlerJson) && !string.IsNullOrWhiteSpace(crawlerJson))
        {
            try
            {
                using var document = JsonDocument.Parse(crawlerJson);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in document.RootElement.EnumerateObject())
                    {
                        if (!string.Equals(property.Name, "proxies", StringComparison.OrdinalIgnoreCase)) continue;
                        var legacy = ParseProxyArray(property.Value);
                        return new ProxySettings(legacy.Count > 0, legacy);
                    }
                }
            }
            catch (JsonException)
            {
                // An unreadable legacy row simply means no proxies.
            }
        }
        return new ProxySettings(false, []);
    }

    private static ProxySettings ReadProxySettings(Dictionary<string, AppSetting> rows) =>
        ReadProxySettings(rows.ToDictionary(pair => pair.Key, pair => pair.Value.Value, StringComparer.Ordinal));

    private static IReadOnlyList<string> ParseProxyList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var text = raw.Trim();
        if (text.StartsWith('['))
        {
            try
            {
                using var document = JsonDocument.Parse(text);
                return ParseProxyArray(document.RootElement);
            }
            catch (JsonException)
            {
                // Fall through to the line-based reader.
            }
        }
        return CrawlerSettingsStore.CleanProxies(text.Split(['\n', '\r', ',', ';'], StringSplitOptions.RemoveEmptyEntries));
    }

    private static IReadOnlyList<string> ParseProxyArray(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array) return [];
        var values = new List<string>();
        foreach (var item in element.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String) values.Add(item.GetString() ?? "");
        return CrawlerSettingsStore.CleanProxies(values);
    }

    /// <summary>
    /// The crawler overrides saved in the settings dialog. The startup path reads this row so the
    /// live options match the desk before the first scan.
    /// </summary>
    public static async Task<CrawlerSettingsDto?> ReadCrawlerSettingsAsync(AgentJobDb db, CancellationToken cancellationToken = default)
    {
        var row = await db.AppSettings.AsNoTracking().FirstOrDefaultAsync(setting => setting.Key == CrawlerSettingsKey, cancellationToken);
        if (string.IsNullOrWhiteSpace(row?.Value)) return null;
        try
        {
            return JsonSerializer.Deserialize<CrawlerSettingsDto>(row.Value, CrawlerSettingsStore.JsonOptions)?.Normalized();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<AppSettingsDto> UpdateAsync(UpdateAppSettingsRequest request, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.AppSettings.ToDictionaryAsync(row => row.Key, row => row, cancellationToken);

        SetBool(db, rows, TelegramEnabledKey, request.TelegramEnabled);
        SetString(db, rows, TelegramTokenKey, request.TelegramBotToken?.Trim());
        SetString(db, rows, TelegramChatIdKey, request.TelegramChatId?.Trim());
        SetBool(db, rows, TelegramNotifyScansKey, request.TelegramNotifyScans);
        SetBool(db, rows, TelegramNotifyStrongKey, request.TelegramNotifyStrongMatches);
        if (request.ApplicationMode is not null)
        {
            var mode = request.ApplicationMode.Trim().ToLowerInvariant();
            if (mode == "review") mode = "auto";
            if (mode is not ("collect" or "auto"))
                throw new ValidationProblemException("Application mode must be collect or auto.");
            SetString(db, rows, ApplicationModeKey, mode);
        }
        SetBool(db, rows, AutoCoverLetterKey, request.AutoCoverLetter);
        SetBool(db, rows, AutoAttachResumeKey, request.AutoAttachResume);
        if (request.AutoApplyDailyLimit is not null)
            SetString(db, rows, AutoApplyDailyLimitKey, Math.Clamp(request.AutoApplyDailyLimit.Value, 0, 100).ToString());
        if (request.OutreachDailyLimit is not null)
            SetString(db, rows, OutreachDailyLimitKey, Math.Clamp(request.OutreachDailyLimit.Value, 0, 200).ToString());
        SetBool(db, rows, BrowserHeadlessKey, request.BrowserHeadless);
        SetString(db, rows, ChromeProfilePathKey, request.ChromeProfilePath?.Trim());
        SetBool(db, rows, AiEnabledKey, request.AiEnabled);
        SetString(db, rows, AiBaseUrlKey, request.AiBaseUrl?.Trim());
        SetString(db, rows, AiApiKeyKey, request.AiApiKey?.Trim());
        SetString(db, rows, AiModelKey, request.AiModel?.Trim());
        if (request.AutofillFieldPatternsJson is not null)
            SetString(db, rows, AutofillFieldPatternsKey, ValidateDictionaryJson(request.AutofillFieldPatternsJson, "Field patterns"));
        if (request.AutofillOptionSynonymsJson is not null)
            SetString(db, rows, AutofillOptionSynonymsKey, ValidateDictionaryJson(request.AutofillOptionSynonymsJson, "Option synonyms"));
        // A database from before the Proxy tab kept its proxies on the CrawlerSettings row. Read them
        // before that row is rewritten, so saving crawler limits never loses the proxy list.
        var currentProxy = ReadProxySettings(rows);
        CrawlerSettingsDto? crawlerSettings = null;
        if (request.Crawler is not null)
        {
            crawlerSettings = request.Crawler.Normalized();
            SetString(db, rows, CrawlerSettingsKey, JsonSerializer.Serialize(crawlerSettings, CrawlerSettingsStore.JsonOptions));
        }
        ProxySettings? proxySettings = null;
        if (request.ProxyEnabled is not null || request.Proxies is not null)
        {
            var enabled = request.ProxyEnabled ?? currentProxy.Enabled;
            var proxies = request.Proxies is not null ? CrawlerSettingsStore.CleanProxies(request.Proxies) : currentProxy.Proxies;
            SetBool(db, rows, ProxyEnabledKey, enabled);
            SetString(db, rows, ProxyListKey, JsonSerializer.Serialize(proxies));
            proxySettings = new ProxySettings(enabled, proxies);
        }
        else if (crawlerSettings is not null && currentProxy.Proxies.Count > 0)
        {
            SetBool(db, rows, ProxyEnabledKey, currentProxy.Enabled);
            SetString(db, rows, ProxyListKey, JsonSerializer.Serialize(currentProxy.Proxies));
            proxySettings = currentProxy;
        }

        await db.SaveChangesAsync(cancellationToken);
        // The live options follow the desk right away: the next scan uses the saved limits and proxies.
        if (crawlerSettings is not null) crawler?.Apply(crawlerSettings);
        if (proxySettings is not null) crawler?.ApplyProxies(proxySettings.Enabled, proxySettings.Proxies);
        return await GetAsync(cancellationToken);
    }

    private static bool ReadBool(Dictionary<string, string> rows, string key, bool fallback) =>
        rows.TryGetValue(key, out var value) && bool.TryParse(value, out var parsed) ? parsed : fallback;

    /// <summary>Validates an editable dictionary document: must be a JSON object of string or string-array values.</summary>
    private static string ValidateDictionaryJson(string json, string name)
    {
        var text = json.Trim();
        if (text.Length == 0) return "{}";
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new ValidationProblemException($"{name} must be a JSON object: {{\"concept\": [\"phrase\"]}}.");
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Array) continue;
                throw new ValidationProblemException($"{name}: values for “{property.Name}” must be a string or an array of strings.");
            }
        }
        catch (JsonException)
        {
            throw new ValidationProblemException($"{name} is not valid JSON.");
        }
        return text;
    }

    private static int ReadInt(Dictionary<string, string> rows, string key, int fallback, int min, int max) =>
        rows.TryGetValue(key, out var value) && int.TryParse(value, out var parsed)
            ? Math.Clamp(parsed, min, max)
            : fallback;

    private static void SetString(AgentJobDb db, Dictionary<string, AppSetting> rows, string key, string? value)
    {
        if (value is null) return;
        if (rows.TryGetValue(key, out var row))
        {
            row.Value = value;
        }
        else
        {
            var setting = new AppSetting { Key = key, Value = value };
            db.AppSettings.Add(setting);
            rows[key] = setting;
        }
    }

    private static void SetBool(AgentJobDb db, Dictionary<string, AppSetting> rows, string key, bool? value)
    {
        if (value is null) return;
        var text = value.Value ? "true" : "false";
        if (rows.TryGetValue(key, out var row))
        {
            row.Value = text;
        }
        else
        {
            var setting = new AppSetting { Key = key, Value = text };
            db.AppSettings.Add(setting);
            rows[key] = setting;
        }
    }
}
