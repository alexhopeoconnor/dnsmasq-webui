using System.Diagnostics;
using System.Threading.Channels;
using DnsmasqWebUI.Infrastructure.Services.Common.Process.Abstractions;
using DnsmasqWebUI.Models.Contracts;
using Microsoft.Extensions.Logging;

namespace DnsmasqWebUI.Infrastructure.Services.Common.Process;

/// <summary>Runs shell commands via /bin/sh with async output capture and timeout. Supports run-to-completion and start-then-stream.</summary>
public sealed class ProcessRunner : IProcessRunner
{
    private const int MaxCommandPrefixLength = 80;
    private static readonly TimeSpan ProcessGroupEstablishTimeout = TimeSpan.FromSeconds(1);

    private readonly ILogger<ProcessRunner> _logger;

    public ProcessRunner(ILogger<ProcessRunner> logger) => _logger = logger;

    public Task<ProcessRunResult> RunAsync(string? command, TimeSpan timeout, CancellationToken ct = default) =>
        RunAsync(command, timeout, null, ct);

    public async Task<ProcessRunResult> RunAsync(string? command, TimeSpan timeout, int? maxOutputChars, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command))
            return new ProcessRunResult(null, "", "", false);

        var trimmed = command!.Trim();
        var prefix = trimmed.Length <= MaxCommandPrefixLength ? trimmed : trimmed[..MaxCommandPrefixLength] + "...";
        _logger.LogDebug("Running command (length={Length}, timeout={Timeout}s): {CommandPrefix}", trimmed.Length, timeout.TotalSeconds, prefix);

        try
        {
            await using var handle = await StartAsync(trimmed, maxOutputChars, ct);
            return await handle.WaitForExitAsync(timeout, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new ProcessRunResult(
                null,
                "",
                "Command was cancelled before it started.",
                TimedOut: false,
                Cancelled: true,
                CleanupCompleted: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to run command");
            // Failed setup has only best-effort cleanup; do not advertise a safe retry boundary.
            return new ProcessRunResult(null, "", "", false, ex.Message, CleanupCompleted: false);
        }
    }

    public async Task<IProcessHandle> StartAsync(string command, int? maxOutputChars = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(command))
            throw new ArgumentException("Command must be non-null and non-empty.", nameof(command));

        var trimmed = command.Trim();
        var prefix = trimmed.Length <= MaxCommandPrefixLength ? trimmed : trimmed[..MaxCommandPrefixLength] + "...";
        _logger.LogDebug("Starting command (length={Length}): {CommandPrefix}", trimmed.Length, prefix);

        // `setsid` makes the shell the leader of a fresh process group.  That lets cleanup
        // address the shell and every ordinary descendant together.  A shell can otherwise
        // exit while a background child continues to change DNS state after a timeout.
        var setsidPath = File.Exists("/usr/bin/setsid")
            ? "/usr/bin/setsid"
            : File.Exists("/bin/setsid")
                ? "/bin/setsid"
                : throw new PlatformNotSupportedException(
                    "The Linux 'setsid' executable is required to supervise DNS commands.");

        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = setsidPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("/bin/sh");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(trimmed);

        var process = new System.Diagnostics.Process { StartInfo = startInfo };

        var channel = Channel.CreateUnbounded<ProcessOutputLine>(new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });
        process.Start();
        try
        {
            // Once launched, finish the bounded group handshake even if the caller cancels.
            // WaitForExitAsync then performs the verified cleanup path for that cancellation.
            if (!await WaitForDedicatedProcessGroupAsync(process, CancellationToken.None))
                throw new InvalidOperationException(
                    "Unable to establish a dedicated process group for the DNS command.");

            var handle = new ProcessHandle(process, process.Id, channel, maxOutputChars, _logger);
            try
            {
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            catch
            {
                await handle.DisposeAsync();
                throw;
            }

            return handle;
        }
        catch
        {
            // Cancellation can arrive while setsid is still establishing the group. Never let
            // that leave a just-started shell behind without a handle to supervise it.
            try
            {
                if (LinuxProcessGroup.Exists(process.Id))
                    LinuxProcessGroup.TryKill(process.Id);
                else
                    process.Kill(entireProcessTree: true);
            }
            catch { /* best effort during failed start */ }
            process.Dispose();
            throw;
        }
    }

    private static async Task<bool> WaitForDedicatedProcessGroupAsync(
        System.Diagnostics.Process process,
        CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + ProcessGroupEstablishTimeout;
        while (true)
        {
            if (LinuxProcessGroup.IsGroupLeader(process.Id))
                return true;

            // `setsid` may have completed a very short command before the parent has had a
            // chance to observe getpgid(). If no group remains, there is nothing left to
            // supervise; if one remains, its PGID is still the original setsid PID and can be
            // safely addressed by the handle.
            if (process.HasExited)
                return true;

            if (DateTime.UtcNow >= deadline)
                return false;

            await Task.Delay(TimeSpan.FromMilliseconds(10), ct);
        }
    }
}
