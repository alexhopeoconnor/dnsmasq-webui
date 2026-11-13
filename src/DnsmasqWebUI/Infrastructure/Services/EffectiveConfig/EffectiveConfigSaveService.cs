using System.Linq;
using DnsmasqWebUI.Infrastructure.Services.Common.Files;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Metadata;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Config.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Hosts.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Reload.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Validation.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Version.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Abstractions;
using DnsmasqWebUI.Models.Config;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;

namespace DnsmasqWebUI.Infrastructure.Services.EffectiveConfig;

public sealed class EffectiveConfigSaveService : IEffectiveConfigSaveService
{
    private const string ValidationCompletionUncertainReason =
        "DNS validation completion could not be confirmed. DNS operations are blocked until an operator " +
        "checks the daemon and any validation process, then restarts the UI.";

    private readonly IDnsmasqConfigSetService _configSetService;
    private readonly IDnsmasqConfigService _configService;
    private readonly IConfigSetCache _configSetCache;
    private readonly IHostsFileService _hostsFileService;
    private readonly IHostsCache? _hostsCache;
    private readonly IConfigValidationService _validationService;
    private readonly IEffectiveConfigSemanticValidationService _semanticValidationService;
    private readonly IReloadService _reloadService;
    private readonly IDnsmasqOperationCoordinator? _operationCoordinator;
    private readonly IDnsmasqApplyCommandExecutor? _applyCommandExecutor;
    private readonly TimeSpan _recoveryTimeout;
    private readonly IDnsmasqVersionService _versionService;
    private readonly ILogger<EffectiveConfigSaveService> _logger;

    public EffectiveConfigSaveService(
        IDnsmasqConfigSetService configSetService,
        IDnsmasqConfigService configService,
        IConfigSetCache configSetCache,
        IHostsFileService hostsFileService,
        IConfigValidationService validationService,
        IEffectiveConfigSemanticValidationService semanticValidationService,
        IReloadService reloadService,
        IDnsmasqVersionService versionService,
        ILogger<EffectiveConfigSaveService> logger,
        IHostsCache? hostsCache = null,
        IDnsmasqOperationCoordinator? operationCoordinator = null,
        IDnsmasqApplyCommandExecutor? applyCommandExecutor = null,
        IOptions<DnsmasqOptions>? options = null)
    {
        _configSetService = configSetService;
        _configService = configService;
        _configSetCache = configSetCache;
        _hostsFileService = hostsFileService;
        _hostsCache = hostsCache;
        _validationService = validationService;
        _semanticValidationService = semanticValidationService;
        _reloadService = reloadService;
        _operationCoordinator = operationCoordinator;
        _applyCommandExecutor = applyCommandExecutor;
        _recoveryTimeout = options?.Value.RecoveryTimeout ?? TimeSpan.FromSeconds(30);
        _versionService = versionService;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<EffectiveConfigSaveResult> SaveAsync(
        IReadOnlyList<PendingDnsmasqChange> changes,
        CancellationToken ct = default)
    {
        if (changes.Count == 0)
            return EffectiveConfigSaveResult.NoChanges();

        try
        {
            return _operationCoordinator == null
                ? await SaveCoreAsync(changes, ct)
                : await _operationCoordinator.ExecuteAsync(operationCt => SaveCoreAsync(changes, operationCt), ct);
        }
        catch (DnsmasqOperationsBlockedException ex)
        {
            return Fail([], EffectiveConfigSaveResult.ErrorCodes.OperationBlocked, ex.Message) with { ManualRecoveryRequired = true };
        }
    }

    private async Task<EffectiveConfigSaveResult> SaveCoreAsync(
        IReadOnlyList<PendingDnsmasqChange> changes,
        CancellationToken ct)
    {

        var version = await _versionService.GetVersionInfoAsync(ct);
        if (!version.ProbeSucceeded)
        {
            return Fail(Array.Empty<DnsmasqManagedBackup>(), EffectiveConfigSaveResult.ErrorCodes.VersionProbeFailed,
                string.IsNullOrWhiteSpace(version.Error)
                    ? "Cannot save: dnsmasq version could not be determined."
                    : $"Cannot save: dnsmasq version could not be determined. {version.Error}");
        }
        if (!version.IsSupported)
        {
            return Fail(Array.Empty<DnsmasqManagedBackup>(), EffectiveConfigSaveResult.ErrorCodes.UnsupportedVersion,
                $"Installed dnsmasq {version.InstalledVersion} is below required {version.MinimumVersion}.");
        }

        // Save must compare against freshly read source files rather than the status snapshot a
        // browser may have loaded minutes ago. File watchers are best effort, so force the cache
        // to rebuild before deriving the managed paths and conflict baseline.
        _configSetCache.Invalidate();
        var set = await _configSetService.GetConfigSetAsync(ct);
        var plan = BuildWritePlan(changes, set.ManagedFilePath ?? "", set.ManagedHostsFilePath);

        if (plan.OptionChanges.Count > 0 && string.IsNullOrWhiteSpace(set.ManagedFilePath))
        {
            _logger.LogWarning("Save skipped: managed config path is not configured");
            return Fail(Array.Empty<DnsmasqManagedBackup>(), EffectiveConfigSaveResult.ErrorCodes.MissingManagedPath,
                "Managed config path is not configured.");
        }

        var optionWriteChanges = plan.OptionChanges
            .Select(c => new PendingEffectiveConfigChange(c.SectionId, c.OptionName, c.OldValue, c.NewValue, c.CurrentSourceFilePath))
            .ToList();

        var unsupported = optionWriteChanges
            .Where(c => !EffectiveConfigFeatureRequirements.IsSupportedByCapabilities(c.OptionName, version.Capabilities))
            .Select(c => c.OptionName)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (unsupported.Count > 0)
        {
            var firstReason = EffectiveConfigFeatureRequirements.GetRequiredFeature(unsupported[0]) is { } f
                ? EffectiveConfigFeatureRequirements.GetUnsupportedReason(f)
                : "This option isn't available with your current dnsmasq build.";
            var optionList = string.Join(", ", unsupported);
            _logger.LogWarning("Save rejected: unsupported options in pending changes: {Options}", optionList);
            var userMessage = unsupported.Count == 1
                ? firstReason
                : $"Some of the options you changed aren't supported by your dnsmasq build. Options not saved: {optionList}.";
            return Fail(Array.Empty<DnsmasqManagedBackup>(), EffectiveConfigSaveResult.ErrorCodes.UnsupportedCapabilities, userMessage);
        }

        var semanticIssues = _semanticValidationService.Validate(optionWriteChanges);
        if (semanticIssues.Any(i => i.Severity == FieldIssueSeverity.Error))
        {
            var errorIssues = semanticIssues.Where(i => i.Severity == FieldIssueSeverity.Error).ToList();
            var messages = errorIssues.Select(i => i.Message).Distinct().Take(5).ToList();
            var userMessage = messages.Count == 1
                ? messages[0]
                : "Some values are invalid. Fix validation errors before saving. " + string.Join("; ", messages);
            var failedFields = errorIssues.Select(i => i.FieldKey).Distinct().ToList();
            _logger.LogWarning(
                "Save blocked: semantic validation failed for {ErrorCount} error(s) on field(s) {FailedFields}. First message: {FirstMessage}",
                errorIssues.Count, failedFields, messages.FirstOrDefault());
            return Fail(Array.Empty<DnsmasqManagedBackup>(), EffectiveConfigSaveResult.ErrorCodes.SemanticValidationFailed, userMessage);
        }

        var optionFreshness = EffectiveConfigSaveConflictDetector.CheckOptions(set, plan.OptionChanges);
        if (!optionFreshness.IsCurrent)
            return FailForConflict(optionFreshness);

        if (plan.ManagedHostsChange != null)
        {
            var hostsFreshness = EffectiveConfigSaveConflictDetector.CheckManagedHosts(plan.ManagedHostsChange);
            if (!hostsFreshness.IsCurrent)
                return FailForConflict(hostsFreshness);
        }

        // dnsmasq does not re-read .conf includes on SIGHUP. A managed option write therefore
        // must have a real restart available before we create backups or modify disk. Hosts-only
        // edits can use ReloadCommand; when that is absent, a configured restart is also safe.
        var applyWithRestart = plan.OptionChanges.Count > 0 || !ReloadCommandConfigured;
        if (plan.OptionChanges.Count > 0 && !RestartCommandConfigured)
        {
            const string message =
                "Cannot save dnsmasq configuration changes: Dnsmasq:RestartCommand must be configured " +
                "because dnsmasq must restart to re-read managed .conf files. ReloadCommand/SIGHUP cannot apply these changes.";
            _logger.LogWarning(message);
            return Fail(Array.Empty<DnsmasqManagedBackup>(), EffectiveConfigSaveResult.ErrorCodes.RestartCommandRequired, message);
        }

        if (plan.OptionChanges.Count == 0 && plan.ManagedHostsChange != null &&
            !ReloadCommandConfigured && !RestartCommandConfigured)
        {
            const string message =
                "Cannot save managed Hosts changes: configure Dnsmasq:ReloadCommand, or Dnsmasq:RestartCommand, " +
                "so dnsmasq can apply the updated hosts data.";
            _logger.LogWarning(message);
            return Fail(Array.Empty<DnsmasqManagedBackup>(), EffectiveConfigSaveResult.ErrorCodes.ApplyCommandRequired, message);
        }

        IReadOnlyList<OriginalTargetState> originalTargets;
        IReadOnlyList<DnsmasqManagedBackup> backups;
        try
        {
            // Capture every target, including a hosts file that a managed-config write can
            // create implicitly. Snapshots include original metadata as well as bytes.
            originalTargets = await CaptureOriginalTargetsAsync(plan.Targets, ct);
            backups = await CreateBackupsAsync(originalTargets, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not create a complete pre-write snapshot");
            return Fail(Array.Empty<DnsmasqManagedBackup>(), EffectiveConfigSaveResult.ErrorCodes.WriteFailed,
                $"Save was not started because a safe file snapshot could not be created. {ex.Message}");
        }

        try
        {
            if (plan.OptionChanges.Count > 0)
                await _configService.ApplyEffectiveConfigChangesAsync(optionWriteChanges, ct);
            if (plan.ManagedHostsChange != null)
            {
                await _hostsFileService.WriteAsync(plan.ManagedHostsChange.NewEntries, ct);
                _logger.LogInformation("Managed hosts file written, {Count} entries", plan.ManagedHostsChange.NewEntries.Count);
            }
            // Config changes can enable/disable or retarget read-only host sources even when
            // the managed hosts entries themselves did not change.
            _hostsCache?.Invalidate();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write effective config or managed hosts");
            var rollback = await RestoreOriginalTargetsAsync(originalTargets);
            _configSetCache.Invalidate();
            _hostsCache?.Invalidate();
            return new EffectiveConfigSaveResult(
                backups,
                Saved: false,
                Validated: false,
                ValidationExitCode: -1,
                ValidationStdOut: null,
                ValidationStdErr: null,
                Restarted: false,
                RestartExitCode: -1,
                RestartStdOut: null,
                RestartStdErr: null,
                ErrorCode: EffectiveConfigSaveResult.ErrorCodes.WriteFailed,
                UserMessage: rollback.Success
                    ? $"Save failed and partial changes were restored automatically. {ex.Message}"
                    : $"Save failed and automatic rollback also failed: {rollback.Error} Original error: {ex.Message}")
            {
                RolledBack = rollback.Success,
                PreviousDaemonStateRecovered = rollback.Success,
                ManualRecoveryRequired = !rollback.Success
            };
        }

        ConfigValidationResult validateResult;
        try
        {
            validateResult = await _validationService.ValidateAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Validation could not complete after files were written");
            _operationCoordinator?.BlockFurtherOperations(ValidationCompletionUncertainReason);
            var rollback = await RestoreOriginalTargetsAsync(originalTargets);
            _configSetCache.Invalidate();
            _hostsCache?.Invalidate();
            return new EffectiveConfigSaveResult(
                backups,
                Saved: !rollback.Success,
                Validated: false,
                ValidationExitCode: -1,
                ValidationStdOut: null,
                ValidationStdErr: ex.Message,
                Restarted: false,
                RestartExitCode: -1,
                RestartStdOut: null,
                RestartStdErr: null,
                ErrorCode: EffectiveConfigSaveResult.ErrorCodes.ValidateFailed,
                UserMessage: rollback.Success
                    ? "Validation could not complete safely. Changes were restored automatically, but manual recovery is required before another operation."
                    : $"Validation could not complete safely and automatic rollback also failed: {rollback.Error}")
            {
                RolledBack = rollback.Success,
                PreviousDaemonStateRecovered = false,
                ManualRecoveryRequired = true,
                ValidationCancelled = ex is OperationCanceledException,
                ValidationCleanupCompleted = false
            };
        }

        var validationCleanupConfirmed = validateResult.CleanupCompleted;
        if (!validationCleanupConfirmed)
        {
            _logger.LogError(
                "Changes were saved but validation did not reach a trustworthy process-completion boundary; blocking further DNS operations");
            _operationCoordinator?.BlockFurtherOperations(ValidationCompletionUncertainReason);
        }

        if (!validateResult.Success || !validationCleanupConfirmed ||
            validateResult.TimedOut || validateResult.Cancelled)
        {
            _logger.LogWarning("Changes saved but validation failed: exit {ExitCode}, stderr: {Stderr}", validateResult.ExitCode, validateResult.StdErr);
            var rollback = await RestoreOriginalTargetsAsync(originalTargets);
            _configSetCache.Invalidate();
            _hostsCache?.Invalidate();

            var automaticRecoverySucceeded = rollback.Success && validationCleanupConfirmed;
            return new EffectiveConfigSaveResult(
                backups,
                Saved: !rollback.Success,
                Validated: false,
                ValidationExitCode: validateResult.ExitCode,
                ValidationStdOut: validateResult.StdOut,
                ValidationStdErr: validateResult.StdErr,
                Restarted: false,
                RestartExitCode: -1,
                RestartStdOut: null,
                RestartStdErr: null,
                ErrorCode: EffectiveConfigSaveResult.ErrorCodes.ValidateFailed,
                UserMessage: validationCleanupConfirmed
                    ? rollback.Success
                        ? "Validation failed. Changes were restored automatically; your draft is still available to correct."
                        : $"Saved, but validation failed and automatic rollback also failed: {rollback.Error}"
                    : rollback.Success
                        ? "Validation process cleanup could not be confirmed. Changes were restored automatically, but manual recovery is required before another operation."
                        : $"Validation process cleanup could not be confirmed and automatic rollback also failed: {rollback.Error}")
            {
                RolledBack = rollback.Success,
                PreviousDaemonStateRecovered = automaticRecoverySucceeded,
                ManualRecoveryRequired = !automaticRecoverySucceeded,
                ValidationTimedOut = validateResult.TimedOut,
                ValidationCancelled = validateResult.Cancelled,
                ValidationCleanupCompleted = validateResult.CleanupCompleted
            };
        }

        var applyResult = await ApplyDnsmasqAsync(applyWithRestart, ct);
        if (!applyResult.Success)
        {
            var operation = applyWithRestart ? "restart" : "reload";
            _logger.LogWarning(
                "Changes were saved but dnsmasq {Operation} command failed: exit {ExitCode}, stderr: {Stderr}",
                operation,
                applyResult.ExitCode,
                applyResult.StdErr);
            var rollback = await RestoreOriginalTargetsAsync(originalTargets);
            _configSetCache.Invalidate();
            _hostsCache?.Invalidate();

            ReloadResult? rollbackApply = null;
            if (rollback.Success && applyResult.CanRetrySafely)
                rollbackApply = await ApplyDnsmasqForRecoveryAsync(applyWithRestart);

            var fullyRecovered = rollback.Success && rollbackApply is { Success: true };
            return new EffectiveConfigSaveResult(
                backups,
                Saved: !rollback.Success,
                Validated: true,
                ValidationExitCode: 0,
                ValidationStdOut: validateResult.StdOut,
                ValidationStdErr: validateResult.StdErr,
                Restarted: false,
                RestartExitCode: applyResult.ExitCode,
                RestartStdOut: applyResult.StdOut,
                RestartStdErr: AppendRollbackStatus(applyResult.StdErr, rollback, rollbackApply, applyWithRestart),
                ErrorCode: applyWithRestart
                    ? EffectiveConfigSaveResult.ErrorCodes.RestartFailed
                    : EffectiveConfigSaveResult.ErrorCodes.ReloadFailed,
                UserMessage: rollback.Success
                    ? $"Dnsmasq {operation} failed. Changes were restored automatically; your draft is still available to correct."
                    : $"Saved and validated, but dnsmasq {operation} failed and automatic rollback also failed: {rollback.Error}")
            {
                RolledBack = rollback.Success,
                PreviousDaemonStateRecovered = fullyRecovered,
                ManualRecoveryRequired = !fullyRecovered,
                ValidationTimedOut = validateResult.TimedOut,
                ValidationCancelled = validateResult.Cancelled,
                ValidationCleanupCompleted = validateResult.CleanupCompleted
            };
        }

        return new EffectiveConfigSaveResult(
            backups,
            Saved: true,
            Validated: true,
            ValidationExitCode: 0,
            ValidationStdOut: validateResult.StdOut,
            ValidationStdErr: validateResult.StdErr,
            Restarted: applyWithRestart,
            RestartExitCode: applyResult.ExitCode,
            RestartStdOut: applyResult.StdOut,
            RestartStdErr: applyResult.StdErr,
            ErrorCode: null,
            UserMessage: applyWithRestart
                ? "Saved, validated, and dnsmasq restarted."
                : "Saved, validated, and dnsmasq reloaded.")
        {
            Reloaded = !applyWithRestart,
            ValidationTimedOut = validateResult.TimedOut,
            ValidationCancelled = validateResult.Cancelled,
            ValidationCleanupCompleted = validateResult.CleanupCompleted
        };
    }

    /// <inheritdoc />
    public async Task<EffectiveConfigRestoreResult> RestoreAsync(
        IReadOnlyList<DnsmasqManagedBackup> backups,
        CancellationToken ct = default)
    {
        try
        {
            return _operationCoordinator == null
                ? await RestoreCoreAsync(backups, ct)
                : await _operationCoordinator.ExecuteAsync(operationCt => RestoreCoreAsync(backups, operationCt), ct);
        }
        catch (DnsmasqOperationsBlockedException ex)
        {
            return new EffectiveConfigRestoreResult(false, false, -1, ex.Message, ex.Message) { ManualRecoveryRequired = true };
        }
    }

    private async Task<EffectiveConfigRestoreResult> RestoreCoreAsync(
        IReadOnlyList<DnsmasqManagedBackup> backups,
        CancellationToken ct)
    {
        if (backups == null || backups.Count == 0)
        {
            _logger.LogWarning("Restore skipped: no backups provided");
            return new EffectiveConfigRestoreResult(
                false, false, -1, null, "No backups available.");
        }

        if (backups.GroupBy(backup => Path.GetFullPath(backup.TargetPath), StringComparer.Ordinal).Any(group => group.Count() > 1))
            return new EffectiveConfigRestoreResult(false, false, -1, null, "A restore request contains the same target more than once.");

        var restoreSnapshots = new Dictionary<string, FileSnapshot>(StringComparer.Ordinal);
        IReadOnlyList<OriginalTargetState> currentTargets;
        try
        {
            foreach (var backup in backups.Where(backup => backup.TargetExisted))
            {
                if (string.IsNullOrWhiteSpace(backup.BackupPath))
                    return new EffectiveConfigRestoreResult(false, false, -1, null, $"Backup is missing for {backup.TargetPath}.");
                if (string.IsNullOrWhiteSpace(backup.MetadataPath))
                    return new EffectiveConfigRestoreResult(false, false, -1, null,
                        $"Backup metadata is missing for {backup.TargetPath}; refusing to restore with backup-file permissions.");

                var contentSnapshot = await AtomicFileWriter.CaptureSnapshotAsync(backup.BackupPath, ct);
                if (!contentSnapshot.Existed || contentSnapshot.Content is null)
                    return new EffectiveConfigRestoreResult(false, false, -1, null, $"Backup file not found: {backup.BackupPath}");
                var targetMetadata = await AtomicFileWriter.ReadMetadataManifestAsync(backup.MetadataPath, ct);
                var targetPath = Path.GetFullPath(backup.TargetPath);
                restoreSnapshots[targetPath] = new FileSnapshot(targetPath, true, contentSnapshot.Content, targetMetadata);
            }

            currentTargets = await CaptureOriginalTargetsAsync(
                backups.Select(backup => new DnsmasqManagedWriteTarget(backup.Kind, backup.TargetPath)), ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Restore preflight failed");
            return new EffectiveConfigRestoreResult(false, false, -1, ex.Message, "Restore was not started because its files could not be verified safely.");
        }

        // A managed .conf backup changes dnsmasq configuration, so it has the same full-restart
        // requirement as a normal option save. A hosts-only backup may use the lightweight reload.
        var restoreIncludesConfig = backups.Any(b => b.Kind == DnsmasqManagedTargetKind.ManagedConfig);
        if (restoreIncludesConfig && !RestartCommandConfigured)
        {
            const string message =
                "Cannot restore managed dnsmasq configuration: Dnsmasq:RestartCommand must be configured " +
                "because restored .conf files require a full restart.";
            _logger.LogWarning(message);
            return new EffectiveConfigRestoreResult(false, false, -1, message, message);
        }

        if (!restoreIncludesConfig && !ReloadCommandConfigured && !RestartCommandConfigured)
        {
            const string message =
                "Cannot restore managed Hosts data: configure Dnsmasq:ReloadCommand or Dnsmasq:RestartCommand " +
                "so dnsmasq can apply the restored hosts data.";
            _logger.LogWarning(message);
            return new EffectiveConfigRestoreResult(false, false, -1, message, message);
        }

        var restoreWithRestart = restoreIncludesConfig || !ReloadCommandConfigured;

        try
        {
            foreach (var backup in backups)
            {
                if (backup.TargetExisted)
                {
                    var replacement = restoreSnapshots[Path.GetFullPath(backup.TargetPath)];
                    await AtomicFileWriter.RestoreSnapshotAsync(replacement, ct);
                    _logger.LogInformation("Restored {Kind} from backup: {BackupPath} -> {TargetPath}", backup.Kind, backup.BackupPath, backup.TargetPath);
                }
                else
                {
                    await AtomicFileWriter.RestoreSnapshotAsync(
                        new FileSnapshot(Path.GetFullPath(backup.TargetPath), false, null, null), ct);
                    _logger.LogInformation("Removed {Kind} created after the snapshot: {TargetPath}", backup.Kind, backup.TargetPath);
                }
            }
        }
        catch (Exception ex)
        {
            var rollback = await RestoreOriginalTargetsAsync(currentTargets);
            return new EffectiveConfigRestoreResult(
                false,
                false,
                -1,
                ex.Message,
                rollback.Success
                    ? "Restore failed and the state immediately before restore was recovered."
                    : $"Restore failed and the pre-restore state could not be fully recovered: {rollback.Error}")
            {
                RolledBack = rollback.Success,
                ManualRecoveryRequired = !rollback.Success
            };
        }

        _configSetCache.Invalidate();
        _hostsCache?.Invalidate();

        ConfigValidationResult validation;
        try
        {
            validation = await _validationService.ValidateAsync(ct);
        }
        catch (Exception ex)
        {
            _operationCoordinator?.BlockFurtherOperations(ValidationCompletionUncertainReason);
            var rollback = await RestoreOriginalTargetsAsync(currentTargets);
            return new EffectiveConfigRestoreResult(false, false, -1, ex.Message,
                rollback.Success
                    ? "Validation could not complete safely. The state immediately before restore was recovered, but manual recovery is required before another operation."
                    : $"Validation could not complete safely and the pre-restore state could not be fully recovered: {rollback.Error}")
            {
                RolledBack = rollback.Success,
                PreviousDaemonStateRecovered = false,
                ManualRecoveryRequired = true,
                ValidationCancelled = ex is OperationCanceledException,
                ValidationCleanupCompleted = false
            };
        }

        var validationCleanupConfirmed = validation.CleanupCompleted;
        if (!validationCleanupConfirmed)
        {
            _logger.LogError(
                "Restored files were validated without a trustworthy process-completion boundary; blocking further DNS operations");
            _operationCoordinator?.BlockFurtherOperations(ValidationCompletionUncertainReason);
        }

        if (!validation.Success || !validationCleanupConfirmed ||
            validation.TimedOut || validation.Cancelled)
        {
            var rollback = await RestoreOriginalTargetsAsync(currentTargets);
            var automaticRecoverySucceeded = rollback.Success && validationCleanupConfirmed;
            return new EffectiveConfigRestoreResult(false, false, validation.ExitCode, validation.StdErr,
                validationCleanupConfirmed
                    ? rollback.Success
                        ? "The backup failed validation; the state immediately before restore was recovered."
                        : $"The backup failed validation and the pre-restore state could not be fully recovered: {rollback.Error}"
                    : rollback.Success
                        ? "Validation process cleanup could not be confirmed. The state immediately before restore was recovered, but manual recovery is required before another operation."
                        : $"Validation process cleanup could not be confirmed and the pre-restore state could not be fully recovered: {rollback.Error}")
            {
                RolledBack = rollback.Success,
                PreviousDaemonStateRecovered = automaticRecoverySucceeded,
                ManualRecoveryRequired = !automaticRecoverySucceeded,
                ValidationTimedOut = validation.TimedOut,
                ValidationCancelled = validation.Cancelled,
                ValidationCleanupCompleted = validation.CleanupCompleted
            };
        }

        var applyResult = await ApplyDnsmasqAsync(restoreWithRestart, ct);
        var restoreOperation = restoreWithRestart ? "restart" : "reload";
        if (!applyResult.Success)
        {
            _logger.LogWarning(
                "Restore apply failed: dnsmasq {Operation} command exited {ExitCode}: {Stderr}",
                restoreOperation,
                applyResult.ExitCode,
                applyResult.StdErr);

            var rollback = await RestoreOriginalTargetsAsync(currentTargets);
            var rollbackApply = rollback.Success && applyResult.CanRetrySafely
                ? await ApplyDnsmasqForRecoveryAsync(restoreWithRestart) : null;
            var recovered = rollback.Success && rollbackApply is { Success: true };
            return new EffectiveConfigRestoreResult(
                false,
                false,
                applyResult.ExitCode,
                AppendRollbackStatus(applyResult.StdErr, rollback, rollbackApply, restoreWithRestart),
                recovered
                    ? $"Dnsmasq {restoreOperation} failed; the state immediately before restore was recovered."
                    : $"Dnsmasq {restoreOperation} failed and recovery needs attention.")
            {
                RolledBack = rollback.Success,
                PreviousDaemonStateRecovered = recovered,
                ManualRecoveryRequired = !recovered,
                ValidationTimedOut = validation.TimedOut,
                ValidationCancelled = validation.Cancelled,
                ValidationCleanupCompleted = validation.CleanupCompleted
            };
        }

        return new EffectiveConfigRestoreResult(
            Restored: true,
            Restarted: restoreWithRestart && applyResult.Success,
            RestartExitCode: applyResult.ExitCode,
            RestartStdErr: applyResult.StdErr,
            UserMessage: applyResult.Success
                ? restoreWithRestart
                    ? "Backups restored, validated, and dnsmasq restarted."
                    : "Backups restored, validated, and dnsmasq reloaded."
                : $"Backups restored, but the dnsmasq {restoreOperation} command failed.")
        {
            Reloaded = !restoreWithRestart && applyResult.Success,
            ValidationTimedOut = validation.TimedOut,
            ValidationCancelled = validation.Cancelled,
            ValidationCleanupCompleted = validation.CleanupCompleted
        };
    }

    private static EffectiveConfigSaveResult Fail(
        IReadOnlyList<DnsmasqManagedBackup> backups,
        string errorCode,
        string userMessage) =>
        new(backups, false, false, -1, null, null, false, -1, null, null, errorCode, userMessage);

    private static EffectiveConfigSaveResult FailForConflict(EffectiveConfigSaveConflictCheck check)
    {
        if (!string.IsNullOrWhiteSpace(check.VerificationFailure))
        {
            return Fail(
                Array.Empty<DnsmasqManagedBackup>(),
                EffectiveConfigSaveResult.ErrorCodes.StaleDraftConflict,
                $"{check.VerificationFailure} Refresh the page and review the current settings before saving.");
        }

        var fields = check.ConflictingFields;
        var subject = fields.Count switch
        {
            0 => "The configuration",
            1 when string.Equals(fields[0], "managed hosts", StringComparison.Ordinal) => "The managed Hosts file",
            1 => $"The current value of {fields[0]}",
            _ => $"The current values of {string.Join(", ", fields.Take(5))}",
        };
        return Fail(
            Array.Empty<DnsmasqManagedBackup>(),
            EffectiveConfigSaveResult.ErrorCodes.StaleDraftConflict,
            $"{subject} changed outside this draft. Refresh the page, review the current settings, then reapply your changes.");
    }

    private static DnsmasqSaveWritePlan BuildWritePlan(
        IReadOnlyList<PendingDnsmasqChange> changes,
        string managedConfigPath,
        string? managedHostsPath)
    {
        var optionChanges = changes.OfType<PendingOptionChange>().ToList();
        var hostsChange = changes.OfType<PendingManagedHostsChange>().FirstOrDefault();
        var targets = new List<DnsmasqManagedWriteTarget>();
        if (optionChanges.Count > 0 && !string.IsNullOrWhiteSpace(managedConfigPath))
        {
            targets.Add(new DnsmasqManagedWriteTarget(DnsmasqManagedTargetKind.ManagedConfig, managedConfigPath));
            // The managed config writer keeps an addn-hosts invariant and may create this
            // file. Track it in the transaction even when its entries were not edited.
            if (!string.IsNullOrWhiteSpace(managedHostsPath))
                targets.Add(new DnsmasqManagedWriteTarget(DnsmasqManagedTargetKind.ManagedHosts, managedHostsPath));
        }
        if (hostsChange != null)
        {
            if (!targets.Any(t => string.Equals(t.TargetPath, hostsChange.ManagedHostsFilePath, StringComparison.Ordinal)))
                targets.Add(new DnsmasqManagedWriteTarget(DnsmasqManagedTargetKind.ManagedHosts, hostsChange.ManagedHostsFilePath));
        }
        return new DnsmasqSaveWritePlan(optionChanges, hostsChange, targets);
    }

    private static async Task<IReadOnlyList<OriginalTargetState>> CaptureOriginalTargetsAsync(
        IEnumerable<DnsmasqManagedWriteTarget> targets,
        CancellationToken ct)
    {
        var result = new List<OriginalTargetState>();
        foreach (var target in targets)
        {
            var path = Path.GetFullPath(target.TargetPath);
            var snapshot = await AtomicFileWriter.CaptureSnapshotAsync(path, ct);
            result.Add(new OriginalTargetState(target with { TargetPath = path }, snapshot));
        }
        return result;
    }

    private static async Task<IReadOnlyList<DnsmasqManagedBackup>> CreateBackupsAsync(
        IReadOnlyList<OriginalTargetState> originals,
        CancellationToken ct)
    {
        var list = new List<DnsmasqManagedBackup>();
        var timestamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        foreach (var original in originals)
        {
            if (!original.Snapshot.Existed)
            {
                list.Add(new DnsmasqManagedBackup(original.Target.Kind, original.Target.TargetPath, "", TargetExisted: false));
                continue;
            }

            // dnsmasq conf-dir discovery is non-recursive and ignores dot-prefixed direct
            // entries. Keep backups in a hidden child and use non-.conf filenames so they can
            // never become a managed include even when the target lives in a conf-dir.
            var directory = Path.Combine(Path.GetDirectoryName(original.Target.TargetPath)!, ".dnsmasq-webui-backups");
            AtomicFileWriter.EnsurePrivateDirectory(directory);
            var backupPath = Path.Combine(
                directory,
                $"{timestamp}-{original.Target.Kind}-{Guid.NewGuid():N}.snapshot");
            var metadataPath = backupPath + ".metadata.json";
            // The content backup retains its own safe metadata, while the adjacent manifest
            // records the original target metadata. Restore must use the latter: backup files
            // are storage artifacts and must never dictate target permissions or ownership.
            await AtomicFileWriter.RestoreSnapshotAsync(original.Snapshot with { Path = backupPath }, ct);
            await AtomicFileWriter.WriteMetadataManifestAsync(metadataPath, original.Snapshot.Metadata!, ct);
            list.Add(new DnsmasqManagedBackup(
                original.Target.Kind,
                original.Target.TargetPath,
                backupPath,
                MetadataPath: metadataPath));
        }
        return list;
    }

    private bool RestartCommandConfigured => _applyCommandExecutor?.RestartCommandConfigured ?? _reloadService.RestartCommandConfigured;

    private bool ReloadCommandConfigured => _applyCommandExecutor?.ReloadCommandConfigured ?? _reloadService.ReloadCommandConfigured;

    private async Task<ReloadResult> ApplyDnsmasqAsync(bool restart, CancellationToken ct)
    {
        try
        {
            return await (_applyCommandExecutor != null
                ? restart ? _applyCommandExecutor.RestartAsync(ct) : _applyCommandExecutor.ReloadAsync(ct)
                : restart ? _reloadService.RestartAsync(ct) : _reloadService.ReloadAsync(ct));
        }
        catch (Exception ex)
        {
            // A thrown apply has no confirmed process-completion boundary. Still restore files,
            // but never launch a potentially overlapping recovery command.
            _operationCoordinator?.BlockFurtherOperations(
                "DNS apply completion could not be confirmed. Check the daemon and restart the UI before trying again.");
            return new ReloadResult(false, -1, null, ex.Message) { CleanupCompleted = false };
        }
    }

    private async Task<ReloadResult> ApplyDnsmasqForRecoveryAsync(bool restart)
    {
        using var recovery = new CancellationTokenSource(_recoveryTimeout);
        return await ApplyDnsmasqAsync(restart, recovery.Token);
    }

    /// <summary>
    /// Restores every target observed before a transaction, using a fresh bounded recovery token
    /// rather than a caller token which may already be cancelled. All targets are attempted so a
    /// single error never hides other recovery work.
    /// </summary>
    private async Task<(bool Success, string? Error)> RestoreOriginalTargetsAsync(
        IReadOnlyList<OriginalTargetState> originalTargets)
    {
        var result = await FileRecovery.RestoreAllAsync(originalTargets.Select(target => target.Snapshot), _recoveryTimeout, _logger);
        _configSetCache.Invalidate();
        _hostsCache?.Invalidate();
        return result;
    }

    private static string? AppendRollbackStatus(
        string? originalError,
        (bool Success, string? Error) rollback,
        ReloadResult? rollbackApply,
        bool rollbackWithRestart)
    {
        var messages = new List<string>();
        if (!string.IsNullOrWhiteSpace(originalError))
            messages.Add(originalError.Trim());
        if (!rollback.Success)
            messages.Add($"Automatic rollback failed: {rollback.Error}");
        else if (rollbackApply is { Success: false })
            messages.Add($"Files were restored, but dnsmasq could not {GetApplyOperation(rollbackWithRestart)} the known-good state: {rollbackApply.StdErr}");
        else if (rollback.Success)
            messages.Add("Files were restored automatically.");
        return messages.Count == 0 ? null : string.Join(Environment.NewLine, messages);
    }

    private static string GetApplyOperation(bool restart) => restart ? "restart" : "reload";

    private sealed record OriginalTargetState(DnsmasqManagedWriteTarget Target, FileSnapshot Snapshot);
}
