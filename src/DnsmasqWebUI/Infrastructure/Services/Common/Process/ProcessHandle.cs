using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using DnsmasqWebUI.Infrastructure.Services.Common.Process.Abstractions;
using DnsmasqWebUI.Models.Contracts;
using Microsoft.Extensions.Logging;

namespace DnsmasqWebUI.Infrastructure.Services.Common.Process;

/// <summary>Handle to a started process; buffers output and exposes streaming and wait-for-exit.</summary>
internal sealed class ProcessHandle : IProcessHandle
{
    private const string TruncMsg = "\n\n(output truncated)\n";
    private static readonly TimeSpan StreamCloseWaitTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan GracefulTerminationTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ForcedTerminationTimeout = TimeSpan.FromSeconds(3);

    private readonly System.Diagnostics.Process _process;
    private readonly int _processGroupId;
    private readonly Channel<ProcessOutputLine> _channel;
    private readonly StringBuilder _stdout = new();
    private readonly StringBuilder _stderr = new();
    private readonly int? _maxOutputChars;
    private readonly ILogger? _logger;
    private bool _channelCompleted;
    private readonly object _gate = new();
    private readonly TaskCompletionSource _stdoutClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stderrClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _processExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<bool>? _terminationTask;

    public ProcessHandle(System.Diagnostics.Process process, int processGroupId, Channel<ProcessOutputLine> channel, int? maxOutputChars, ILogger? logger)
    {
        _process = process;
        _processGroupId = processGroupId;
        _channel = channel;
        _maxOutputChars = maxOutputChars;
        _logger = logger;

        // Process.WaitForExitAsync can wait behind redirected-pipe completion on some Linux
        // paths. A background descendant deliberately keeps those pipes open, so use the
        // leader's Exited signal as the command-completion boundary and drain pipes separately.
        process.Exited += (_, _) => _processExited.TrySetResult();
        process.EnableRaisingEvents = true;
        if (process.HasExited)
            _processExited.TrySetResult();
        // Do not complete the channel in Exited: OutputDataReceived/ErrorDataReceived can fire after Exited
        // (see dotnet/runtime#18789). Complete only when both streams have closed (e.Data == null).

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                AppendCapped(_stdout, e.Data + "\n", _maxOutputChars);
                _channel.Writer.TryWrite(new ProcessOutputLine(ProcessOutputStream.StdOut, e.Data, DateTime.UtcNow));
            }
            else
            {
                _stdoutClosed.TrySetResult();
                TryCompleteChannelWhenBothStreamsClosed();
            }
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                AppendCapped(_stderr, e.Data + "\n", _maxOutputChars);
                _channel.Writer.TryWrite(new ProcessOutputLine(ProcessOutputStream.StdErr, e.Data, DateTime.UtcNow));
            }
            else
            {
                _stderrClosed.TrySetResult();
                TryCompleteChannelWhenBothStreamsClosed();
            }
        };
    }

    private void TryCompleteChannelWhenBothStreamsClosed()
    {
        lock (_gate)
        {
            if (_channelCompleted) return;
            if (!_stdoutClosed.Task.IsCompleted || !_stderrClosed.Task.IsCompleted) return;
            _channelCompleted = true;
            _channel.Writer.Complete();
        }
    }

    /// <summary>Complete the channel after waiting for streams; used when stream-close wait timed out or caller is shutting down.</summary>
    private void CompleteChannelIfNeeded()
    {
        lock (_gate)
        {
            if (_channelCompleted) return;
            _channelCompleted = true;
            _channel.Writer.Complete();
        }
    }

    public async IAsyncEnumerable<ProcessOutputLine> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var line in _channel.Reader.ReadAllAsync(ct))
            yield return line;
    }

    public async Task<ProcessRunResult> WaitForExitAsync(TimeSpan? timeout, CancellationToken ct = default)
    {
        using var timeoutCts = timeout.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        if (timeoutCts != null && timeout!.Value > TimeSpan.Zero)
            timeoutCts.CancelAfter(timeout.Value);

        var exitToken = timeoutCts?.Token ?? ct;

        // Drain channel so it does not grow unbounded when no one is calling ReadOutputAsync
        var drainTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var _ in _channel.Reader.ReadAllAsync()) { }
            }
            catch (OperationCanceledException) { }
        });

        try
        {
            await _processExited.Task.WaitAsync(exitToken);
        }
        catch (OperationCanceledException)
        {
            var timedOut = timeoutCts?.IsCancellationRequested == true && !ct.IsCancellationRequested;
            var timeoutSeconds = timeout?.TotalSeconds ?? 0;
            if (timedOut)
                _logger?.LogWarning("Command timed out after {Timeout}s", timeoutSeconds);
            else
                _logger?.LogInformation("Command cancellation requested; terminating owned process group {ProcessGroupId}", _processGroupId);

            var cleanupCompleted = await TerminateOwnedProcessGroupAsync();
            await WaitForStreamsClosedAsync();
            CompleteChannelIfNeeded();
            await drainTask;
            var err = _stderr.ToString();
            if (!string.IsNullOrEmpty(err)) err += "\n";
            err += timedOut
                ? $"Command timed out after {timeoutSeconds} seconds."
                : "Command was cancelled.";
            if (!cleanupCompleted)
                err += " Owned process cleanup could not be confirmed.";
            return new ProcessRunResult(
                null,
                _stdout.ToString(),
                err,
                TimedOut: timedOut,
                Cancelled: !timedOut,
                CleanupCompleted: cleanupCompleted);
        }

        var exitCode = _process.HasExited ? _process.ExitCode : -1;
        // The shell may have exited successfully after putting a child in the background.
        // Do not report that as a fully-clean run while an owned child still survives.
        // Do this before waiting on redirected streams: a surviving child can keep one of
        // those pipes open and otherwise gets a grace period in which it could still mutate
        // DNS state after its parent has reported success.
        // Cache even an already-absent group as completed. Dispose must not probe the numeric
        // PGID again after draining streams, when that identifier could have been reused.
        var normalCleanupCompleted = await TerminateOwnedProcessGroupAsync();

        await WaitForStreamsClosedAsync();
        CompleteChannelIfNeeded();
        await drainTask;
        _logger?.LogDebug("Command completed, exit code={ExitCode}", exitCode);

        return new ProcessRunResult(
            exitCode,
            _stdout.ToString(),
            _stderr.ToString(),
            TimedOut: false,
            CleanupCompleted: normalCleanupCompleted);
    }

    public async Task KillAsync(CancellationToken ct = default) => await TerminateOwnedProcessGroupAsync();

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (!_channelCompleted)
            {
                _channelCompleted = true;
                _channel.Writer.Complete();
            }
        }

        await TerminateOwnedProcessGroupAsync();

        _process.Dispose();
    }

    private Task<bool> TerminateOwnedProcessGroupAsync()
    {
        lock (_gate)
            return _terminationTask ??= TerminateOwnedProcessGroupCoreAsync();
    }

    private async Task<bool> TerminateOwnedProcessGroupCoreAsync()
    {
        // A normal completed process needs no cleanup.  If its group is already gone, that is
        // equally successful.  We deliberately operate on the group while the leader identity
        // is still known, rather than attempting a later PID-based cleanup.
        if (!LinuxProcessGroup.Exists(_processGroupId))
            return true;

        try
        {
            LinuxProcessGroup.TryTerminate(_processGroupId);
            if (await WaitForProcessGroupExitAsync(GracefulTerminationTimeout))
                return true;

            _logger?.LogWarning("Owned process group {ProcessGroupId} did not terminate gracefully; sending SIGKILL", _processGroupId);
            LinuxProcessGroup.TryKill(_processGroupId);
            if (await WaitForProcessGroupExitAsync(ForcedTerminationTimeout))
                return true;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not terminate owned process group {ProcessGroupId}", _processGroupId);
            return false;
        }

        _logger?.LogError("Owned process group {ProcessGroupId} remained after bounded cleanup", _processGroupId);
        return false;
    }

    private async Task<bool> WaitForProcessGroupExitAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        // Reap the group leader before probing the group. A zombie leader still answers
        // kill(-pgid, 0), even though it cannot execute another write.
        if (!_processExited.Task.IsCompleted)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining > TimeSpan.Zero)
            {
                try
                {
                    await _processExited.Task.WaitAsync(remaining);
                }
                catch (TimeoutException)
                {
                    // A surviving leader is handled by the group probe and SIGKILL path.
                }
            }
        }

        while (LinuxProcessGroup.Exists(_processGroupId))
        {
            if (DateTime.UtcNow >= deadline)
                return false;
            await Task.Delay(TimeSpan.FromMilliseconds(25));
        }

        return true;
    }

    /// <summary>Wait for stdout/stderr async read streams to close so buffers are complete before we read them. Best practice: wait for both stream-close signals (e.Data == null) after process exit to avoid lost output (see e.g. dotnet/runtime#18789).</summary>
    private async Task WaitForStreamsClosedAsync()
    {
        try
        {
            await Task.WhenAll(_stdoutClosed.Task, _stderrClosed.Task)
                .WaitAsync(StreamCloseWaitTimeout);
        }
        catch (TimeoutException)
        {
            _logger?.LogDebug("Stream close wait timed out after {Seconds}s", StreamCloseWaitTimeout.TotalSeconds);
        }
    }

    private static void AppendCapped(StringBuilder sb, string line, int? maxChars)
    {
        if (maxChars.HasValue && sb.Length >= maxChars.Value) return;
        sb.Append(line);
        if (maxChars.HasValue && sb.Length > maxChars.Value)
        {
            var keep = Math.Max(0, maxChars.Value - TruncMsg.Length);
            sb.Length = keep;
            sb.Append(TruncMsg);
        }
    }
}
