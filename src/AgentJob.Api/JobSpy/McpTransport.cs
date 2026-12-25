using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Options;

namespace AgentJob.Api.JobSpy;

public interface IMcpTransport : IAsyncDisposable
{
    bool IsRunning { get; }
    string StderrTail { get; }
    Task StartAsync(CancellationToken cancellationToken);
    Task WriteLineAsync(string line, CancellationToken cancellationToken);
    Task<string?> ReadLineAsync(CancellationToken cancellationToken);
}

/// <summary>Spawns the JobSpy MCP server and talks newline-delimited JSON-RPC over stdio.</summary>
public sealed class McpStdioTransport : IMcpTransport
{
    private readonly IOptions<JobSpyOptions> _options;
    private readonly ILogger<McpStdioTransport> _logger;
    private readonly Queue<string> _stderr = new();
    private readonly object _stderrGate = new();
    private Process? _process;

    public McpStdioTransport(IOptions<JobSpyOptions> options, ILogger<McpStdioTransport> logger)
    {
        _options = options;
        _logger = logger;
    }

    public bool IsRunning => _process is { HasExited: false };

    public string StderrTail
    {
        get
        {
            lock (_stderrGate) return string.Join('\n', _stderr);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var options = _options.Value;
        var startInfo = new ProcessStartInfo
        {
            FileName = options.Command,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        if (!string.IsNullOrWhiteSpace(options.WorkingDirectory)) startInfo.WorkingDirectory = options.WorkingDirectory;
        foreach (var argument in options.Arguments) startInfo.ArgumentList.Add(argument);
        foreach (var pair in options.Environment) startInfo.Environment[pair.Key] = pair.Value;

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is null) return;
            lock (_stderrGate)
            {
                _stderr.Enqueue(args.Data);
                while (_stderr.Count > 40) _stderr.Dequeue();
            }
            _logger.LogDebug("jobspy stderr: {Line}", args.Data);
        };
        try
        {
            if (!process.Start()) throw new JobSpyMcpException($"Could not start the JobSpy MCP command: {options.Command}.");
        }
        catch (JobSpyMcpException)
        {
            throw;
        }
        catch (Exception error)
        {
            throw new JobSpyMcpException(
                $"Could not start the JobSpy MCP server ({options.Command} {string.Join(' ', options.Arguments)}). " +
                $"Install uv (https://docs.astral.sh/uv/) or set JobSpy:Command in appsettings.json. {error.Message}");
        }
        process.BeginErrorReadLine();
        _process = process;
        return Task.CompletedTask;
    }

    public async Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        var process = _process ?? throw new JobSpyMcpException("The JobSpy MCP server is not running.");
        await process.StandardInput.WriteLineAsync(line.AsMemory(), cancellationToken);
        await process.StandardInput.FlushAsync(cancellationToken);
    }

    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        var process = _process ?? throw new JobSpyMcpException("The JobSpy MCP server is not running.");
        return await process.StandardOutput.ReadLineAsync(cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        var process = _process;
        _process = null;
        if (process is null) return ValueTask.CompletedTask;
        try
        {
            if (!process.HasExited)
            {
                process.StandardInput.Close();
                if (!process.WaitForExit(1500)) process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // The server is already gone; nothing else to release.
        }
        finally
        {
            process.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}
