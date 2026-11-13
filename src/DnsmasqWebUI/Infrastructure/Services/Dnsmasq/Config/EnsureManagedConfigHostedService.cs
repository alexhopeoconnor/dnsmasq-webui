using DnsmasqWebUI.Infrastructure.Helpers.Config;
using DnsmasqWebUI.Infrastructure.Serialization.Parsers.DnsmasqConfig;
using DnsmasqWebUI.Infrastructure.Services.Common.Files;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Config.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Reload.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Validation.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Registration.Abstractions;
using DnsmasqWebUI.Models.Config;
using DnsmasqWebUI.Models.Contracts;
using DnsmasqWebUI.Models.Dnsmasq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Config;

/// <summary>
/// Attaches the managed overlay at startup. The complete operation (snapshots, writes,
/// validation, restart and recovery) is coordinated with normal saves so startup never exposes
/// a partially attached overlay to a concurrent request.
/// </summary>
public class EnsureManagedConfigHostedService : IApplicationHostedService
{
    private const string ValidationCompletionUncertainReason =
        "DNS validation completion could not be confirmed during startup. DNS operations are blocked until an " +
        "operator checks the daemon and any validation process, then restarts the UI.";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<EnsureManagedConfigHostedService> _logger;
    private readonly DnsmasqOptions _options;

    public EnsureManagedConfigHostedService(
        IServiceScopeFactory scopeFactory,
        IOptions<DnsmasqOptions> options,
        ILogger<EnsureManagedConfigHostedService> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var coordinator = scope.ServiceProvider.GetService<IDnsmasqOperationCoordinator>();
        if (coordinator == null)
        {
            await StartCoreAsync(scope.ServiceProvider, cancellationToken);
            return;
        }

        await coordinator.ExecuteAsync(operationCt => StartCoreAsync(scope.ServiceProvider, operationCt), cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task StartCoreAsync(IServiceProvider services, CancellationToken ct)
    {
        var configSetService = services.GetRequiredService<IDnsmasqConfigSetService>();
        var configService = services.GetRequiredService<IDnsmasqConfigService>();
        var configSetCache = services.GetRequiredService<IConfigSetCache>();
        var validationService = services.GetService<IConfigValidationService>();
        var operationCoordinator = services.GetService<IDnsmasqOperationCoordinator>();
        var rawApply = services.GetService<IDnsmasqApplyCommandExecutor>();
        var legacyReload = services.GetService<IReloadService>();

        var set = await configSetService.GetConfigSetAsync(ct);
        var paths = DnsmasqManagedPathSet.TryFromOptions(_options);
        if (string.IsNullOrEmpty(set.ManagedFilePath) || paths == null)
            return;

        var mainPath = paths.MainConfigPath;
        var managedPath = paths.ManagedFilePath;
        var managedHostsPath = paths.ManagedHostsFilePath;
        var mainDir = Path.GetDirectoryName(mainPath) ?? "";
        var confFileLine = "conf-file=" + managedPath;

        var originalLines = File.Exists(mainPath)
            ? (await File.ReadAllLinesAsync(mainPath, DnsmasqFileEncoding.Utf8NoBom, ct)).ToList()
            : new List<string>();
        DnsmasqFileEncoding.StripBomFromFirstLine(originalLines);
        var lines = originalLines.ToList();
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var trimmed = lines[i].Trim();
            if (!trimmed.StartsWith("conf-file=", StringComparison.OrdinalIgnoreCase))
                continue;
            var value = trimmed.Length > 10 ? trimmed[10..].Trim() : "";
            if (value.Length == 0)
                continue;
            var resolved = Path.GetFullPath(Path.Combine(mainDir, value));
            if (string.Equals(resolved, managedPath, StringComparison.Ordinal))
                lines.RemoveAt(i);
        }

        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
            lines.RemoveAt(lines.Count - 1);
        if (lines.Count == 0 || !lines[^1].Trim().Equals(confFileLine, StringComparison.Ordinal))
        {
            if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1]))
                lines.Add("");
            lines.Add(confFileLine);
        }

        var mainConfigChanged = !originalLines.SequenceEqual(lines, StringComparer.Ordinal);
        var managedConfigCreated = !File.Exists(managedPath);
        // An existing managed .conf may already point dnsmasq at a missing hosts file. Creating
        // that file is itself a daemon-visible mutation: include it in the same transaction and
        // restart, rather than leaving startup apparently healthy until dnsmasq next reads it.
        var managedHostsCreated = !File.Exists(managedHostsPath);
        var requiresRestart = mainConfigChanged || managedConfigCreated || managedHostsCreated;
        var restartConfigured = rawApply?.RestartCommandConfigured ?? legacyReload?.RestartCommandConfigured == true;
        if (requiresRestart && !restartConfigured)
        {
            const string message =
                "Cannot prepare the managed dnsmasq overlay: Dnsmasq:RestartCommand must be configured " +
                "because dnsmasq must restart to re-read .conf includes. No startup files were changed.";
            _logger.LogCritical(message);
            throw new InvalidOperationException(message);
        }

        if (!requiresRestart)
            return;

        // Capture every possible target before writing any of them. In particular, config writes
        // can create the empty managed Hosts file as an invariant. Do this only for an operation
        // that will mutate: an already-attached read-only symlink must not make startup fail.
        var snapshots = new[]
        {
            await AtomicFileWriter.CaptureSnapshotAsync(mainPath, ct),
            await AtomicFileWriter.CaptureSnapshotAsync(managedPath, ct),
            await AtomicFileWriter.CaptureSnapshotAsync(managedHostsPath, ct)
        };
        managedConfigCreated = !snapshots[1].Existed;
        managedHostsCreated = !snapshots[2].Existed;

        var mutated = false;
        var applyCanRetrySafely = true;
        var validationCompletionUnsafe = false;
        try
        {
            if (mainConfigChanged)
            {
                // Main-config attachment is the documented exception to the UI's ordinary
                // external-file read-only policy; it follows the same metadata-safe writer.
                mutated = true;
                await AtomicFileWriter.WriteAllLinesAsync(mainPath, lines, ct);
                configSetCache.Invalidate();
                _logger.LogInformation("Set {Line} as final main-config line in {Path}", confFileLine, mainPath);
            }

            AtomicFileWriter.EnsureDirectory(paths.ManagedFilesDirectory);
            if (managedConfigCreated)
            {
                // Mark mutation before invoking the service because an exception can follow a
                // successful low-level replacement (for example during cache notification).
                mutated = true;
                await configService.WriteManagedConfigAsync(Array.Empty<DnsmasqConfLine>(), ct);
                _logger.LogInformation("Created managed config at startup: {Path}", managedPath);
            }
            else if (managedHostsCreated)
            {
                // Write the explicit 0644 creation policy through the shared atomic writer.
                // This path is exercised under a restrictive application umask by the harness.
                mutated = true;
                await AtomicFileWriter.WriteAllBytesAsync(managedHostsPath, ReadOnlyMemory<byte>.Empty, ct);
                _logger.LogInformation("Created managed hosts file at startup: {Path}", managedHostsPath);
            }

            if (validationService != null)
            {
                ConfigValidationResult validation;
                try
                {
                    validation = await validationService.ValidateAsync(ct);
                }
                catch (Exception ex)
                {
                    // Validation threw with no trustworthy completion boundary. Block before
                    // releasing the coordinator gate, restore the snapshots, and never launch a
                    // recovery restart that could overlap an unknown validation process.
                    validationCompletionUnsafe = true;
                    applyCanRetrySafely = false;
                    operationCoordinator?.BlockFurtherOperations(ValidationCompletionUncertainReason);
                    throw new InvalidOperationException(
                        "Managed overlay validation could not complete safely. " +
                        "Files will be restored, but the daemon state requires manual recovery.",
                        ex);
                }

                if (!validation.Success || !validation.CleanupCompleted ||
                    validation.TimedOut || validation.Cancelled)
                {
                    if (!validation.CleanupCompleted)
                    {
                        validationCompletionUnsafe = true;
                        applyCanRetrySafely = false;
                        operationCoordinator?.BlockFurtherOperations(ValidationCompletionUncertainReason);
                    }

                    throw new InvalidOperationException(
                        !validation.CleanupCompleted
                            ? $"Managed overlay validation cleanup could not be confirmed (exit {validation.ExitCode}): {validation.StdErr}"
                            : $"Managed overlay failed validation (exit {validation.ExitCode}): {validation.StdErr}");
                }
            }

            // Until apply returns a definite completion result, a recovery restart could overlap it.
            applyCanRetrySafely = false;
            var restart = await RestartRawAsync(rawApply, legacyReload, ct);
            applyCanRetrySafely = restart.CanRetrySafely;
            if (!restart.Success)
            {
                var detail = string.Join(Environment.NewLine, new[] { restart.StdOut, restart.StdErr }
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
                throw new InvalidOperationException(
                    $"RestartCommand failed (exit {restart.ExitCode}). {detail}".Trim());
            }

            _logger.LogInformation("Restarted dnsmasq after preparing the managed overlay at startup.");
        }
        catch (Exception ex) when (mutated)
        {
            _logger.LogError(ex, "Managed overlay startup transaction failed; attempting recovery");
            var rollback = await RestoreSnapshotsAsync(snapshots);
            configSetCache.Invalidate();

            ReloadResult? rollbackRestart = null;
            if (rollback.Success && applyCanRetrySafely)
                rollbackRestart = await RestartForRecoveryAsync(rawApply, legacyReload);
            var recoveryDetail = !rollback.Success
                ? $"File recovery failed: {rollback.Error}"
                : validationCompletionUnsafe
                    ? "Files were restored, but validation completion could not be confirmed; manual recovery is required."
                    : rollbackRestart is not { Success: true }
                        ? $"Files were recovered, but the daemon state requires manual recovery: {rollbackRestart?.StdErr ?? "Apply completion could not be confirmed; recovery restart was not attempted."}"
                        : "The startup files and prior daemon state were recovered.";

            throw new InvalidOperationException(
                "Managed dnsmasq overlay startup failed. " + recoveryDetail + " " + ex.Message,
                ex);
        }
    }

    private Task<(bool Success, string? Error)> RestoreSnapshotsAsync(IEnumerable<FileSnapshot> snapshots) =>
        FileRecovery.RestoreAllAsync(snapshots, _options.RecoveryTimeout, _logger);

    private async Task<ReloadResult> RestartForRecoveryAsync(
        IDnsmasqApplyCommandExecutor? rawApply,
        IReloadService? legacyReload)
    {
        using var recovery = new CancellationTokenSource(_options.RecoveryTimeout);
        return await RestartRawAsync(rawApply, legacyReload, recovery.Token);
    }

    private static Task<ReloadResult> RestartRawAsync(
        IDnsmasqApplyCommandExecutor? rawApply,
        IReloadService? legacyReload,
        CancellationToken ct)
    {
        if (rawApply != null)
            return rawApply.RestartAsync(ct);
        if (legacyReload != null)
            return legacyReload.RestartAsync(ct);
        return Task.FromResult(new ReloadResult(false, -1, null, "Dnsmasq:RestartCommand is not configured."));
    }
}
