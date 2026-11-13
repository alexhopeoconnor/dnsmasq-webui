using DnsmasqWebUI.Infrastructure.Services.Common.Process.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Validation.Abstractions;
using DnsmasqWebUI.Models.Config;
using DnsmasqWebUI.Models.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Validation;

public sealed class ConfigValidationService : IConfigValidationService
{
    private const string ValidationCompletionUncertainReason =
        "DNS validation process cleanup could not be confirmed. DNS operations are blocked until an operator " +
        "checks the daemon and any validation process, then restarts the UI.";

    private readonly DnsmasqOptions _options;
    private readonly IProcessRunner _processRunner;
    private readonly IDnsmasqOperationCoordinator? _operationCoordinator;
    private readonly ILogger<ConfigValidationService> _logger;

    public ConfigValidationService(
        IOptions<DnsmasqOptions> options,
        IProcessRunner processRunner,
        ILogger<ConfigValidationService> logger,
        IDnsmasqOperationCoordinator? operationCoordinator = null)
    {
        _options = options.Value;
        _processRunner = processRunner;
        _logger = logger;
        _operationCoordinator = operationCoordinator;
    }

    public async Task<ConfigValidationResult> ValidateAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ValidateCommand))
        {
            return new ConfigValidationResult(
                Success: true,
                Attempted: false,
                ExitCode: 0,
                StdOut: null,
                StdErr: null,
                UserMessage: "Validation command not configured.");
        }

        var command = _options.ValidateCommand!
            .Replace("{{MainConfigPath}}", _options.MainConfigPath, StringComparison.Ordinal);

        ProcessRunResult run;
        try
        {
            run = await _processRunner.RunAsync(command, _options.ValidateTimeout, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A thrown cancellation has no trustworthy process-completion boundary. Treat it
            // like any other unexpected validation exception rather than allowing a later DNS
            // mutation to overlap a process that may still be running.
            return BlockForUncertainCompletion(
                attempted: true,
                cancelled: true,
                stdErr: "Validation was cancelled before its process cleanup could be confirmed.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Validation command could not complete");
            return BlockForUncertainCompletion(
                attempted: true,
                cancelled: ex is OperationCanceledException || ct.IsCancellationRequested,
                stdErr: string.IsNullOrWhiteSpace(ex.Message)
                    ? "Validation could not complete safely."
                    : ex.Message);
        }

        var stderr = run.Stderr;
        if (run.TimedOut)
            stderr = Append(stderr,
                $"Validation timed out after {_options.ValidateTimeoutSeconds} seconds.");
        if (run.Cancelled)
            stderr = Append(stderr, "Validation was cancelled.");
        if (!string.IsNullOrWhiteSpace(run.ExceptionMessage))
            stderr = Append(stderr, run.ExceptionMessage);

        // Cleanup must be positively confirmed, and an exception message means the command did
        // not reach a trustworthy completion boundary even if a custom runner reports success.
        var cleanupCompleted = run.CleanupCompleted && run.ExceptionMessage == null;
        if (!cleanupCompleted)
        {
            stderr = Append(stderr, "Validation process cleanup could not be confirmed.");
            _operationCoordinator?.BlockFurtherOperations(ValidationCompletionUncertainReason);
        }

        var success = run.ExitCode == 0 && cleanupCompleted && !run.Cancelled && !run.TimedOut;
        if (!success)
            _logger.LogWarning("Config validation failed: exit {ExitCode}, stderr: {Stderr}", run.ExitCode, stderr);

        return new ConfigValidationResult(
            Success: success,
            Attempted: true,
            ExitCode: run.ExitCode ?? -1,
            StdOut: run.Stdout,
            StdErr: stderr,
            UserMessage: success
                ? "Configuration validated."
                : "Configuration validation failed.")
        {
            TimedOut = run.TimedOut,
            Cancelled = run.Cancelled,
            CleanupCompleted = cleanupCompleted
        };
    }

    private ConfigValidationResult BlockForUncertainCompletion(bool attempted, bool cancelled, string stdErr)
    {
        _operationCoordinator?.BlockFurtherOperations(ValidationCompletionUncertainReason);
        _logger.LogWarning("Config validation did not reach a trustworthy completion boundary: {Error}", stdErr);
        return new ConfigValidationResult(
            Success: false,
            Attempted: attempted,
            ExitCode: -1,
            StdOut: null,
            StdErr: stdErr,
            UserMessage: "Configuration validation failed.")
        {
            TimedOut = false,
            Cancelled = cancelled,
            CleanupCompleted = false
        };
    }

    private static string Append(string? current, string addition) =>
        string.IsNullOrEmpty(current) ? addition : current + Environment.NewLine + addition;
}
