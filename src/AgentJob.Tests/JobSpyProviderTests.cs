using System.Collections.Concurrent;
using System.Text.Json;
using AgentJob.Api.JobSpy;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentJob.Tests;

public class JobSpyProviderTests
{
    [Fact]
    public void BuildSearchArguments_maps_all_fields()
    {
        var arguments = JobSpySearchProvider.BuildSearchArguments(new JobSpySearchRequest
        {
            SearchTerm = "C#",
            Location = "Germany",
            Sites = ["linkedin", "indeed"],
            ResultsWanted = 25,
            HoursOld = 720,
            RemoteOnly = true,
            EasyApplyOnly = true,
            JobType = "fulltime",
            IndeedCountry = "germany",
            FetchDescriptions = true,
        });

        Assert.Equal("C#", arguments["search_term"]);
        Assert.Equal("Germany", arguments["location"]);
        Assert.False(arguments.ContainsKey("distance"));
        Assert.Equal(new List<string> { "linkedin", "indeed" }, Assert.IsType<List<string>>(arguments["site_name"]));
        Assert.Equal(25, arguments["results_wanted"]);
        Assert.Equal(720, arguments["hours_old"]);
        Assert.Equal(true, arguments["is_remote"]);
        Assert.Equal(true, arguments["easy_apply"]);
        Assert.Equal("fulltime", arguments["job_type"]);
        Assert.Equal("germany", arguments["country_indeed"]);
        Assert.Equal(true, arguments["fetch_description"]);
        Assert.Equal("plain", arguments["description_format"]);
        Assert.Equal(true, arguments["enforce_annual_salary"]);
    }

    [Fact]
    public void BuildSearchArguments_maps_offset_and_proxies()
    {
        var arguments = JobSpySearchProvider.BuildSearchArguments(
            new JobSpySearchRequest
            {
                SearchTerm = "C#",
                ResultsWanted = 25,
                Offset = 50,
            },
            ["http://proxy.local:8080"]);

        Assert.Equal(50, arguments["offset"]);
        Assert.Equal(new List<string> { "http://proxy.local:8080" }, Assert.IsType<List<string>>(arguments["proxies"]));
    }

    [Fact]
    public void BuildSearchArguments_omits_optional_fields()
    {
        var arguments = JobSpySearchProvider.BuildSearchArguments(new JobSpySearchRequest
        {
            SearchTerm = ".NET",
            Location = null,
            HoursOld = null,
            JobType = null,
        });

        Assert.False(arguments.ContainsKey("location"));
        Assert.False(arguments.ContainsKey("hours_old"));
        Assert.False(arguments.ContainsKey("job_type"));
        Assert.False(arguments.ContainsKey("offset"));
        Assert.False(arguments.ContainsKey("proxies"));
    }

    [Fact]
    public async Task GetDetailsAsync_splits_requests_into_batches_of_five()
    {
        var transport = new FakeTransport();
        await using var client = new JobSpyMcpClient(
            Options.Create(new JobSpyOptions()),
            NullLogger<JobSpyMcpClient>.Instance,
            () => transport);
        var provider = new JobSpySearchProvider(client);

        var ids = Enumerable.Range(1, 12).Select(n => $"li-{n}").ToList();
        var result = await provider.GetDetailsAsync("search-1", ids);

        Assert.Equal(1, transport.InitializeCount);
        Assert.Equal([5, 5, 2], transport.Batches.Select(batch => batch.Ids.Count).ToList());
        Assert.All(transport.Batches, batch => Assert.Equal("search-1", batch.SearchId));
        Assert.Equal(12, result.Jobs.Count);
        Assert.Empty(result.NotFound);
    }

    private sealed class FakeTransport : IMcpTransport
    {
        private readonly ConcurrentQueue<string> _responses = new();
        private readonly SemaphoreSlim _signal = new(0);

        public List<BatchCall> Batches { get; } = [];
        public int InitializeCount { get; private set; }
        public bool IsRunning { get; private set; }
        public string StderrTail => "";

        public Task StartAsync(CancellationToken cancellationToken)
        {
            IsRunning = true;
            return Task.CompletedTask;
        }

        public Task WriteLineAsync(string line, CancellationToken cancellationToken)
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (!root.TryGetProperty("id", out var id)) return Task.CompletedTask;
            var idValue = id.GetInt64();
            var method = root.GetProperty("method").GetString();
            if (method == "initialize")
            {
                InitializeCount++;
                Respond(idValue, new
                {
                    protocolVersion = "2024-11-05",
                    capabilities = new { },
                    serverInfo = new { name = "jobspy", version = "1.5.0" },
                });
            }
            else if (method == "tools/call")
            {
                var parameters = root.GetProperty("params");
                var arguments = parameters.GetProperty("arguments");
                var searchId = arguments.GetProperty("search_id").GetString()!;
                var ids = JsonSerializer.Deserialize<List<string>>(arguments.GetProperty("job_ids").GetRawText())!;
                Batches.Add(new BatchCall(searchId, ids));
                var payload = JsonSerializer.Serialize(new
                {
                    jobs = ids.Select(jobId => new { id = jobId, description = "Description of " + jobId }),
                });
                Respond(idValue, new
                {
                    isError = false,
                    content = new[] { new { type = "text", text = payload } },
                });
            }
            return Task.CompletedTask;
        }

        private void Respond(long id, object result)
        {
            _responses.Enqueue(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }));
            _signal.Release();
        }

        public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            await _signal.WaitAsync(cancellationToken);
            return _responses.TryDequeue(out var line) ? line : null;
        }

        public ValueTask DisposeAsync()
        {
            IsRunning = false;
            _signal.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed record BatchCall(string SearchId, List<string> Ids);
}
