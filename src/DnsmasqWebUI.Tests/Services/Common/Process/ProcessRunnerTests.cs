using DnsmasqWebUI.Infrastructure.Services.Common.Process;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;
using System.Reflection;

namespace DnsmasqWebUI.Tests.Services.Common.Process;

public sealed class ProcessRunnerTests
{
    [Fact]
    public async Task StartAsync_AssignsTheTrackedGroupToTheShellThatRunsTheCommand()
    {
        Assert.True(OperatingSystem.IsLinux());
        var marker = Path.Combine(Path.GetTempPath(), $"dnsmasq-webui-shell-pid-{Guid.NewGuid():N}");
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);
        await using var handle = await runner.StartAsync($"printf '%s\\n' \"$$\" > '{marker}'; sleep 30");
        try
        {
            await WaitForFileAsync(marker);
            var shellPid = int.Parse(await File.ReadAllTextAsync(marker));
            var groupId = (int)handle.GetType()
                .GetField("_processGroupId", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(handle)!;

            Assert.Equal(shellPid, groupId);
            Assert.True(LinuxProcessGroup.Exists(groupId));
            await handle.KillAsync();
            Assert.False(LinuxProcessGroup.Exists(groupId));
        }
        finally
        {
            if (File.Exists(marker))
                File.Delete(marker);
        }
    }

    [Fact]
    public async Task RunAsync_WhenTimedOut_TerminatesBackgroundDescendants()
    {
        Assert.True(OperatingSystem.IsLinux());
        var marker = Path.Combine(Path.GetTempPath(), $"dnsmasq-webui-process-{Guid.NewGuid():N}");
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);

        try
        {
            // The background shell inherits the supervised process group.  Without group
            // cleanup it would create this marker after the foreground sleep timed out.
            var result = await runner.RunAsync(
                $"(sleep 1; touch {marker}) & sleep 30",
                TimeSpan.FromMilliseconds(150));

            Assert.True(result.TimedOut);
            Assert.False(result.Cancelled);
            Assert.True(result.CleanupCompleted, result.Stderr + " " + result.ExceptionMessage);

            await Task.Delay(TimeSpan.FromMilliseconds(1250));
            Assert.False(File.Exists(marker));
        }
        finally
        {
            if (File.Exists(marker))
                File.Delete(marker);
        }
    }

    [Fact]
    public async Task RunAsync_WhenTimedOut_TerminatesNestedChildAndGrandchildBeforeTheyCanWrite()
    {
        Assert.True(OperatingSystem.IsLinux());
        var marker = Path.Combine(Path.GetTempPath(), $"dnsmasq-webui-grandchild-{Guid.NewGuid():N}");
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);

        try
        {
            // The first background shell owns a second background process. A parent-only kill
            // leaves that grandchild alive long enough to create the marker.
            var result = await runner.RunAsync(
                $"((sleep 1; touch '{marker}') & wait) & sleep 30",
                TimeSpan.FromMilliseconds(150));

            Assert.True(result.TimedOut);
            Assert.True(result.CleanupCompleted, result.Stderr + " " + result.ExceptionMessage);

            await Task.Delay(TimeSpan.FromMilliseconds(1250));
            Assert.False(File.Exists(marker));
        }
        finally
        {
            if (File.Exists(marker))
                File.Delete(marker);
        }
    }

    [Fact]
    public async Task RunAsync_WhenParentExitsButOwnedBackgroundChildRemains_CleansItBeforeReportingSuccess()
    {
        Assert.True(OperatingSystem.IsLinux());
        var marker = Path.Combine(Path.GetTempPath(), $"dnsmasq-webui-background-{Guid.NewGuid():N}");
        var childPidPath = marker + ".pid";
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);

        try
        {
            await using var handle = await runner.StartAsync(
                // exec prevents the non-interactive shell from waiting for its background job,
                // while leaving that child in the same dedicated process group.
                $"(sleep 3; touch '{marker}') & printf '%s' \"$!\" > '{childPidPath}'; exec /bin/true");
            await WaitForFileAsync(childPidPath);
            var childPid = int.Parse(await File.ReadAllTextAsync(childPidPath));
            var groupId = (int)handle.GetType()
                .GetField("_processGroupId", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(handle)!;

            var result = await handle.WaitForExitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(0, result.ExitCode);
            Assert.False(result.TimedOut);
            Assert.False(result.Cancelled);
            Assert.True(result.CleanupCompleted, result.Stderr + " " + result.ExceptionMessage);

            Assert.False(Directory.Exists($"/proc/{childPid}"),
                $"Owned child {childPid} survived process group {groupId}; child pgrp={ReadProcessGroup(childPid)}.");
            await Task.Delay(TimeSpan.FromMilliseconds(150));
            Assert.False(File.Exists(marker));
        }
        finally
        {
            if (File.Exists(marker))
                File.Delete(marker);
            if (File.Exists(childPidPath))
                File.Delete(childPidPath);
        }
    }

    [Fact]
    public async Task RunAsync_WhenDescendantHoldsRedirectedPipesOpen_ReturnsAfterBoundedCleanup()
    {
        Assert.True(OperatingSystem.IsLinux());
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);
        var elapsed = Stopwatch.StartNew();

        // Both shells deliberately ignore SIGTERM and the child inherits stdout/stderr. This
        // exercises the SIGKILL deadline plus the bounded redirected-stream drain path.
        var result = await runner.RunAsync(
            "trap '' TERM; (trap '' TERM; while :; do sleep 1; done) & wait",
            TimeSpan.FromMilliseconds(150));
        elapsed.Stop();

        Assert.True(result.TimedOut);
        Assert.True(result.CleanupCompleted, result.Stderr + " " + result.ExceptionMessage);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(6),
            $"Process cleanup was not bounded; elapsed {elapsed.Elapsed}.");
    }

    [Fact]
    public async Task RunAsync_WhenCancelled_ReportsCancellationAndConfirmedCleanup()
    {
        Assert.True(OperatingSystem.IsLinux());
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        var result = await runner.RunAsync("sleep 30", TimeSpan.FromSeconds(30), cancellation.Token);

        Assert.False(result.TimedOut);
        Assert.True(result.Cancelled);
        Assert.True(result.CleanupCompleted, result.Stderr + " " + result.ExceptionMessage);
        Assert.Null(result.ExitCode);
    }

    private static async Task WaitForFileAsync(string path)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (File.Exists(path) && new FileInfo(path).Length > 0)
                return;
            await Task.Delay(10);
        }

        throw new TimeoutException($"Timed out waiting for process to create '{path}'.");
    }

    private static string ReadProcessGroup(int processId)
    {
        var statPath = $"/proc/{processId}/stat";
        if (!File.Exists(statPath))
            return "gone";
        var fields = File.ReadAllText(statPath).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 4 ? fields[4] : "unknown";
    }
}
