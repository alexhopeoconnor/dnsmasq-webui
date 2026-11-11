using DnsmasqWebUI.Infrastructure.Services.Common.Process.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply;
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
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("cleanup could not be confirmed", result.StdErr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["systemctl restart dnsmasq"], runner.Commands);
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
