using System.Net.Http.Json;
using System.Text;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Profiles;
using AgentJob.Api.Features.Settings;

namespace AgentJob.Api.Features.Notifications;

public sealed class TelegramNotifier(
    SettingsService settings,
    ILogger<TelegramNotifier> logger)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public async Task<TelegramTestResponse> SendTestAsync(
        string? botToken = null,
        string? chatId = null,
        CancellationToken cancellationToken = default)
    {
        var current = await settings.GetAsync(cancellationToken);
        var token = string.IsNullOrWhiteSpace(botToken) ? current.TelegramBotToken : botToken.Trim();
        var chat = string.IsNullOrWhiteSpace(chatId) ? current.TelegramChatId : chatId.Trim();
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(chat))
            return new TelegramTestResponse(false, "Add both a bot token and a chat ID first.");
        var error = await SendAsync(token, chat, "AgentJob test message. Telegram notifications are working.", cancellationToken);
        return error is null
            ? new TelegramTestResponse(true, "Test message sent.")
            : new TelegramTestResponse(false, error);
    }

    public async Task NotifyScanFinishedAsync(
        Workspace workspace,
        ScanRun run,
        SearchProfile profile,
        IReadOnlyList<Listing> strongNewListings,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var current = await settings.GetAsync(cancellationToken);
            if (!current.TelegramEnabled || !current.TelegramNotifyScans) return;
            if (string.IsNullOrWhiteSpace(current.TelegramBotToken) || string.IsNullOrWhiteSpace(current.TelegramChatId)) return;

            var builder = new StringBuilder();
            var icon = run.Status switch
            {
                "completed" => "Scan finished",
                "partial" => "Scan finished with issues",
                _ => "Scan failed",
            };
            builder.AppendLine($"{icon}: {workspace.Title}");
            if (!string.IsNullOrWhiteSpace(run.Error)) builder.AppendLine($"Error: {run.Error}");
            else
            {
                builder.AppendLine($"Found {run.FoundCount}, new {run.NewCount}, strong new {run.StrongMatchCount}.");
                if (!string.IsNullOrWhiteSpace(run.Stage) && run.FinishedAt is not null)
                    builder.AppendLine($"Finished {run.FinishedAt:yyyy-MM-dd HH:mm} UTC");
            }

            if (current.TelegramNotifyStrongMatches && strongNewListings.Count > 0)
            {
                builder.AppendLine();
                builder.AppendLine($"Top matches (score {profile.MinScore}+):");
                foreach (var listing in strongNewListings.Take(6))
                {
                    var url = !string.IsNullOrWhiteSpace(listing.DirectUrl) ? listing.DirectUrl : listing.JobUrl;
                    builder.AppendLine($"- {listing.Score} {listing.Title} — {listing.Company}{(string.IsNullOrWhiteSpace(listing.Location) ? "" : $" ({listing.Location})")}");
                    if (!string.IsNullOrWhiteSpace(url)) builder.AppendLine($"  {url}");
                }
                if (strongNewListings.Count > 6) builder.AppendLine($"…and {strongNewListings.Count - 6} more.");
            }

            var error = await SendAsync(current.TelegramBotToken, current.TelegramChatId, builder.ToString().Trim(), cancellationToken);
            if (error is not null) logger.LogWarning("Telegram notification failed: {Error}", error);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning(error, "Telegram notification could not be sent");
        }
    }

    public async Task SendTextAsync(string text, CancellationToken cancellationToken = default)
    {
        try
        {
            var current = await settings.GetAsync(cancellationToken);
            if (!current.TelegramEnabled) return;
            if (string.IsNullOrWhiteSpace(current.TelegramBotToken) || string.IsNullOrWhiteSpace(current.TelegramChatId)) return;
            var error = await SendAsync(current.TelegramBotToken, current.TelegramChatId, text, cancellationToken);
            if (error is not null) logger.LogWarning("Telegram message failed: {Error}", error);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning(error, "Telegram message could not be sent");
        }
    }

    public static async Task<string?> SendAsync(
        string botToken,
        string chatId,
        string text,
        CancellationToken cancellationToken)
    {
        try
        {
            var url = $"https://api.telegram.org/bot{botToken}/sendMessage";
            using var response = await Http.PostAsJsonAsync(url, new
            {
                chat_id = chatId,
                text,
                disable_web_page_preview = true,
            }, cancellationToken);
            if (response.IsSuccessStatusCode) return null;
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (body.Length > 300) body = body[..300];
            return $"Telegram answered {(int)response.StatusCode}: {body}";
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            return error.Message;
        }
    }
}
