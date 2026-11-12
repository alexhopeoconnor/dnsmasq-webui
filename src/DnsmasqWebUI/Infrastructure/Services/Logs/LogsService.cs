using System.Text;
using DnsmasqWebUI.Infrastructure.Services.Common.Process.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Logs.Abstractions;
using DnsmasqWebUI.Models.Config;
using DnsmasqWebUI.Infrastructure.Realtime.Hubs;
using DnsmasqWebUI.Models.Logs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DnsmasqWebUI.Infrastructure.Services.Logs;

/// <summary>
/// Runs LogsCommand, diffs against cache, chunks by lines, and pushes via SignalR.
/// </summary>
public sealed class LogsService : ILogsService
{
    /// <summary>Max chars from command output before truncation.</summary>
    private const int MaxCommandOutputChars = 512 * 1024;

    /// <summary>Max bytes per SignalR message (under 32KB default).</summary>
    private const int MaxMessageContentBytes = 28 * 1024;

    private readonly IHubContext<LogsHub> _hubContext;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<DnsmasqOptions> _options;
    private readonly IAppLogsBuffer _appLogsBuffer;
    private readonly ILocalLogsFeed _localLogsFeed;
    private readonly ILogger<LogsService> _logger;
    private readonly SemaphoreSlim _dnsmasqGate = new(1, 1);
    private readonly SemaphoreSlim _appLogsGate = new(1, 1);
    private string _lastDnsmasqOutput = "";

    public LogsService(
        IHubContext<LogsHub> hubContext,
        IServiceScopeFactory scopeFactory,
        IOptions<DnsmasqOptions> options,
        IAppLogsBuffer appLogsBuffer,
        ILocalLogsFeed localLogsFeed,
        ILogger<LogsService> logger)
    {
        _hubContext = hubContext;
        _scopeFactory = scopeFactory;
        _options = options;
        _appLogsBuffer = appLogsBuffer;
        _localLogsFeed = localLogsFeed;
        _logger = logger;
    }

    public async Task RunAndPushDnsmasqLogsAsync(CancellationToken ct = default)
    {
        var cmd = _options.Value.LogsCommand?.Trim();
        if (string.IsNullOrEmpty(cmd))
            return;

        // Keep command results and their publication in order across independent circuits.
        // Otherwise a slower earlier poll can overwrite a newer snapshot or interleave chunks.
        await _dnsmasqGate.WaitAsync(ct);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var processRunner = scope.ServiceProvider.GetRequiredService<IProcessRunner>();
            var result = await processRunner.RunAsync(cmd, _options.Value.LogsTimeout, MaxCommandOutputChars, ct);

            ct.ThrowIfCancellationRequested();
            if (result.TimedOut || result.Cancelled || !result.CleanupCompleted ||
                result.ExitCode != 0 || result.ExceptionMessage is not null)
            {
                _lastDnsmasqOutput = "";
                var err = "(Logs command failed";
                if (result.TimedOut) err += ": timed out";
                else if (result.Cancelled) err += ": cancelled";
                else if (!result.CleanupCompleted) err += ": process cleanup incomplete";
                else err += ": " + (result.ExceptionMessage ?? $"exit code {result.ExitCode}");
                err += ")\n";
                if (!string.IsNullOrWhiteSpace(result.Stderr))
                    err += result.Stderr + "\n";
                await PushChunkedAsync("DnsmasqLogsUpdate", "replace", err, ct);
                return;
            }

            var raw = result.Stdout;

            var (mode, content) = ComputeDelta(_lastDnsmasqOutput, raw);
            _lastDnsmasqOutput = raw;

            // A local subscriber can join after the previous poll or ask to resynchronize
            // after falling behind. It must receive a complete snapshot, never a delta
            // whose prefix only an older subscriber has seen.
            await PushChunkedAsync("DnsmasqLogsUpdate", mode, content, ct, raw);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _lastDnsmasqOutput = "";
            _logger.LogWarning(ex, "Failed to run or push dnsmasq logs");
            await PushChunkedAsync("DnsmasqLogsUpdate", "replace", $"(Error: {ex.Message})\n", ct);
        }
        finally
        {
            _dnsmasqGate.Release();
        }
    }

    public async Task PushAppLogsSnapshotAsync(CancellationToken ct = default)
    {
        await _appLogsGate.WaitAsync(ct);
        try
        {
            await PushChunkedAsync("AppLogsUpdate", "replace", GetAppLogsSnapshot(), ct);
        }
        finally
        {
            _appLogsGate.Release();
        }
    }

    public async Task PushAppLogsPendingAsync(CancellationToken ct = default)
    {
        await _appLogsGate.WaitAsync(ct);
        try
        {
            var lines = _appLogsBuffer.DrainPending();
            if (lines.Count == 0)
                return;

            var content = string.Join("\n", lines);
            if (!content.EndsWith('\n'))
                content += "\n";

            await PushChunkedAsync("AppLogsUpdate", "append", content, ct, GetAppLogsSnapshot());
        }
        finally
        {
            _appLogsGate.Release();
        }
    }

    private string GetAppLogsSnapshot()
    {
        var content = string.Join("\n", _appLogsBuffer.GetRecent(maxLines: 1000));
        return content.Length > 0 && !content.EndsWith('\n') ? content + "\n" : content;
    }

    private static (string mode, string content) ComputeDelta(string oldOutput, string newOutput)
    {
        if (string.IsNullOrEmpty(oldOutput))
            return ("replace", newOutput);

        var oldLines = oldOutput.Split('\n');
        var newLines = newOutput.Split('\n');

        // Find longest suffix of old that matches prefix of new (tail-style overlap)
        var maxOverlap = Math.Min(oldLines.Length, newLines.Length);
        var overlap = 0;
        for (var k = 1; k <= maxOverlap; k++)
        {
            var match = true;
            for (var i = 0; i < k && match; i++)
            {
                if (oldLines[oldLines.Length - k + i] != newLines[i])
                    match = false;
            }
            if (match)
                overlap = k;
        }

        if (overlap == 0 || overlap >= newLines.Length)
            return ("replace", newOutput);

        var newOnly = newLines[overlap..];
        var content = string.Join("\n", newOnly);
        if (!string.IsNullOrEmpty(content) && !content.EndsWith('\n'))
            content += "\n";

        return ("append", content);
    }

    private async Task PushChunkedAsync(
        string method, string mode, string content, CancellationToken ct, string? localSnapshot = null)
    {
        var stream = method == "DnsmasqLogsUpdate"
            ? LocalLogsStream.Dnsmasq
            : LocalLogsStream.Application;
        // Local feeds carry one complete, bounded snapshot per update, so joining midway
        // through an external hub's chunk sequence cannot leave a partial local log view.
        await _localLogsFeed.PublishAsync(stream, new LogsUpdatePayload("replace", localSnapshot ?? content), ct);

        var chunks = ChunkByLines(content, MaxMessageContentBytes);
        if (chunks.Count == 0 && mode == "replace")
            chunks.Add("");
        for (var i = 0; i < chunks.Count; i++)
        {
            var payload = new LogsUpdatePayload(i == 0 ? mode : "append", chunks[i]);
            await _hubContext.Clients.All.SendAsync(method, payload, ct);
        }
    }

    private static List<string> ChunkByLines(string content, int maxBytesPerChunk)
    {
        if (string.IsNullOrEmpty(content))
            return [];

        var lines = content.Split('\n');
        var chunks = new List<string>();
        var current = new StringBuilder();
        var enc = Encoding.UTF8;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var lineWithNewline = i < lines.Length - 1 ? line + "\n" : (line.Length > 0 ? line + "\n" : line);
            var lineBytes = enc.GetByteCount(lineWithNewline);

            if (lineBytes > maxBytesPerChunk)
            {
                if (current.Length > 0)
                {
                    chunks.Add(current.ToString());
                    current.Clear();
                }
                var trunc = line.Length;
                while (trunc > 0 && enc.GetByteCount(line[..trunc] + "... (line truncated)\n") > maxBytesPerChunk)
                    trunc--;
                chunks.Add((trunc > 0 ? line[..trunc] : line) + "... (line truncated)\n");
                continue;
            }

            if (current.Length > 0 && enc.GetByteCount(current.ToString()) + lineBytes > maxBytesPerChunk)
            {
                chunks.Add(current.ToString());
                current.Clear();
            }

            if (i < lines.Length - 1)
                current.Append(line).Append('\n');
            else if (line.Length > 0)
                current.Append(line).Append('\n');
        }

        if (current.Length > 0)
            chunks.Add(current.ToString());

        return chunks;
    }
}
