using Microsoft.Extensions.Options;

namespace AgentJob.Api.JobSpy;

public interface IJobSpySearchProvider
{
    Task<McpServerInfo> PingAsync(CancellationToken cancellationToken = default);
    Task<JobSpySearchResponse> SearchAsync(JobSpySearchRequest request, CancellationToken cancellationToken = default);
    Task<JobSpyDetailsResponse> GetDetailsAsync(
        string searchId,
        IReadOnlyList<string> jobIds,
        CancellationToken cancellationToken = default);
}

/// <summary>Job board search through the JobSpy MCP server's search_jobs and get_job_details tools.</summary>
public sealed class JobSpySearchProvider(JobSpyMcpClient client, IOptions<JobSpyOptions>? options = null) : IJobSpySearchProvider
{
    /// <summary>The MCP search_jobs tool returns at most 25 previews per board per call.</summary>
    public const int MaxPageSize = 25;

    /// <summary>JobSpy's get_job_details tool accepts at most five job IDs per call.</summary>
    public const int MaxDetailBatchSize = 5;

    private long _lastToolCallTimestamp;

    /// <summary>
    /// Extra spacing added to LinkedIn searches after it answers HTTP 429. The visitor search
    /// endpoint allows only a handful of requests per window, so after a rate limit the gap
    /// between LinkedIn calls grows instead of stepping straight into another 429.
    /// </summary>
    private int _linkedInPenaltyMilliseconds;

    public Task<McpServerInfo> PingAsync(CancellationToken cancellationToken = default) =>
        client.PingAsync(cancellationToken);

    public async Task<JobSpySearchResponse> SearchAsync(
        JobSpySearchRequest request,
        CancellationToken cancellationToken = default)
    {
        var arguments = BuildSearchArguments(request, options?.Value.Proxies);
        var linkedIn = request.Sites.Any(site => string.Equals(site, "linkedin", StringComparison.OrdinalIgnoreCase));
        var delay = options?.Value.SearchDelayMilliseconds ?? 0;
        // LinkedIn's guest search starts answering HTTP 429 after a dozen page reads, so calls
        // that include it are spaced further apart even when another board is also requested.
        // Once it has rate limited us the gap grows further for a while.
        if (linkedIn) delay = Math.Max(delay, options?.Value.LinkedInSearchDelayMilliseconds ?? 0) + Volatile.Read(ref _linkedInPenaltyMilliseconds);
        await ThrottleAsync(delay, cancellationToken);
        try
        {
            var text = await client.CallToolTextAsync("search_jobs", arguments, cancellationToken);
            var response = JobSpyParser.ParseSearch(text);
            if (linkedIn)
            {
                if (response.Errors.Values.Any(IsRateLimit)) SlowDownLinkedIn();
                else RelaxLinkedIn();
            }
            return response;
        }
        catch (Exception error) when (linkedIn && IsRateLimit(error.Message))
        {
            SlowDownLinkedIn();
            throw;
        }
    }

    private static bool IsRateLimit(string? message) =>
        !string.IsNullOrWhiteSpace(message) &&
        (message.Contains("429", StringComparison.Ordinal) || message.Contains("rate limit", StringComparison.OrdinalIgnoreCase));

    private void SlowDownLinkedIn()
    {
        var current = Volatile.Read(ref _linkedInPenaltyMilliseconds);
        var next = current <= 0 ? 3000 : current * 2;
        Volatile.Write(ref _linkedInPenaltyMilliseconds, Math.Min(15000, next));
    }

    private void RelaxLinkedIn()
    {
        var current = Volatile.Read(ref _linkedInPenaltyMilliseconds);
        if (current > 0) Volatile.Write(ref _linkedInPenaltyMilliseconds, current * 3 / 4);
    }

    public async Task<JobSpyDetailsResponse> GetDetailsAsync(
        string searchId,
        IReadOnlyList<string> jobIds,
        CancellationToken cancellationToken = default)
    {
        var jobs = new List<JobSpyJob>();
        var notFound = new List<string>();
        foreach (var batch in jobIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).Chunk(MaxDetailBatchSize))
        {
            var arguments = new Dictionary<string, object?>
            {
                ["search_id"] = searchId,
                ["job_ids"] = batch,
            };
            await ThrottleAsync(options?.Value.DetailDelayMilliseconds ?? 0, cancellationToken);
            var text = await client.CallToolTextAsync("get_job_details", arguments, cancellationToken);
            var parsed = JobSpyParser.ParseDetails(text);
            jobs.AddRange(parsed.Jobs);
            notFound.AddRange(parsed.NotFound);
        }
        return new JobSpyDetailsResponse(jobs, notFound);
    }

    /// <summary>Spaces tool calls so boards are not hit with rapid back-to-back requests.</summary>
    private async Task ThrottleAsync(int delayMilliseconds, CancellationToken cancellationToken)
    {
        if (delayMilliseconds <= 0) return;
        var last = Interlocked.Read(ref _lastToolCallTimestamp);
        var now = Environment.TickCount64;
        if (last > 0)
        {
            var wait = delayMilliseconds - (now - last);
            if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait), cancellationToken);
        }
        Interlocked.Exchange(ref _lastToolCallTimestamp, Environment.TickCount64);
    }

    /// <summary>Maps our search options to the JobSpy search_jobs tool schema.</summary>
    public static Dictionary<string, object?> BuildSearchArguments(
        JobSpySearchRequest request,
        IReadOnlyList<string>? proxies = null)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["search_term"] = request.SearchTerm,
            ["site_name"] = request.Sites,
            ["results_wanted"] = request.ResultsWanted,
            ["is_remote"] = request.RemoteOnly,
            ["easy_apply"] = request.EasyApplyOnly,
            ["country_indeed"] = request.IndeedCountry,
            ["fetch_description"] = request.FetchDescriptions,
            ["description_format"] = "plain",
            ["enforce_annual_salary"] = true,
        };
        if (request.Offset > 0) arguments["offset"] = request.Offset;
        if (!string.IsNullOrWhiteSpace(request.Location)) arguments["location"] = request.Location;
        if (request.HoursOld is > 0) arguments["hours_old"] = request.HoursOld.Value;
        if (!string.IsNullOrWhiteSpace(request.JobType)) arguments["job_type"] = request.JobType;
        if (proxies is { Count: > 0 }) arguments["proxies"] = proxies.ToList();
        return arguments;
    }
}
