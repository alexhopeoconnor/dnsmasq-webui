using DnsmasqWebUI.Infrastructure.Services.Common.Process.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply.Abstractions;
using DnsmasqWebUI.Models.Config;
using DnsmasqWebUI.Models.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DnsmasqWebUI.Tests.Services.Dnsmasq.Apply;

public sealed class DnsmasqApplyCommandExecutorTests
{
    [Fact]
    public async Task RestartAsync_WhenOwnedCleanupCannotBeConfirmed_FailsWithoutAnAutomaticRetry()
    {
        var runner = new ResultProcessRunner(new ProcessRunResult(
            ExitCode: 0,
            Stdout: "started",
            Stderr: "",
            TimedOut: false,
            CleanupCompleted: false));
        var executor = new DnsmasqApplyCommandExecutor(
            runner,
            Options.Create(new DnsmasqOptions { RestartCommand = "systemctl restart dnsmasq" }),
            NullLogger<DnsmasqApplyCommandExecutor>.Instance);

        var result = await executor.RestartAsync();

        Assert.False(result.Success);
        Assert.False(result.CanRetrySafely);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("cleanup could not be confirmed", result.StdErr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["systemctl restart dnsmasq"], runner.Commands);
    }

    [Theory]
    [InlineData(false, false, false, null)]
    [InlineData(true, true, false, null)]
    [InlineData(true, false, true, null)]
    [InlineData(true, false, false, "setup failed")]
    public async Task Uncertain_apply_blocks_recovery_and_subsequent_scopes(bool cleaned, bool timedOut, bool cancelled, string? exceptionMessage)
    {
        using var coordinator = new DnsmasqOperationCoordinator();
        var runner = new ResultProcessRunner(new ProcessRunResult(null, "", "", timedOut,
            ExceptionMessage: exceptionMessage, Cancelled: cancelled, CleanupCompleted: cleaned));
        var options = Options.Create(new DnsmasqOptions { RestartCommand = "restart", ReloadCommand = "reload" });
        var first = new DnsmasqApplyCommandExecutor(runner, options, NullLogger<DnsmasqApplyCommandExecutor>.Instance, coordinator);
        var second = new DnsmasqApplyCommandExecutor(runner, options, NullLogger<DnsmasqApplyCommandExecutor>.Instance, coordinator);

        var failed = await first.RestartAsync();
        var recovery = await first.RestartAsync();
        var anotherScope = await second.ReloadAsync();

        Assert.False(failed.CanRetrySafely);
        Assert.False(recovery.Success);
        Assert.False(anotherScope.Success);
        Assert.Equal(["restart"], runner.Commands);
        var wrote = false;
        await Assert.ThrowsAsync<DnsmasqOperationsBlockedException>(() => coordinator.ExecuteAsync(_ =>
        {
            wrote = true;
            return Task.CompletedTask;
        }));
        Assert.False(wrote);
    }

    [Fact]
    public async Task Successful_apply_checks_daemon_status_before_reporting_success()
    {
        var runner = new StatusFailureRunner();
        var executor = new DnsmasqApplyCommandExecutor(runner,
            Options.Create(new DnsmasqOptions { RestartCommand = "restart", StatusCommand = "status" }),
            NullLogger<DnsmasqApplyCommandExecutor>.Instance);

        var result = await executor.RestartAsync();

        Assert.False(result.Success);
        Assert.Contains("daemon status could not be confirmed", result.StdErr);
        Assert.Equal(["restart", "status"], runner.Commands);
    }

    private sealed class StatusFailureRunner : IProcessRunner
    {
        public List<string?> Commands { get; } = [];
        public Task<ProcessRunResult> RunAsync(string? command, TimeSpan timeout, CancellationToken ct = default)
        {
            Commands.Add(command);
            return Task.FromResult(new ProcessRunResult(command == "status" ? 1 : 0, "", "", false));
        }
        public Task<ProcessRunResult> RunAsync(string? command, TimeSpan timeout, int? maxOutputChars, CancellationToken ct = default) => RunAsync(command, timeout, ct);
        public Task<IProcessHandle> StartAsync(string command, int? maxOutputChars = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ReloadAsync_WhenSuccessfulAndCleanupIsConfirmed_RetainsTheSuccessfulDaemonResult()
    {
        var runner = new ResultProcessRunner(new ProcessRunResult(
            ExitCode: 0,
            Stdout: "reloaded",
            Stderr: "",
            TimedOut: false,
            CleanupCompleted: true));
        var executor = new DnsmasqApplyCommandExecutor(
            runner,
            Options.Create(new DnsmasqOptions { ReloadCommand = "systemctl reload dnsmasq" }),
            NullLogger<DnsmasqApplyCommandExecutor>.Instance);

        var result = await executor.ReloadAsync();

        Assert.True(result.Success);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("reloaded", result.StdOut);
        Assert.Equal(["systemctl reload dnsmasq"], runner.Commands);
    }

    private sealed class ResultProcessRunner(ProcessRunResult result) : IProcessRunner
    {
        public List<string?> Commands { get; } = [];

        public Task<ProcessRunResult> RunAsync(string? command, TimeSpan timeout, CancellationToken ct = default)
        {
            Commands.Add(command);
            return Task.FromResult(result);
        }

        public Task<ProcessRunResult> RunAsync(string? command, TimeSpan timeout, int? maxOutputChars, CancellationToken ct = default) =>
            RunAsync(command, timeout, ct);

        public Task<IProcessHandle> StartAsync(string command, int? maxOutputChars = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
