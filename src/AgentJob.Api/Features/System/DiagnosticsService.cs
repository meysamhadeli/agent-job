using AgentJob.Api.Data;
using AgentJob.Api.Features.Applications;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Settings;
using Microsoft.EntityFrameworkCore;

namespace AgentJob.Api.Features.System;

public sealed record DiagnosticsDto(
    string Version,
    string DataDirectory,
    string DatabasePath,
    long DatabaseBytes,
    int Workspaces,
    int Listings,
    int ActiveApplications,
    int PendingQuestions,
    int Contacts,
    bool BrowserReady,
    string? BrowserError,
    string BrowserProfileDirectory,
    bool AiConfigured,
    bool TelegramConfigured,
    DateTimeOffset CheckedAt);

public sealed class DiagnosticsService(
    IDbContextFactory<AgentJobDb> dbFactory,
    StoragePaths paths,
    BrowserAutomation browser,
    SettingsService settings,
    TimeProvider time)
{
    public async Task<DiagnosticsDto> GetAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var databasePath = Path.Combine(paths.DataDirectory, "autojob.db");
        var configuredPath = GetDatabasePath(db);
        if (!string.IsNullOrWhiteSpace(configuredPath)) databasePath = configuredPath;
        var databaseBytes = File.Exists(databasePath) ? new FileInfo(databasePath).Length : 0;
        var current = await settings.GetAsync(cancellationToken);
        var browserReady = await browser.ProbeAsync(cancellationToken);
        var profileDirectory = browser.ProfileDirectory
            ?? (string.IsNullOrWhiteSpace(current.ChromeProfilePath)
                ? paths.DefaultChromeProfileDirectory
                : Path.GetFullPath(Path.IsPathRooted(current.ChromeProfilePath)
                    ? current.ChromeProfilePath
                    : Path.Combine(paths.DataDirectory, current.ChromeProfilePath)));
        return new DiagnosticsDto(
            typeof(DiagnosticsService).Assembly.GetName().Version?.ToString() ?? "1.0.0",
            paths.DataDirectory,
            databasePath,
            databaseBytes,
            await db.Workspaces.CountAsync(cancellationToken),
            await db.Listings.CountAsync(cancellationToken),
            await db.ApplicationAttempts.CountAsync(a => a.Status == "queued" || a.Status == "opening" ||
                a.Status == "needs_user" || a.Status == "needs_input" || a.Status == "ready" || a.Status == "submitting", cancellationToken),
            await db.ApplicationQuestions.CountAsync(q => !q.Answered, cancellationToken),
            await db.Contacts.CountAsync(cancellationToken),
            browserReady,
            browser.LastError,
            profileDirectory,
            current.AiEnabled && !string.IsNullOrWhiteSpace(current.AiBaseUrl) && !string.IsNullOrWhiteSpace(current.AiModel),
            current.TelegramEnabled && !string.IsNullOrWhiteSpace(current.TelegramBotToken) && !string.IsNullOrWhiteSpace(current.TelegramChatId),
            time.GetUtcNow());
    }

    private static string? GetDatabasePath(AgentJobDb db)
    {
        try
        {
            return db.Database.GetDbConnection().DataSource;
        }
        catch
        {
            return null;
        }
    }
}
