using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentJob.Api.JobSpy;

public class JobSpyException(string message) : Exception(message);

/// <summary>The MCP server could not start or stopped answering.</summary>
public sealed class JobSpyMcpException(string message) : JobSpyException(message);

/// <summary>The MCP tool ran and reported an error (for example every job board failed).</summary>
public sealed class JobSpyToolException(string message) : JobSpyException(message);

/// <summary>
/// Persistent MCP client for the JobSpy server. One process is kept for the
/// lifetime of the app; tool calls are serialized so a search id stays valid
/// between search_jobs and get_job_details.
/// </summary>
public sealed class JobSpyMcpClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly JobSpyOptions _options;
    private readonly ILogger<JobSpyMcpClient> _logger;
    private readonly Func<IMcpTransport> _transportFactory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private IMcpTransport? _transport;
    private CancellationTokenSource? _readerCts;
    private Task? _reader;
    private long _nextId;
    private McpServerInfo? _serverInfo;

    public JobSpyMcpClient(
        IOptions<JobSpyOptions> options,
        ILogger<JobSpyMcpClient> logger,
        Func<IMcpTransport>? transportFactory = null)
    {
        _options = options.Value;
        _logger = logger;
        _transportFactory = transportFactory ??
            (() => new McpStdioTransport(options, NullLogger<McpStdioTransport>.Instance));
    }

    public async Task<McpServerInfo> PingAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await EnsureStartedAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> CallToolTextAsync(
        string toolName,
        object arguments,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await EnsureStartedAsync(cancellationToken);
            var parameters = new Dictionary<string, object?> { ["name"] = toolName, ["arguments"] = arguments };
            var result = await RequestAsync("tools/call", parameters, _options.CallTimeoutSeconds, cancellationToken);
            if (!result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            {
                if (result.TryGetProperty("structuredContent", out var structured) &&
                    structured.ValueKind == JsonValueKind.Object)
                    return structured.GetRawText();
                throw new JobSpyToolException($"JobSpy returned no result for {toolName}.");
            }

            var text = string.Join("\n", content.EnumerateArray()
                .Where(item => item.TryGetProperty("type", out var type) && type.GetString() == "text")
                .Select(item => item.TryGetProperty("text", out var value) ? value.GetString() : null)
                .Where(value => !string.IsNullOrEmpty(value)));

            var isError = result.TryGetProperty("isError", out var errorFlag) && errorFlag.ValueKind == JsonValueKind.True;
            if (isError)
                throw new JobSpyToolException(string.IsNullOrWhiteSpace(text) ? $"JobSpy tool {toolName} failed." : text);
            if (string.IsNullOrWhiteSpace(text))
                throw new JobSpyToolException($"JobSpy returned an empty result for {toolName}.");
            return text;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<McpServerInfo> EnsureStartedAsync(CancellationToken cancellationToken)
    {
        if (_transport is { IsRunning: true } && _serverInfo is not null) return _serverInfo;
        await StopTransportAsync();
        var transport = _transportFactory();
        await transport.StartAsync(cancellationToken);
        _transport = transport;
        _readerCts = new CancellationTokenSource();
        _reader = Task.Run(() => ReadLoopAsync(transport, _readerCts.Token));

        try
        {
            var parameters = new Dictionary<string, object?>
            {
                ["protocolVersion"] = "2024-11-05",
                ["capabilities"] = new Dictionary<string, object?>(),
                ["clientInfo"] = new Dictionary<string, object?> { ["name"] = "autojob-dotnet", ["version"] = "1.0.0" },
            };
            var result = await RequestAsync("initialize", parameters, _options.HandshakeTimeoutSeconds, cancellationToken);
            var info = result.TryGetProperty("serverInfo", out var serverInfo) ? serverInfo : default;
            var name = info.ValueKind == JsonValueKind.Object && info.TryGetProperty("name", out var n) ? n.GetString() ?? "jobspy" : "jobspy";
            var version = info.ValueKind == JsonValueKind.Object && info.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
            _serverInfo = new McpServerInfo(name, version);
            await WriteAsync(new Dictionary<string, object?>
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/initialized",
            }, cancellationToken);
            return _serverInfo;
        }
        catch
        {
            await StopTransportAsync();
            throw;
        }
    }

    private async Task<JsonElement> RequestAsync(
        string method,
        object parameters,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));
        try
        {
            await WriteAsync(new Dictionary<string, object?>
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = parameters,
            }, cancellationToken);
            var response = await completion.Task.WaitAsync(timeout.Token);
            if (response.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                var message = error.TryGetProperty("message", out var m) ? m.GetString() : null;
                throw new JobSpyMcpException($"JobSpy MCP error: {message ?? error.GetRawText()}");
            }
            if (!response.TryGetProperty("result", out var result))
                throw new JobSpyMcpException("JobSpy MCP response had no result.");
            return result.Clone();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await StopTransportAsync();
            throw new JobSpyMcpException($"The JobSpy MCP server did not answer within {timeoutSeconds} seconds.");
        }
        catch (OperationCanceledException)
        {
            await StopTransportAsync();
            throw;
        }
        catch (JobSpyException)
        {
            throw;
        }
        catch (Exception error)
        {
            await StopTransportAsync();
            throw new JobSpyMcpException($"The JobSpy MCP connection failed: {error.Message}");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task WriteAsync(object message, CancellationToken cancellationToken)
    {
        var transport = _transport ?? throw new JobSpyMcpException("The JobSpy MCP server is not running.");
        var line = JsonSerializer.Serialize(message, JsonOptions);
        try
        {
            await transport.WriteLineAsync(line, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new JobSpyMcpException($"Could not write to the JobSpy MCP server: {error.Message}");
        }
    }

    private async Task ReadLoopAsync(IMcpTransport transport, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await transport.ReadLineAsync(cancellationToken);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(line);
                }
                catch
                {
                    _logger.LogDebug("jobspy ignored non-JSON output: {Line}", line.Length > 200 ? line[..200] : line);
                    continue;
                }
                using (document)
                {
                    var root = document.RootElement;
                    if (root.ValueKind == JsonValueKind.Object &&
                        root.TryGetProperty("id", out var idElement) &&
                        idElement.ValueKind == JsonValueKind.Number &&
                        idElement.TryGetInt64(out var id) &&
                        _pending.TryRemove(id, out var completion))
                    {
                        completion.TrySetResult(root.Clone());
                    }
                }
            }
            FailPending(new JobSpyMcpException(
                $"The JobSpy MCP server closed unexpectedly.{DescribeStderr(transport)}"));
        }
        catch (OperationCanceledException)
        {
            // Shutdown or a replaced transport.
        }
        catch (Exception error)
        {
            FailPending(new JobSpyMcpException(
                $"The JobSpy MCP connection failed: {error.Message}{DescribeStderr(transport)}"));
        }
    }

    private static string DescribeStderr(IMcpTransport transport)
    {
        var tail = transport.StderrTail;
        if (string.IsNullOrWhiteSpace(tail)) return "";
        var lastLines = string.Join(' ', tail.Split('\n').TakeLast(3)).Trim();
        return lastLines.Length == 0 ? "" : $" Server output: {lastLines[..Math.Min(lastLines.Length, 500)]}";
    }

    private void FailPending(Exception error)
    {
        foreach (var key in _pending.Keys.ToArray())
            if (_pending.TryRemove(key, out var completion))
                completion.TrySetException(error);
    }

    private async Task StopTransportAsync()
    {
        var transport = _transport;
        _transport = null;
        _serverInfo = null;
        if (_readerCts is not null)
        {
            try
            {
                await _readerCts.CancelAsync();
            }
            catch
            {
                // Already disposed.
            }
            _readerCts.Dispose();
            _readerCts = null;
        }
        if (_reader is not null)
        {
            try
            {
                await _reader.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // The reader ends when the process is killed below.
            }
            _reader = null;
        }
        if (transport is not null) await transport.DisposeAsync();
        FailPending(new JobSpyMcpException("The JobSpy MCP connection was reset."));
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await StopTransportAsync();
        }
        finally
        {
            _gate.Release();
        }
    }
}
