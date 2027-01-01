using System.Text;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Dtos;
using AgentJob.Api.Features.Applications;
using AgentJob.Api.Features.Assistant;
using AgentJob.Api.Features.Autofill;
using AgentJob.Api.Features.Candidate;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Listings;
using AgentJob.Api.Features.Contacts;
using AgentJob.Api.Features.Workspaces;
using AgentJob.Api.Features.Scans;
using AgentJob.Api.Features.Settings;
using AgentJob.Api.Features.System;
using AgentJob.Api.Features.Crawler;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AgentJob.Api.Endpoints;

public static class ApiEndpoints
{
    public static void MapApiEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/health", HealthAsync);

        var workspaces = api.MapGroup("/workspaces");
        workspaces.MapGet("", ListWorkspacesAsync);
        workspaces.MapPost("", CreateWorkspaceAsync);
        workspaces.MapGet("/{id:guid}", GetWorkspaceAsync);
        workspaces.MapPut("/{id:guid}", UpdateWorkspaceAsync);
        workspaces.MapDelete("/{id:guid}", DeleteWorkspaceAsync);
        workspaces.MapPost("/{id:guid}/cv", UploadCvAsync).DisableAntiforgery();
        workspaces.MapPost("/{id:guid}/rescore", RescoreAsync);
        workspaces.MapPost("/{id:guid}/liveness", CheckWorkspaceLivenessAsync);
        workspaces.MapPost("/{id:guid}/scan", StartScanAsync);
        workspaces.MapPost("/{id:guid}/scan/cancel", CancelScanAsync);
        workspaces.MapPost("/{id:guid}/scan/retry", RetryScanNowAsync);
        workspaces.MapPost("/{id:guid}/scan/skip", SkipScanBoardAsync);
        workspaces.MapPost("/{id:guid}/polish/stop", StopPolishAsync);
        workspaces.MapPost("/{id:guid}/polish/resume", ResumePolishAsync);
        workspaces.MapPost("/{id:guid}/suggest-terms", SuggestSearchTermsAsync);
        workspaces.MapPost("/suggest-terms", SuggestSearchTermsDraftAsync);
        workspaces.MapPost("/{id:guid}/draft-description", DraftDescriptionAsync);
        workspaces.MapPost("/draft-description", DraftDescriptionDraftAsync);
        workspaces.MapPost("/{id:guid}/logos/refresh", RefreshLogosAsync);
        workspaces.MapPost("/{id:guid}/descriptions/heal", HealDescriptionsAsync);
        workspaces.MapGet("/{id:guid}/runs", ListRunsAsync);
        workspaces.MapGet("/{id:guid}/search-queue", ListSearchQueueAsync);
        workspaces.MapPost("/{id:guid}/search-queue/{taskId:guid}/skip", SkipQueuedSearchAsync);
        workspaces.MapGet("/{id:guid}/listings", ListListingsAsync);
        workspaces.MapGet("/{id:guid}/export", ExportAsync);

        var runs = api.MapGroup("/runs");
        runs.MapGet("/{id:guid}", GetRunAsync);
        runs.MapGet("/{id:guid}/tasks", ListRunTasksAsync);
        runs.MapPost("/{id:guid}/resume", ResumeRunAsync);

        var listings = api.MapGroup("/listings");
        listings.MapGet("/{id:guid}", GetListingAsync);
        listings.MapPatch("/{id:guid}", UpdateListingAsync);
        listings.MapPost("/{id:guid}/cover-letter", GenerateCoverLetterAsync);
        listings.MapPost("/{id:guid}/cover-letter/ai", GenerateAiCoverLetterAsync);
        listings.MapGet("/{id:guid}/cover-letter.pdf", CoverLetterPdfAsync);
        listings.MapPost("/{id:guid}/liveness", CheckListingLivenessAsync);
        listings.MapPost("/{id:guid}/refresh", RefreshListingDetailsAsync);
        listings.MapPost("/{id:guid}/apply-url", ResolveListingApplyUrlAsync);
        listings.MapPost("/{id:guid}/ai-evaluate", EvaluateListingAiAsync);
        listings.MapPost("/{id:guid}/contacts/find", FindContactsAsync);

        var contacts = api.MapGroup("/contacts");
        contacts.MapGet("", ListContactsAsync);
        contacts.MapPatch("/{id:guid}", UpdateContactAsync);
        contacts.MapPost("/{id:guid}/send", SendContactAsync);

        api.MapGet("/candidate", GetCandidateAsync);
        api.MapPut("/candidate", UpdateCandidateAsync);

        var assistant = api.MapGroup("/assistant");
        assistant.MapPost("/chat", AssistantChatAsync);
        assistant.MapPost("/test", AssistantTestAsync);

        api.MapGet("/diagnostics", GetDiagnosticsAsync);

        var settings = api.MapGroup("/settings");
        settings.MapGet("", GetSettingsAsync);
        settings.MapPut("", UpdateSettingsAsync);

        var autofill = api.MapGroup("/autofill");
        autofill.MapGet("/config", GetAutofillConfigAsync);
        autofill.MapGet("/resume", GetAutofillResumeAsync);
        autofill.MapPost("/draft", DraftAutofillAnswerAsync);
        autofill.MapPost("/applied", MarkAppliedAsync);
    }

    private static async Task<IResult> GetAutofillConfigAsync(
        AutofillService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.GetConfigAsync(cancellationToken));

    private static async Task<IResult> GetAutofillResumeAsync(
        AutofillService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.GetResumeFileAsync(cancellationToken));

    private static async Task<IResult> DraftAutofillAnswerAsync(
        AutofillDraftRequest request,
        AiAssistantService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.DraftAutofillAnswerAsync(request, cancellationToken));

    private static async Task<IResult> MarkAppliedAsync(
        AutofillMarkAppliedRequest request,
        ListingService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.MarkAppliedByUrlAsync(request.Url, request.Status, cancellationToken));

    private static async Task<IResult> HealthAsync(
        ICrawlerSearchProvider provider,
        SettingsService settings,
        ILogger<Program> logger,
        CancellationToken cancellationToken)
    {
        var current = await settings.GetAsync(cancellationToken);
        var ai = new { enabled = current.AiEnabled, model = current.AiModel };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var info = await provider.PingAsync(timeout.Token);
            return Results.Ok(new { status = "ok", crawler = new { ok = true, name = info.Name, version = info.Version, error = (string?)null }, ai });
        }
        catch (Exception error) when (error is CrawlerException or OperationCanceledException)
        {
            if (error is not CrawlerException) logger.LogInformation("Crawler health check timed out");
            var message = error is OperationCanceledException ? "The crawler did not answer in time." : error.Message;
            return Results.Ok(new { status = "degraded", crawler = new { ok = false, name = "crawler", version = (string?)null, error = message }, ai });
        }
    }

    private static async Task<IResult> ListWorkspacesAsync(WorkspaceService service, CancellationToken cancellationToken) =>
        Results.Ok(await service.ListAsync(cancellationToken));

    private static async Task<IResult> CreateWorkspaceAsync(
        CreateWorkspaceRequest request,
        WorkspaceService service,
        CancellationToken cancellationToken)
    {
        var workspace = await service.CreateAsync(request, cancellationToken);
        return Results.Created($"/api/workspaces/{workspace.Id}", workspace);
    }

    private static async Task<IResult> GetWorkspaceAsync(Guid id, WorkspaceService service, CancellationToken cancellationToken) =>
        Results.Ok(await service.GetAsync(id, cancellationToken));

    private static async Task<IResult> UpdateWorkspaceAsync(
        Guid id,
        UpdateWorkspaceRequest request,
        WorkspaceService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.UpdateAsync(id, request, cancellationToken));

    private static async Task<IResult> DeleteWorkspaceAsync(
        Guid id,
        WorkspaceService service,
        CancellationToken cancellationToken)
    {
        await service.DeleteAsync(id, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> UploadCvAsync(
        Guid id,
        HttpRequest request,
        WorkspaceService service,
        CancellationToken cancellationToken)
    {
        if (!request.HasFormContentType) throw new ValidationProblemException("Send the CV as a multipart form upload.");
        var form = await request.ReadFormAsync(cancellationToken);
        var file = form.Files.FirstOrDefault();
        if (file is null || file.Length == 0) throw new ValidationProblemException("Choose a CV file to upload.");
        if (file.Length > AgentJob.Api.Features.Cv.CvTextExtractor.MaxBytes)
            throw new ValidationProblemException("The CV file can be at most 5 MB.");
        await using var stream = file.OpenReadStream();
        return Results.Ok(await service.UploadCvAsync(id, file.FileName, stream, cancellationToken));
    }

    private static async Task<IResult> RescoreAsync(Guid id, WorkspaceService service, CancellationToken cancellationToken) =>
        Results.Ok(await service.RescoreAsync(id, cancellationToken));

    private static async Task<IResult> StartScanAsync(Guid id, ScanService service, CancellationToken cancellationToken) =>
        Results.Accepted($"/api/workspaces/{id}/runs", new StartScanResponseDto(await service.StartScanAsync(id, "manual", cancellationToken)));

    private static IResult CancelScanAsync(Guid id, ScanService service)
    {
        if (!service.CancelScan(id)) throw new NotFoundException("No scan is running for this workspace.");
        return Results.NoContent();
    }

    private static IResult StopPolishAsync(Guid id, ScanService service)
    {
        if (!service.StopPolishing(id)) throw new NotFoundException("The listings are not being finished right now.");
        return Results.NoContent();
    }

    private static IResult ResumePolishAsync(Guid id, ScanService service)
    {
        service.ResumePolishing(id);
        return Results.NoContent();
    }

    private static IResult RetryScanNowAsync(Guid id, ScanService service)
    {
        if (!service.RetryNow(id)) throw new NotFoundException("The scan is not waiting for a retry.");
        return Results.NoContent();
    }

    private static IResult SkipScanBoardAsync(Guid id, ScanBoardRequest request, ScanService service)
    {
        if (string.IsNullOrWhiteSpace(request.Board)) throw new ValidationProblemException("Say which board to skip.");
        if (!service.SkipBoard(id, request.Board)) throw new NotFoundException("No scan is running for this workspace.");
        return Results.NoContent();
    }

    private static async Task<IResult> RefreshLogosAsync(Guid id, CompanyLogoService logos, CancellationToken cancellationToken) =>
        Results.Ok(new RefreshLogosResponseDto(await logos.RefreshWorkspaceAsync(id, cancellationToken)));

    private static async Task<IResult> HealDescriptionsAsync(
        Guid id,
        DescriptionHealService service,
        CancellationToken cancellationToken) =>
        Results.Ok(new RefreshLogosResponseDto(await service.HealWorkspaceAsync(id, cancellationToken: cancellationToken)));

    private static async Task<IResult> SuggestSearchTermsAsync(
        Guid id,
        SuggestSearchTermsRequest request,
        ScanService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.PreviewSearchTermsAsync(id, request, cancellationToken));

    private static async Task<IResult> SuggestSearchTermsDraftAsync(
        SuggestSearchTermsRequest request,
        ScanService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.PreviewSearchTermsAsync(null, request, cancellationToken));

    private static async Task<IResult> DraftDescriptionAsync(
        Guid id,
        DraftDescriptionRequest request,
        ScanService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.DraftDescriptionAsync(id, request, cancellationToken));

    private static async Task<IResult> DraftDescriptionDraftAsync(
        DraftDescriptionRequest request,
        ScanService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.DraftDescriptionAsync(null, request, cancellationToken));

    private static async Task<IResult> CheckWorkspaceLivenessAsync(
        Guid id,
        [FromBody] LivenessCheckRequest? request,
        LivenessService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.CheckWorkspaceAsync(id, request, cancellationToken));

    private static async Task<IResult> CheckListingLivenessAsync(
        Guid id,
        LivenessService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.CheckListingAsync(id, cancellationToken));

    private static async Task<IResult> RefreshListingDetailsAsync(
        Guid id,
        ListingService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.RefreshDetailsAsync(id, cancellationToken));

    private static async Task<IResult> ResolveListingApplyUrlAsync(
        Guid id,
        ListingService service,
        CancellationToken cancellationToken)
    {
        var url = await service.ResolveApplyUrlAsync(id, cancellationToken);
        return Results.Ok(new { url, employer = !CompanyWebsiteLogoClient.IsJobBoardHost(url) });
    }

    private static async Task<IResult> ListRunsAsync(
        Guid id,
        IDbContextFactory<AgentJobDb> dbFactory,
        [FromQuery] int? take,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.Workspaces.AnyAsync(w => w.Id == id, cancellationToken))
            throw new AgentJob.Api.Features.Common.NotFoundException("Workspace not found.");
        var limit = Math.Clamp(take is null or <= 0 ? 10 : take.Value, 1, 50);
        var runs = await db.ScanRuns.AsNoTracking()
            .Where(r => r.WorkspaceId == id)
            .OrderByDescending(r => r.StartedAt)
            .Take(limit)
            .ToListAsync(cancellationToken);
        return Results.Ok(runs.Select(DtoMapper.MapRun).ToList());
    }

    private static async Task<IResult> GetRunAsync(Guid id, IDbContextFactory<AgentJobDb> dbFactory, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var run = await db.ScanRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
            ?? throw new AgentJob.Api.Features.Common.NotFoundException("Scan run not found.");
        return Results.Ok(DtoMapper.MapRun(run));
    }

    /// <summary>The failed searches of a workspace: the newest row of each term and board decides.</summary>
    private static async Task<IResult> ListSearchQueueAsync(Guid id, IDbContextFactory<AgentJobDb> dbFactory, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.Workspaces.AnyAsync(w => w.Id == id, cancellationToken))
            throw new AgentJob.Api.Features.Common.NotFoundException("Workspace not found.");
        var rows = await db.ScanTasks.AsNoTracking()
            .Where(t => t.WorkspaceId == id)
            .OrderByDescending(t => t.UpdatedAt)
            .Take(5000)
            .ToListAsync(cancellationToken);
        var queue = AgentJob.Api.Features.Scans.ScanService.LatestFailed(rows).Select(DtoMapper.MapQueueItem).ToList();
        return Results.Ok(queue);
    }

    /// <summary>Drops a failed search from the queue. Its older rows are hidden by this newest one.</summary>
    private static async Task<IResult> SkipQueuedSearchAsync(Guid id, Guid taskId, IDbContextFactory<AgentJobDb> dbFactory, TimeProvider time, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var task = await db.ScanTasks.FirstOrDefaultAsync(t => t.Id == taskId && t.WorkspaceId == id, cancellationToken)
            ?? throw new AgentJob.Api.Features.Common.NotFoundException("Search not found.");
        task.Status = "done";
        task.LastError = "Skipped by the user.";
        task.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> ListRunTasksAsync(Guid id, IDbContextFactory<AgentJobDb> dbFactory, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var tasks = await db.ScanTasks.AsNoTracking()
            .Where(t => t.RunId == id)
            .OrderBy(t => t.Term)
            .ThenBy(t => t.Board)
            .ToListAsync(cancellationToken);
        return Results.Ok(tasks.Select(DtoMapper.MapTask).ToList());
    }

    private static async Task<IResult> ResumeRunAsync(Guid id, ScanService service, CancellationToken cancellationToken) =>
        Results.Accepted($"/api/runs/{id}", new StartScanResponseDto(await service.ResumeScanAsync(id, cancellationToken, resetTries: true)));

    private static async Task<IResult> ListListingsAsync(
        Guid id,
        ListingService service,
        [FromQuery] string? status,
        [FromQuery] string? applicationState,
        [FromQuery] int? minScore,
        [FromQuery] string? q,
        [FromQuery] string? sort,
        [FromQuery] int? take,
        [FromQuery] int? skip,
        [FromQuery] bool? starred,
        CancellationToken cancellationToken)
    {
        var query = new ListingQuery
        {
            Status = status ?? "active",
            ApplicationState = applicationState ?? "all",
            MinScore = minScore,
            Q = q,
            Sort = sort ?? "score",
            Take = take ?? 200,
            Skip = skip ?? 0,
            Starred = starred,
        };
        return Results.Ok(await service.ListAsync(id, query, cancellationToken));
    }

    private static async Task<IResult> ExportAsync(
        Guid id,
        ListingService service,
        [FromQuery] string? format,
        CancellationToken cancellationToken)
    {
        var file = await service.ExportAsync(id, format ?? "csv", cancellationToken);
        return Results.File(Encoding.UTF8.GetBytes(file.Content), file.ContentType, file.FileName);
    }

    private static async Task<IResult> GenerateAiCoverLetterAsync(
        Guid id,
        AiAssistantService assistant,
        CancellationToken cancellationToken) =>
        Results.Ok(new GenerateCoverLetterResponseDto(await assistant.GenerateCoverLetterAsync(id, cancellationToken), "AI cover letter draft generated."));

    private static async Task<IResult> EvaluateListingAiAsync(
        Guid id,
        AiAssistantService assistant,
        CancellationToken cancellationToken) =>
        Results.Ok(new AiEvaluationResponseDto(await assistant.EvaluateListingAsync(id, cancellationToken), "AI evaluation ready."));

    private static async Task<IResult> FindContactsAsync(
        Guid id,
        ContactService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.FindAsync(id, cancellationToken));

    private static async Task<IResult> ListContactsAsync(
        ContactService service,
        [FromQuery] Guid? listingId,
        [FromQuery] Guid? workspaceId,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.ListAsync(listingId, workspaceId, cancellationToken));

    private static async Task<IResult> UpdateContactAsync(
        Guid id,
        UpdateContactRequest request,
        ContactService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.UpdateAsync(id, request, cancellationToken));

    private static async Task<IResult> SendContactAsync(
        Guid id,
        ContactService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.SendAsync(id, cancellationToken));

    private static async Task<IResult> GetCandidateAsync(CandidateService service, CancellationToken cancellationToken) =>
        Results.Ok(await service.GetAsync(cancellationToken));

    private static async Task<IResult> UpdateCandidateAsync(
        UpdateCandidateProfileRequest request,
        CandidateService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.UpdateAsync(request, cancellationToken));

    private static async Task<IResult> AssistantChatAsync(
        AssistantChatRequest request,
        AiAssistantService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.ChatAsync(request, cancellationToken));

    private static async Task<IResult> AssistantTestAsync(
        AiAssistantService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.TestAsync(cancellationToken));

    private static async Task<IResult> GetDiagnosticsAsync(
        DiagnosticsService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.GetAsync(cancellationToken));

    private static async Task<IResult> GetListingAsync(Guid id, ListingService service, CancellationToken cancellationToken) =>
        Results.Ok(await service.GetAsync(id, cancellationToken));

    private static async Task<IResult> UpdateListingAsync(
        Guid id,
        UpdateListingRequest request,
        ListingService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.UpdateAsync(id, request, cancellationToken));

    private static async Task<IResult> GenerateCoverLetterAsync(
        Guid id,
        ListingService service,
        CancellationToken cancellationToken)
    {
        var listing = await service.GenerateCoverLetterAsync(id, cancellationToken);
        return Results.Ok(new GenerateCoverLetterResponseDto(listing, "Cover letter draft generated."));
    }

    private static async Task<IResult> CoverLetterPdfAsync(
        Guid id,
        ListingService service,
        CancellationToken cancellationToken)
    {
        var file = await service.CoverLetterPdfAsync(id, cancellationToken);
        return Results.File(file.Content, "application/pdf", file.FileName);
    }

    private static async Task<IResult> GetSettingsAsync(SettingsService service, CancellationToken cancellationToken) =>
        Results.Ok(await service.GetAsync(cancellationToken));

    private static async Task<IResult> UpdateSettingsAsync(
        UpdateAppSettingsRequest request,
        SettingsService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.UpdateAsync(request, cancellationToken));
}
