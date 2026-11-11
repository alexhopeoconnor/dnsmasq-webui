using DnsmasqWebUI.Infrastructure.Services.Common.Process.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Reload.Abstractions;
using DnsmasqWebUI.Models.Config;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply;

public sealed class DnsmasqApplyCommandExecutor : IDnsmasqApplyCommandExecutor
{
    private readonly DnsmasqOptions _options;
    private readonly IProcessRunner _processRunner;
    private readonly ILogger<DnsmasqApplyCommandExecutor> _logger;

    public DnsmasqApplyCommandExecutor(
        IProcessRunner processRunner,
        IOptions<DnsmasqOptions> options,
        ILogger<DnsmasqApplyCommandExecutor> logger)
    {
        _processRunner = processRunner;
        _options = options.Value;
        _logger = logger;
    }

    public bool RestartCommandConfigured => !string.IsNullOrWhiteSpace(_options.RestartCommand);
    public bool ReloadCommandConfigured => !string.IsNullOrWhiteSpace(_options.ReloadCommand);

    public Task<ReloadResult> ReloadAsync(CancellationToken ct = default) =>
        RunCommandAsync(_options.ReloadCommand, "reload", "ReloadCommand", ct);

    public Task<ReloadResult> RestartAsync(CancellationToken ct = default) =>
        RunCommandAsync(_options.RestartCommand, "restart", "RestartCommand", ct);

    private async Task<ReloadResult> RunCommandAsync(
        string? command,
        string operation,
        string optionName,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            var message = $"Dnsmasq:{optionName} is not configured.";
            _logger.LogWarning("Dnsmasq {Operation} command not configured: {OptionName}", operation, optionName);
            return new ReloadResult(false, -1, null, message);
        }

        try
        {
            var result = await _processRunner.RunAsync(command, _options.RestartTimeout, ct);
            var stderr = result.Stderr;
            if (result.TimedOut)
                stderr = Append(stderr, $"Dnsmasq {operation} command timed out after {_options.RestartTimeoutSeconds} seconds.");
            if (result.Cancelled)
                stderr = Append(stderr, $"Dnsmasq {operation} command was cancelled.");
            if (!result.CleanupCompleted)
                stderr = Append(stderr, $"Dnsmasq {operation} command cleanup could not be confirmed; no automatic retry was attempted.");
            if (result.ExceptionMessage != null)
                stderr = Append(stderr, result.ExceptionMessage);

            var success = result.ExitCode == 0 && result.CleanupCompleted;
            if (!success)
                _logger.LogWarning("Dnsmasq {Operation} command failed or cleanup was incomplete: exit {ExitCode}: {Stderr}", operation, result.ExitCode, stderr);
            else
                _logger.LogInformation("Dnsmasq {Operation} command succeeded", operation);

            return new ReloadResult(success, result.ExitCode ?? -1, result.Stdout, stderr);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to run dnsmasq {Operation} command", operation);
            return new ReloadResult(false, -1, null, ex.Message);
        }
    }

    private static string Append(string? current, string addition) =>
        string.IsNullOrEmpty(current) ? addition : current + Environment.NewLine + addition;
}
