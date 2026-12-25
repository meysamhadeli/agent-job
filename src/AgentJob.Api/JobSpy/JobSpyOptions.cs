namespace AgentJob.Api.JobSpy;

public sealed class JobSpyOptions
{
    public const string SectionName = "JobSpy";

    /// <summary>Executable that starts the JobSpy MCP server over stdio.</summary>
    public string Command { get; set; } = "uvx";

    public List<string> Arguments { get; set; } = ["mcp-jobspy@1.5.0"];

    public Dictionary<string, string> Environment { get; set; } = [];

    /// <summary>Proxy URLs passed to JobSpy searches (LinkedIn and Glassdoor often block direct requests).</summary>
    public List<string> Proxies { get; set; } = [];

    public int CallTimeoutSeconds { get; set; } = 240;

    public int HandshakeTimeoutSeconds { get; set; } = 90;

    /// <summary>Minimum milliseconds between search_jobs calls to reduce board rate limiting.</summary>
    public int SearchDelayMilliseconds { get; set; } = 1500;

    /// <summary>Extra minimum milliseconds between search_jobs calls that include LinkedIn (guest searches rate-limit hard).</summary>
    public int LinkedInSearchDelayMilliseconds { get; set; } = 2500;

    /// <summary>Minimum milliseconds between get_job_details calls.</summary>
    public int DetailDelayMilliseconds { get; set; } = 250;

    /// <summary>Minimum milliseconds between LinkedIn job page reads (logos and descriptions).</summary>
    public int LinkedInPageDelayMilliseconds { get; set; } = 1000;

    /// <summary>Seconds one scan may spend reading LinkedIn job pages. 0 disables the limit.</summary>
    public int LinkedInPageBudgetSeconds { get; set; } = 90;

    /// <summary>How many LinkedIn company pages one scan may read to find missing company logos.</summary>
    public int LinkedInLogoRequestsPerRun { get; set; } = 60;

    /// <summary>Seconds one scan may spend on LinkedIn company logo lookups. 0 disables the limit.</summary>
    public int LinkedInLogoBudgetSeconds { get; set; } = 45;

    /// <summary>Minutes to skip a board after a rate limit (HTTP 429 or blocked) survives the retries.</summary>
    public int RateLimitCooldownMinutes { get; set; } = 15;

    /// <summary>How many times a board that reported HTTP 429 is retried after a pause before it is skipped.</summary>
    public int RateLimitRetryCount { get; set; } = 2;

    /// <summary>
    /// Seconds to pause before the first retry after a rate limit; the pause grows by this much on
    /// each retry. LinkedIn's guest API needs a longer pause than a few seconds to let go.
    /// </summary>
    public int RateLimitRetryDelaySeconds { get; set; } = 15;

    /// <summary>Minutes the searching phase may run before the scan scores what it found and stops paging. 0 disables the budget.</summary>
    public int SearchBudgetMinutes { get; set; } = 3;

    public string? WorkingDirectory { get; set; }
}
