using System.Text;
using System.Text.Json;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Applications;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Profiles;
using AgentJob.Api.Features.Settings;
using Microsoft.EntityFrameworkCore;

namespace AgentJob.Api.Features.Notifications;

/// <summary>
/// Reads Telegram updates so questions can be answered and jobs checked from a phone.
/// </summary>
public sealed class TelegramPollingService(
    SettingsService settings,
    IDbContextFactory<AgentJobDb> dbFactory,
    ApplicationService applications,
    ILogger<TelegramPollingService> logger) : BackgroundService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };
    private const string OffsetKey = "TelegramUpdateOffset";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(8);
            try
            {
                var current = await settings.GetAsync(stoppingToken);
                if (current.TelegramEnabled &&
                    !string.IsNullOrWhiteSpace(current.TelegramBotToken) &&
                    !string.IsNullOrWhiteSpace(current.TelegramChatId))
                {
                    delay = TimeSpan.FromSeconds(3);
                    await PollAsync(current.TelegramBotToken, current.TelegramChatId.Trim(), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                logger.LogDebug(error, "Telegram polling failed");
            }
            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task PollAsync(string token, string chatId, CancellationToken cancellationToken)
    {
        var offset = await GetOffsetAsync(cancellationToken);
        var url = $"https://api.telegram.org/bot{token}/getUpdates?timeout=0&offset={offset}&allowed_updates=[\"message\"]";
        using var response = await Http.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True) return;
        if (!document.RootElement.TryGetProperty("result", out var updates) || updates.ValueKind != JsonValueKind.Array) return;

        long maxUpdateId = offset - 1;
        foreach (var update in updates.EnumerateArray())
        {
            if (update.TryGetProperty("update_id", out var idElement) && idElement.TryGetInt64(out var updateId))
                maxUpdateId = Math.Max(maxUpdateId, updateId);
            if (!update.TryGetProperty("message", out var message)) continue;
            var chatMatch = message.TryGetProperty("chat", out var chat) &&
                            chat.TryGetProperty("id", out var chatIdElement) &&
                            (chatIdElement.ValueKind == JsonValueKind.Number ? chatIdElement.GetRawText() : chatIdElement.GetString()) == chatId;
            if (!chatMatch) continue;
            var text = message.TryGetProperty("text", out var textElement) && textElement.ValueKind == JsonValueKind.String
                ? (textElement.GetString() ?? "").Trim()
                : "";
            if (text.Length == 0) continue;
            var reply = await HandleAsync(text, chatId, token, cancellationToken);
            if (!string.IsNullOrWhiteSpace(reply))
            {
                var error = await TelegramNotifier.SendAsync(token, chatId, reply, cancellationToken);
                if (error is not null) logger.LogWarning("Telegram reply failed: {Error}", error);
            }
        }
        if (maxUpdateId >= offset) await SaveOffsetAsync(maxUpdateId + 1, cancellationToken);
    }

    private async Task<string> HandleAsync(string text, string chatId, string token, CancellationToken cancellationToken)
    {
        _ = chatId;
        _ = token;
        if (text.StartsWith('/'))
        {
            var parts = text.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            var command = parts[0].Split('@')[0].ToLowerInvariant();
            return command switch
            {
                "/start" or "/help" => HelpText(),
                "/status" => await StatusAsync(cancellationToken),
                "/pending" or "/questions" => await PendingAsync(cancellationToken),
                "/answer" => await AnswerCommandAsync(parts, cancellationToken),
                "/matches" => await MatchesAsync(cancellationToken),
                "/apply" => await ApplyCommandAsync(parts, cancellationToken),
                _ => HelpText(),
            };
        }
        // A plain reply answers the newest open question.
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var question = await db.ApplicationQuestions
            .Where(q => !q.Answered)
            .OrderByDescending(q => q.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (question is null) return "There is no open question. Send /help to see commands.";
        var attempt = await applications.AnswerQuestionAsync(question.Id, text, cancellationToken);
        return $"Saved answer for “{Shorten(question.Label)}”. Application status: {attempt.Status}.";
    }

    private async Task<string> AnswerCommandAsync(string[] parts, CancellationToken cancellationToken)
    {
        if (parts.Length < 3) return "Use: /answer <id> <answer>";
        var idPart = parts[1].TrimStart('#').ToLowerInvariant();
        var answer = parts[2].Trim();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var pending = await db.ApplicationQuestions.AsNoTracking()
            .Where(q => !q.Answered)
            .ToListAsync(cancellationToken);
        var question = pending.FirstOrDefault(q => q.Id.ToString("N").StartsWith(idPart, StringComparison.OrdinalIgnoreCase));
        if (question is null) return $"No open question matches #{idPart}.";
        var attempt = await applications.AnswerQuestionAsync(question.Id, answer, cancellationToken);
        return $"Saved answer for “{Shorten(question.Label)}”. Application status: {attempt.Status}.";
    }

    private async Task<string> PendingAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var pending = await db.ApplicationQuestions.AsNoTracking()
            .Where(q => !q.Answered)
            .OrderByDescending(q => q.CreatedAt)
            .Take(10)
            .ToListAsync(cancellationToken);
        if (pending.Count == 0) return "No pending questions.";
        var builder = new StringBuilder("Pending questions:\n");
        foreach (var question in pending)
            builder.AppendLine($"- #{question.Id.ToString("N")[..8]} {Shorten(question.Label)}");
        builder.Append("Reply with the answer, or use /answer <id> <answer>.");
        return builder.ToString();
    }

    private async Task<string> StatusAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var workspaces = await db.Workspaces.AsNoTracking().ToListAsync(cancellationToken);
        var listings = await db.Listings.AsNoTracking()
            .Select(l => new { l.WorkspaceId, l.Status, l.Score, l.Excluded, l.Eligibility })
            .ToListAsync(cancellationToken);
        var pending = await db.ApplicationQuestions.AsNoTracking().CountAsync(q => !q.Answered, cancellationToken);
        var active = await db.ApplicationAttempts.AsNoTracking()
            .CountAsync(a => a.Status == "queued" || a.Status == "opening" || a.Status == "needs_user" ||
                             a.Status == "needs_input" || a.Status == "ready" || a.Status == "submitting", cancellationToken);
        if (workspaces.Count == 0) return "No workspaces yet.";
        var builder = new StringBuilder("AgentJob status:\n");
        foreach (var workspace in workspaces)
        {
            var profile = WorkspaceJson.ReadProfile(workspace.ProfileJson);
            var rows = listings.Where(l => l.WorkspaceId == workspace.Id).ToList();
            var strong = rows.Count(l => !l.Excluded && l.Eligibility != "mismatch" && l.Score >= profile.MinScore &&
                                        l.Status != "dismissed" && l.Status != "rejected");
            builder.AppendLine($"- {workspace.Title}: {strong} strong, {rows.Count} tracked, {rows.Count(l => l.Status == "applied")} applied");
        }
        builder.AppendLine($"Applications in progress: {active}. Pending questions: {pending}.");
        return builder.ToString();
    }

    private async Task<string> MatchesAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var listings = await db.Listings.AsNoTracking()
            .Where(l => !l.Excluded && l.Eligibility != "mismatch" && l.Status != "dismissed" && l.Status != "rejected" && l.Status != "applied")
            .OrderByDescending(l => l.Score)
            .ThenByDescending(l => l.PostedDate)
            .Take(6)
            .ToListAsync(cancellationToken);
        if (listings.Count == 0) return "No active matches yet.";
        var builder = new StringBuilder("Top matches:\n");
        foreach (var listing in listings)
            builder.AppendLine($"- #{listing.Id.ToString("N")[..8]} {listing.Score} {listing.Title} — {listing.Company}");
        builder.Append("Use /apply <id> to auto apply to a listing.");
        return builder.ToString();
    }

    private async Task<string> ApplyCommandAsync(string[] parts, CancellationToken cancellationToken)
    {
        if (parts.Length < 2) return "Use: /apply <id>";
        var idPart = parts[1].TrimStart('#').ToLowerInvariant();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var listings = await db.Listings.AsNoTracking().Select(l => l.Id).ToListAsync(cancellationToken);
        var id = listings.FirstOrDefault(value => value.ToString("N").StartsWith(idPart, StringComparison.OrdinalIgnoreCase));
        if (id == Guid.Empty) return $"No listing matches #{idPart}.";
        try
        {
            var attempt = await applications.StartAsync(id, "auto", cancellationToken);
            return $"Auto apply started. Status: {attempt.Status}. {attempt.Note}";
        }
        catch (Exception error) when (error is ConflictException or ValidationProblemException or NotFoundException)
        {
            return error.Message;
        }
    }

    private static string HelpText() =>
        "AgentJob commands:\n" +
        "/status — workspace summary\n" +
        "/matches — top open matches\n" +
        "/apply <id> — auto apply to a listing\n" +
        "/pending — questions waiting for answers\n" +
        "/answer <id> <answer> — answer a question\n" +
        "A plain reply answers the newest open question.";

    private async Task<long> GetOffsetAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.AppSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == OffsetKey, cancellationToken);
        return row is not null && long.TryParse(row.Value, out var value) ? value : 0;
    }

    private async Task SaveOffsetAsync(long offset, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.AppSettings.FirstOrDefaultAsync(x => x.Key == OffsetKey, cancellationToken);
        if (row is null)
        {
            row = new AppSetting { Key = OffsetKey, Value = offset.ToString() };
            db.AppSettings.Add(row);
        }
        else
        {
            row.Value = offset.ToString();
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    private static string Shorten(string label) => label.Length <= 80 ? label : label[..80] + "…";
}
