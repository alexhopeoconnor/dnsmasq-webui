using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Config;
using System.Runtime.Versioning;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Config.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Hosts.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Reload.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Validation.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Version.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Metadata;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Validation;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Validation.Abstractions;
using DnsmasqWebUI.Models.Config;
using DnsmasqWebUI.Models.Contracts;
using DnsmasqWebUI.Models.Dhcp;
using DnsmasqWebUI.Models.Dnsmasq;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;
using DnsmasqWebUI.Models.Hosts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DnsmasqWebUI.Tests.Services.EffectiveConfig;

[SupportedOSPlatform("linux")]
public class EffectiveConfigSaveServiceRollbackTests
{
    [Fact]
    public async Task SaveAsync_WhenValidationFails_RestoresExistingConfigAndRemovesNewManagedHostsFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), "dnsmasq-save-rollback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        ConfigSetCache? cache = null;

        try
        {
            var mainPath = Path.Combine(directory, "dnsmasq.conf");
            File.WriteAllText(mainPath, "port=53\n");
            var options = Options.Create(new DnsmasqOptions
            {
                MainConfigPath = mainPath,
                ManagedFileName = "zz-managed.conf",
                ManagedHostsFileName = "zz-managed.hosts"
            });
            cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
            var setService = new DnsmasqConfigSetService(cache);
            var set = await setService.GetConfigSetAsync();
            var originalManagedConfig = "# existing managed configuration\nport=53\n";
            File.WriteAllText(set.ManagedFilePath!, originalManagedConfig);
            var originalMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
            File.SetUnixFileMode(set.ManagedFilePath!, originalMode);
            Assert.False(File.Exists(set.ManagedHostsFilePath!));

            var saveService = new EffectiveConfigSaveService(
                setService,
                new DnsmasqConfigService(setService, cache, NullLogger<DnsmasqConfigService>.Instance),
                cache,
                new NoopHostsFileService(),
                new StubValidationService(success: false),
                new EffectiveConfigSemanticValidationService(new OptionSemanticValidator(Array.Empty<IOptionSemanticHandler>())),
                new UnexpectedReloadService(),
                new StubVersionService(SupportedVersion()),
                NullLogger<EffectiveConfigSaveService>.Instance);

            var result = await saveService.SaveAsync(
            [
                new PendingOptionChange(
                    EffectiveConfigSections.SectionResolver,
                    DnsmasqConfKeys.Port,
                    "53",
                    "5353",
                    set.ManagedFilePath)
            ]);

            Assert.False(result.Saved);
            Assert.True(result.RolledBack);
            Assert.Equal(EffectiveConfigSaveResult.ErrorCodes.ValidateFailed, result.ErrorCode);
            Assert.Equal(originalManagedConfig, File.ReadAllText(set.ManagedFilePath!));
            Assert.Equal(originalMode, File.GetUnixFileMode(set.ManagedFilePath!));
            Assert.False(File.Exists(set.ManagedHostsFilePath!));
            Assert.Equal(2, result.Backups.Count);
            Assert.Contains(result.Backups, backup =>
                backup.Kind == DnsmasqManagedTargetKind.ManagedConfig && backup.TargetExisted && File.Exists(backup.BackupPath));
            Assert.Contains(result.Backups, backup =>
                backup.Kind == DnsmasqManagedTargetKind.ManagedHosts && !backup.TargetExisted && string.IsNullOrEmpty(backup.BackupPath));
        }
        finally
        {
            cache?.Dispose();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_WhenHostsWriteThrows_RestoresOriginalMetadataAndImplicitHostsAbsence()
    {
        var directory = Path.Combine(Path.GetTempPath(), "dnsmasq-save-write-rollback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        ConfigSetCache? cache = null;
        try
        {
            var mainPath = Path.Combine(directory, "dnsmasq.conf");
            File.WriteAllText(mainPath, "port=53\n");
            var options = Options.Create(new DnsmasqOptions
            {
                MainConfigPath = mainPath,
                ManagedFileName = "zz-managed.conf",
                ManagedHostsFileName = "zz-managed.hosts"
            });
            cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
            var setService = new DnsmasqConfigSetService(cache);
            var set = await setService.GetConfigSetAsync();
            const string originalManagedConfig = "# before save\nport=53\n";
            File.WriteAllText(set.ManagedFilePath!, originalManagedConfig);
            var originalMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
            File.SetUnixFileMode(set.ManagedFilePath!, originalMode);

            var service = new EffectiveConfigSaveService(
                setService,
                new DnsmasqConfigService(setService, cache, NullLogger<DnsmasqConfigService>.Instance),
                cache,
                new ThrowingHostsFileService(),
                new StubValidationService(success: true),
                new EffectiveConfigSemanticValidationService(new OptionSemanticValidator(Array.Empty<IOptionSemanticHandler>())),
                new UnexpectedReloadService(),
                new StubVersionService(SupportedVersion()),
                NullLogger<EffectiveConfigSaveService>.Instance);

            var result = await service.SaveAsync(
            [
                new PendingOptionChange(
                    EffectiveConfigSections.SectionResolver,
                    DnsmasqConfKeys.Port,
                    "53",
                    "5353",
                    set.ManagedFilePath),
                new PendingManagedHostsChange(
                    [],
                    [new HostEntry { Address = "192.0.2.10", Names = ["failed-host"], Id = "192.0.2.10|failed-host" }],
                    set.ManagedHostsFilePath!)
            ]);

            Assert.False(result.Saved);
            Assert.True(result.RolledBack);
            Assert.Equal(EffectiveConfigSaveResult.ErrorCodes.WriteFailed, result.ErrorCode);
            Assert.Equal(originalManagedConfig, File.ReadAllText(set.ManagedFilePath!));
            Assert.Equal(originalMode, File.GetUnixFileMode(set.ManagedFilePath!));
            Assert.False(File.Exists(set.ManagedHostsFilePath!));
        }
        finally
        {
            cache?.Dispose();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_WhenValidationThrows_RestoresFilesAndBlocksForManualRecovery()
    {
        var directory = Path.Combine(Path.GetTempPath(), "dnsmasq-save-validation-throw-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        ConfigSetCache? cache = null;
        try
        {
            var mainPath = Path.Combine(directory, "dnsmasq.conf");
            File.WriteAllText(mainPath, "port=53\n");
            var options = Options.Create(new DnsmasqOptions
            {
                MainConfigPath = mainPath,
                ManagedFileName = "zz-managed.conf",
                ManagedHostsFileName = "zz-managed.hosts"
            });
            cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
            var setService = new DnsmasqConfigSetService(cache);
            var set = await setService.GetConfigSetAsync();
            const string originalManagedConfig = "# before validation failure\nport=53\n";
            File.WriteAllText(set.ManagedFilePath!, originalManagedConfig);

            using var coordinator = new DnsmasqOperationCoordinator();
            var service = new EffectiveConfigSaveService(
                setService,
                new DnsmasqConfigService(setService, cache, NullLogger<DnsmasqConfigService>.Instance),
                cache,
                new NoopHostsFileService(),
                new ThrowingValidationService(),
                new EffectiveConfigSemanticValidationService(new OptionSemanticValidator(Array.Empty<IOptionSemanticHandler>())),
                new UnexpectedReloadService(),
                new StubVersionService(SupportedVersion()),
                NullLogger<EffectiveConfigSaveService>.Instance,
                operationCoordinator: coordinator);

            var changes = new List<PendingDnsmasqChange>
            {
                new PendingOptionChange(
                    EffectiveConfigSections.SectionResolver,
                    DnsmasqConfKeys.Port,
                    "53",
                    "5353",
                    set.ManagedFilePath)
            };

            var result = await service.SaveAsync(changes);

            Assert.False(result.Saved);
            Assert.True(result.RolledBack);
            Assert.True(result.ManualRecoveryRequired);
            Assert.False(result.PreviousDaemonStateRecovered);
            Assert.False(result.ValidationCleanupCompleted);
            Assert.False(result.ValidationCancelled);
            Assert.Equal(originalManagedConfig, File.ReadAllText(set.ManagedFilePath!));
            Assert.NotNull(coordinator.BlockedReason);

            var next = await service.SaveAsync(changes);
            Assert.Equal(EffectiveConfigSaveResult.ErrorCodes.OperationBlocked, next.ErrorCode);
        }
        finally
        {
            cache?.Dispose();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_WhenValidationTimeoutHasConfirmedCleanup_RestoresFilesAndAllowsTheNextSave()
    {
        var directory = Path.Combine(Path.GetTempPath(), "dnsmasq-save-validation-timeout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        ConfigSetCache? cache = null;
        try
        {
            var mainPath = Path.Combine(directory, "dnsmasq.conf");
            File.WriteAllText(mainPath, "port=53\n");
            var options = Options.Create(new DnsmasqOptions
            {
                MainConfigPath = mainPath,
                ManagedFileName = "zz-managed.conf",
                ManagedHostsFileName = "zz-managed.hosts"
            });
            cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
            var setService = new DnsmasqConfigSetService(cache);
            var set = await setService.GetConfigSetAsync();
            const string originalManagedConfig = "# before timeout\nport=53\n";
            File.WriteAllText(set.ManagedFilePath!, originalManagedConfig);

            var validation = new SequenceValidationService(
                new ConfigValidationResult(false, true, 1, null, "timed out", "validation failed") { TimedOut = true, CleanupCompleted = true },
                new ConfigValidationResult(true, true, 0, null, null, "validated"));
            var reload = new SuccessfulReloadService();
            using var coordinator = new DnsmasqOperationCoordinator();
            var service = new EffectiveConfigSaveService(
                setService,
                new DnsmasqConfigService(setService, cache, NullLogger<DnsmasqConfigService>.Instance),
                cache,
                new NoopHostsFileService(),
                validation,
                new EffectiveConfigSemanticValidationService(new OptionSemanticValidator(Array.Empty<IOptionSemanticHandler>())),
                reload,
                new StubVersionService(SupportedVersion()),
                NullLogger<EffectiveConfigSaveService>.Instance,
                operationCoordinator: coordinator);

            var changes = new List<PendingDnsmasqChange>
            {
                new PendingOptionChange(
                    EffectiveConfigSections.SectionResolver,
                    DnsmasqConfKeys.Port,
                    "53",
                    "5353",
                    set.ManagedFilePath)
            };

            var first = await service.SaveAsync(changes);

            Assert.False(first.Saved);
            Assert.True(first.RolledBack);
            Assert.False(first.ManualRecoveryRequired);
            Assert.True(first.PreviousDaemonStateRecovered);
            Assert.True(first.ValidationTimedOut);
            Assert.False(first.ValidationCancelled);
            Assert.True(first.ValidationCleanupCompleted);
            Assert.Equal(originalManagedConfig, File.ReadAllText(set.ManagedFilePath!));
            Assert.Null(coordinator.BlockedReason);
            Assert.Equal(0, reload.RestartCalls);

            var second = await service.SaveAsync(changes);

            Assert.True(second.Saved);
            Assert.True(second.Validated);
            Assert.Null(second.ErrorCode);
            Assert.Equal(2, validation.Calls);
            Assert.Equal(1, reload.RestartCalls);
            Assert.Null(coordinator.BlockedReason);
        }
        finally
        {
            cache?.Dispose();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_WhenValidationCleanupIsUnconfirmedAndRollbackFails_StillBlocksAndRequiresManualRecovery()
    {
        var directory = Path.Combine(Path.GetTempPath(), "dnsmasq-save-validation-rollback-fail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        ConfigSetCache? cache = null;
        try
        {
            var mainPath = Path.Combine(directory, "dnsmasq.conf");
            File.WriteAllText(mainPath, "port=53\n");
            var options = Options.Create(new DnsmasqOptions
            {
                MainConfigPath = mainPath,
                ManagedFileName = "zz-managed.conf",
                ManagedHostsFileName = "zz-managed.hosts"
            });
            cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
            var setService = new DnsmasqConfigSetService(cache);
            var set = await setService.GetConfigSetAsync();
            File.WriteAllText(set.ManagedFilePath!, "# before rollback failure\nport=53\n");

            using var coordinator = new DnsmasqOperationCoordinator();
            var service = new EffectiveConfigSaveService(
                setService,
                new DnsmasqConfigService(setService, cache, NullLogger<DnsmasqConfigService>.Instance),
                cache,
                new NoopHostsFileService(),
                new SabotagingValidationService(set.ManagedFilePath!),
                new EffectiveConfigSemanticValidationService(new OptionSemanticValidator(Array.Empty<IOptionSemanticHandler>())),
                new UnexpectedReloadService(),
                new StubVersionService(SupportedVersion()),
                NullLogger<EffectiveConfigSaveService>.Instance,
                operationCoordinator: coordinator);

            var changes = new List<PendingDnsmasqChange>
            {
                new PendingOptionChange(
                    EffectiveConfigSections.SectionResolver,
                    DnsmasqConfKeys.Port,
                    "53",
                    "5353",
                    set.ManagedFilePath)
            };

            var result = await service.SaveAsync(changes);

            Assert.True(result.Saved);
            Assert.False(result.RolledBack);
            Assert.True(result.ManualRecoveryRequired);
            Assert.False(result.PreviousDaemonStateRecovered);
            Assert.False(result.ValidationCleanupCompleted);
            Assert.NotNull(coordinator.BlockedReason);
            Assert.Contains("rollback also failed", result.UserMessage, StringComparison.OrdinalIgnoreCase);

            var next = await service.SaveAsync(changes);
            Assert.Equal(EffectiveConfigSaveResult.ErrorCodes.OperationBlocked, next.ErrorCode);
        }
        finally
        {
            cache?.Dispose();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SaveAsync_WhenValidationReportsTimeoutOrCancellationWithSuccess_DoesNotApplyAndRestores(
        bool timedOut,
        bool cancelled)
    {
        var directory = Path.Combine(Path.GetTempPath(), "dnsmasq-save-validation-inconsistent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        ConfigSetCache? cache = null;
        try
        {
            var mainPath = Path.Combine(directory, "dnsmasq.conf");
            File.WriteAllText(mainPath, "port=53\n");
            var options = Options.Create(new DnsmasqOptions
            {
                MainConfigPath = mainPath,
                ManagedFileName = "zz-managed.conf",
                ManagedHostsFileName = "zz-managed.hosts"
            });
            cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
            var setService = new DnsmasqConfigSetService(cache);
            var set = await setService.GetConfigSetAsync();
            const string originalManagedConfig = "# before inconsistent result\nport=53\n";
            File.WriteAllText(set.ManagedFilePath!, originalManagedConfig);

            var validation = new SequenceValidationService(
                new ConfigValidationResult(true, true, 0, null, null, "validated")
                {
                    TimedOut = timedOut,
                    Cancelled = cancelled,
                    CleanupCompleted = true
                });
            var reload = new SuccessfulReloadService();
            using var coordinator = new DnsmasqOperationCoordinator();
            var service = new EffectiveConfigSaveService(
                setService,
                new DnsmasqConfigService(setService, cache, NullLogger<DnsmasqConfigService>.Instance),
                cache,
                new NoopHostsFileService(),
                validation,
                new EffectiveConfigSemanticValidationService(new OptionSemanticValidator(Array.Empty<IOptionSemanticHandler>())),
                reload,
                new StubVersionService(SupportedVersion()),
                NullLogger<EffectiveConfigSaveService>.Instance,
                operationCoordinator: coordinator);

            var result = await service.SaveAsync(
            [
                new PendingOptionChange(
                    EffectiveConfigSections.SectionResolver,
                    DnsmasqConfKeys.Port,
                    "53",
                    "5353",
                    set.ManagedFilePath)
            ]);

            Assert.False(result.Saved);
            Assert.True(result.RolledBack);
            Assert.False(result.ManualRecoveryRequired);
            Assert.Equal(EffectiveConfigSaveResult.ErrorCodes.ValidateFailed, result.ErrorCode);
            Assert.Equal(timedOut, result.ValidationTimedOut);
            Assert.Equal(cancelled, result.ValidationCancelled);
            Assert.True(result.ValidationCleanupCompleted);
            Assert.Equal(originalManagedConfig, File.ReadAllText(set.ManagedFilePath!));
            Assert.Equal(0, reload.RestartCalls);
            Assert.Null(coordinator.BlockedReason);
        }
        finally
        {
            cache?.Dispose();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static DnsmasqVersionInfo SupportedVersion() => new(
        new Version(2, 91),
        new Version(2, 91),
        ProbeSucceeded: true,
        IsSupported: true,
        "dnsmasq --version",
        null,
        new DnsmasqCompileCapabilities(true, true, true, false, new HashSet<string>(StringComparer.OrdinalIgnoreCase)));

    private sealed class StubVersionService(DnsmasqVersionInfo version) : IDnsmasqVersionService
    {
        public Task<DnsmasqVersionInfo> GetVersionInfoAsync(CancellationToken ct = default) => Task.FromResult(version);
    }

    private sealed class StubValidationService(bool success) : IConfigValidationService
    {
        public Task<ConfigValidationResult> ValidateAsync(CancellationToken ct = default) =>
            Task.FromResult(new ConfigValidationResult(success, true, success ? 0 : 1, null, null, "validation failed"));
    }

    private sealed class UnexpectedReloadService : IReloadService
    {
        public bool RestartCommandConfigured => true;
        public bool ReloadCommandConfigured => true;

        public Task<ReloadResult> ReloadAsync(CancellationToken ct = default) =>
            throw new InvalidOperationException("Reload must not be attempted after a validation failure.");

        public Task<ReloadResult> RestartAsync(CancellationToken ct = default) =>
            throw new InvalidOperationException("Restart must not be attempted after a validation failure.");
    }

    private sealed class NoopHostsFileService : IHostsFileService
    {
        public Task<IReadOnlyList<HostEntry>> ReadAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<HostEntry>>(Array.Empty<HostEntry>());

        public Task WriteAsync(IReadOnlyList<HostEntry> entries, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class ThrowingHostsFileService : IHostsFileService
    {
        public Task<IReadOnlyList<HostEntry>> ReadAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<HostEntry>>(Array.Empty<HostEntry>());

        public Task WriteAsync(IReadOnlyList<HostEntry> entries, CancellationToken ct = default) =>
            throw new IOException("managed hosts write failed");
    }

    private sealed class ThrowingValidationService : IConfigValidationService
    {
        public Task<ConfigValidationResult> ValidateAsync(CancellationToken ct = default) =>
            throw new IOException("validation completion unknown");
    }

    private sealed class SequenceValidationService : IConfigValidationService
    {
        private readonly ConfigValidationResult[] _results;
        private int _next;

        public SequenceValidationService(params ConfigValidationResult[] results) => _results = results;

        public int Calls { get; private set; }

        public Task<ConfigValidationResult> ValidateAsync(CancellationToken ct = default)
        {
            Calls++;
            var index = Math.Min(_next++, _results.Length - 1);
            return Task.FromResult(_results[index]);
        }
    }

    private sealed class SabotagingValidationService(string targetPath) : IConfigValidationService
    {
        public Task<ConfigValidationResult> ValidateAsync(CancellationToken ct = default)
        {
            // Make the original target un-restorable so the rollback genuinely fails.
            if (File.Exists(targetPath))
                File.Delete(targetPath);
            Directory.CreateDirectory(targetPath);
            return Task.FromResult(new ConfigValidationResult(
                false, true, 1, null, "validation cleanup unknown", "validation failed")
            {
                CleanupCompleted = false
            });
        }
    }

    private sealed class SuccessfulReloadService : IReloadService
    {
        public bool RestartCommandConfigured => true;
        public bool ReloadCommandConfigured => true;
        public int RestartCalls { get; private set; }

        public Task<ReloadResult> ReloadAsync(CancellationToken ct = default) =>
            Task.FromResult(new ReloadResult(true, 0, null, null));

        public Task<ReloadResult> RestartAsync(CancellationToken ct = default)
        {
            RestartCalls++;
            return Task.FromResult(new ReloadResult(true, 0, null, null));
        }
    }
}
