using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Config;
using DnsmasqWebUI.Infrastructure.Services.Common.Files;
using System.Runtime.Versioning;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Hosts.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Reload.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Validation.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Version.Abstractions;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;
using DnsmasqWebUI.Models.Hosts;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Config.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Metadata;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Validation;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Validation.Abstractions;
using DnsmasqWebUI.Models.Config;
using DnsmasqWebUI.Models.Contracts;
using DnsmasqWebUI.Models.Dhcp;
using DnsmasqWebUI.Models.Dnsmasq;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DnsmasqWebUI.Tests.Services.EffectiveConfig;

/// <summary>
/// Tests for multi-file backup/restore and managed-hosts-only save.
/// </summary>
[SupportedOSPlatform("linux")]
public class EffectiveConfigSaveServiceMultiBackupTests
{
    [Fact]
    public async Task SaveAsync_WhenManagedConfigChangesAndOnlyReloadIsConfigured_BlocksBeforeWriting()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dnsmasq-restart-contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        ConfigSetCache? cache = null;
        try
        {
            var mainPath = Path.Combine(dir, "dnsmasq.conf");
            File.WriteAllText(mainPath, "port=53\n");
            var options = Options.Create(new DnsmasqOptions
            {
                MainConfigPath = mainPath,
                ManagedFileName = "zz-managed.conf",
                ManagedHostsFileName = "zz-dnsmasq-webui.hosts"
            });
            cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
            var setService = new DnsmasqConfigSetService(cache);
            var set = await setService.GetConfigSetAsync();
            var config = new StubConfigService();
            var validation = new StubValidationService(success: true);
            var reload = new StubReloadService(
                success: true,
                restartCommandConfigured: false,
                reloadCommandConfigured: true);
            var saveService = new EffectiveConfigSaveService(
                setService,
                config,
                cache,
                new StubHostsFileService(),
                validation,
                new EffectiveConfigSemanticValidationService(new OptionSemanticValidator(Array.Empty<IOptionSemanticHandler>())),
                reload,
                new StubVersionService(CreateSupportedVersionInfo()),
                NullLogger<EffectiveConfigSaveService>.Instance);

            var result = await saveService.SaveAsync(
            [
                new PendingOptionChange(
                    EffectiveConfigSections.SectionResolver,
                    DnsmasqConfKeys.Port,
                    "53",
                    "5353",
                    mainPath)
            ]);

            Assert.False(result.Saved);
            Assert.Equal(EffectiveConfigSaveResult.ErrorCodes.RestartCommandRequired, result.ErrorCode);
            Assert.Contains("RestartCommand", result.UserMessage, StringComparison.Ordinal);
            Assert.Empty(result.Backups);
            Assert.Equal(0, config.ApplyCalls);
            Assert.Equal(0, validation.Calls);
            Assert.Equal(0, reload.RestartCalls);
            Assert.Equal(0, reload.ReloadCalls);
            Assert.False(File.Exists(set.ManagedFilePath!));
        }
        finally
        {
            cache?.Dispose();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_WhenOnlyManagedHostsChange_BacksUpManagedHostsFile_WritesHosts_ValidatesAndReloads()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dnsmasq-hosts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var mainPath = Path.Combine(dir, "dnsmasq.conf");
        ConfigSetCache? cache = null;
        try
        {
            File.WriteAllText(mainPath, "port=53\n");
            var options = Options.Create(new DnsmasqOptions
            {
                MainConfigPath = mainPath,
                ManagedFileName = "zz-managed.conf",
                ManagedHostsFileName = "zz-dnsmasq-webui.hosts"
            });
            cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
            var setService = new DnsmasqConfigSetService(cache);
            var configService = new DnsmasqConfigService(setService, cache, NullLogger<DnsmasqConfigService>.Instance);

            var set = await setService.GetConfigSetAsync();
            var managedHostsPath = set.ManagedHostsFilePath!;
            File.WriteAllText(managedHostsPath, "192.168.1.1 host1\n");

            var writtenEntries = new List<IReadOnlyList<HostEntry>>();
            var capturingHostsService = new CapturingHostsFileService(writtenEntries);

            var versionService = new StubVersionService(CreateSupportedVersionInfo());
            var semanticValidationService = new EffectiveConfigSemanticValidationService(new OptionSemanticValidator(Array.Empty<IOptionSemanticHandler>()));
            var reload = new StubReloadService(success: true);
            var saveService = new EffectiveConfigSaveService(
                setService,
                configService,
                cache,
                capturingHostsService,
                new StubValidationService(success: true),
                semanticValidationService,
                reload,
                versionService,
                NullLogger<EffectiveConfigSaveService>.Instance);

            var oldEntries = new List<HostEntry> { new() { Address = "192.168.1.1", Names = new List<string> { "host1" }, Id = "192.168.1.1|host1" } };
            var newEntries = new List<HostEntry>
            {
                new() { Address = "192.168.1.1", Names = new List<string> { "host1" }, Id = "192.168.1.1|host1" },
                new() { Address = "192.168.1.2", Names = new List<string> { "host2" }, Id = "192.168.1.2|host2" }
            };
            var changes = new List<PendingDnsmasqChange>
            {
                new PendingManagedHostsChange(oldEntries, newEntries, managedHostsPath)
            };

            var result = await saveService.SaveAsync(changes);

            Assert.True(result.Saved);
            Assert.True(result.Validated);
            Assert.False(result.Restarted);
            Assert.True(result.Reloaded);
            Assert.Null(result.ErrorCode);
            Assert.Single(result.Backups);
            Assert.Equal(DnsmasqManagedTargetKind.ManagedHosts, result.Backups[0].Kind);
            Assert.Equal(managedHostsPath, result.Backups[0].TargetPath);
            Assert.True(File.Exists(result.Backups[0].BackupPath));
            Assert.True(File.Exists(result.Backups[0].MetadataPath));
            Assert.Single(writtenEntries);
            Assert.Equal(2, writtenEntries[0].Count);
            Assert.Equal(1, reload.ReloadCalls);
            Assert.Equal(0, reload.RestartCalls);
        }
        finally
        {
            cache?.Dispose();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_WhenBackupsContainTwoTargets_RestoresBothThenReloads()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dnsmasq-restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var mainPath = Path.Combine(dir, "dnsmasq.conf");
        File.WriteAllText(mainPath, "port=53\n");
        var target1 = Path.Combine(dir, "target1.conf");
        var target2 = Path.Combine(dir, "target2.hosts");
        var backup1 = Path.Combine(dir, "backup1.bak");
        var backup2 = Path.Combine(dir, "backup2.bak");
        File.WriteAllText(target1, "original1");
        File.WriteAllText(target2, "original2");
        File.WriteAllText(backup1, "restored1");
        File.WriteAllText(backup2, "restored2");
        var metadata1 = await CreateMetadataManifestAsync(target1);
        var metadata2 = await CreateMetadataManifestAsync(target2);

        var backups = new List<DnsmasqManagedBackup>
        {
            new(DnsmasqManagedTargetKind.ManagedConfig, target1, backup1, MetadataPath: metadata1),
            new(DnsmasqManagedTargetKind.ManagedHosts, target2, backup2, MetadataPath: metadata2)
        };

        var options = Options.Create(new DnsmasqOptions { MainConfigPath = mainPath, ManagedFileName = "x.conf" });
        var cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
        var setService = new DnsmasqConfigSetService(cache);
        try
        {
            var reload = new StubReloadService(success: true);
            var saveService = new EffectiveConfigSaveService(
                setService,
                new StubConfigService(),
                cache,
                new StubHostsFileService(),
                new StubValidationService(success: true),
                new EffectiveConfigSemanticValidationService(new OptionSemanticValidator(Array.Empty<IOptionSemanticHandler>())),
                reload,
                new StubVersionService(CreateSupportedVersionInfo()),
                NullLogger<EffectiveConfigSaveService>.Instance);

            var result = await saveService.RestoreAsync(backups);

            Assert.True(result.Restored);
            Assert.True(result.Restarted);
            Assert.False(result.Reloaded);
            Assert.Equal("restored1", File.ReadAllText(target1));
            Assert.Equal("restored2", File.ReadAllText(target2));
            Assert.Equal(1, reload.RestartCalls);
            Assert.Equal(0, reload.ReloadCalls);
        }
        finally
        {
            cache.Dispose();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_WhenBackupFailsValidation_RestoresTheStateThatExistedBeforeRestore()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dnsmasq-restore-validation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var mainPath = Path.Combine(dir, "dnsmasq.conf");
        var target = Path.Combine(dir, "target.conf");
        var backup = Path.Combine(dir, "backup.snapshot");
        File.WriteAllText(mainPath, "port=53\n");
        File.WriteAllText(target, "before-restore\n");
        var originalMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        File.SetUnixFileMode(target, originalMode);
        File.WriteAllText(backup, "invalid-candidate\n");
        var metadata = await CreateMetadataManifestAsync(target);

        var options = Options.Create(new DnsmasqOptions { MainConfigPath = mainPath, ManagedFileName = "managed.conf" });
        var cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
        var setService = new DnsmasqConfigSetService(cache);
        try
        {
            var reload = new StubReloadService(success: true);
            var service = new EffectiveConfigSaveService(
                setService,
                new StubConfigService(),
                cache,
                new StubHostsFileService(),
                new StubValidationService(success: false),
                new EffectiveConfigSemanticValidationService(new OptionSemanticValidator(Array.Empty<IOptionSemanticHandler>())),
                reload,
                new StubVersionService(CreateSupportedVersionInfo()),
                NullLogger<EffectiveConfigSaveService>.Instance);

            var result = await service.RestoreAsync([new DnsmasqManagedBackup(
                DnsmasqManagedTargetKind.ManagedConfig, target, backup, MetadataPath: metadata)]);

            Assert.False(result.Restored);
            Assert.True(result.RolledBack);
            Assert.False(result.ManualRecoveryRequired);
            Assert.Equal("before-restore\n", File.ReadAllText(target));
            Assert.Equal(originalMode, File.GetUnixFileMode(target));
            Assert.Equal(0, reload.RestartCalls);
        }
        finally
        {
            cache.Dispose();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(true, false, 2)]
    [InlineData(false, false, 1)]
    [InlineData(true, true, 1)]
    public async Task RestoreAsync_WhenApplyFails_RestoresTheStateThatExistedBeforeRestore(
        bool cleanupCompleted, bool throws, int expectedApplyCalls)
    {
        var dir = Path.Combine(Path.GetTempPath(), "dnsmasq-restore-apply-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var mainPath = Path.Combine(dir, "dnsmasq.conf");
        var target = Path.Combine(dir, "target.conf");
        var backup = Path.Combine(dir, "backup.snapshot");
        File.WriteAllText(mainPath, "port=53\n");
        File.WriteAllText(target, "before-restore\n");
        var originalMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        File.SetUnixFileMode(target, originalMode);
        File.WriteAllText(backup, "candidate\n");
        var metadata = await CreateMetadataManifestAsync(target);

        var options = Options.Create(new DnsmasqOptions { MainConfigPath = mainPath, ManagedFileName = "managed.conf" });
        var cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
        var setService = new DnsmasqConfigSetService(cache);
        try
        {
            var reload = new StubReloadService(success: false, cleanupCompleted: cleanupCompleted, throws: throws);
            var service = new EffectiveConfigSaveService(
                setService,
                new StubConfigService(),
                cache,
                new StubHostsFileService(),
                new StubValidationService(success: true),
                new EffectiveConfigSemanticValidationService(new OptionSemanticValidator(Array.Empty<IOptionSemanticHandler>())),
                reload,
                new StubVersionService(CreateSupportedVersionInfo()),
                NullLogger<EffectiveConfigSaveService>.Instance);

            var result = await service.RestoreAsync([new DnsmasqManagedBackup(
                DnsmasqManagedTargetKind.ManagedConfig, target, backup, MetadataPath: metadata)]);

            Assert.False(result.Restored);
            Assert.True(result.RolledBack);
            Assert.True(result.ManualRecoveryRequired);
            Assert.Equal("before-restore\n", File.ReadAllText(target));
            Assert.Equal(originalMode, File.GetUnixFileMode(target));
            // Recovery apply is permitted only after the first command definitely completed.
            Assert.Equal(expectedApplyCalls, reload.RestartCalls);
        }
        finally
        {
            cache.Dispose();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_WhenSnapshotTargetDidNotExist_RemovesTheFileCreatedByTheSave()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dnsmasq-restore-absent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var mainPath = Path.Combine(dir, "dnsmasq.conf");
        var target = Path.Combine(dir, "created.hosts");
        File.WriteAllText(mainPath, "port=53\n");
        File.WriteAllText(target, "192.0.2.10 staged-host\n");

        var options = Options.Create(new DnsmasqOptions { MainConfigPath = mainPath, ManagedFileName = "managed.conf" });
        var cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
        var setService = new DnsmasqConfigSetService(cache);
        try
        {
            var reload = new StubReloadService(success: true);
            var service = new EffectiveConfigSaveService(
                setService,
                new StubConfigService(),
                cache,
                new StubHostsFileService(),
                new StubValidationService(success: true),
                new EffectiveConfigSemanticValidationService(new OptionSemanticValidator(Array.Empty<IOptionSemanticHandler>())),
                reload,
                new StubVersionService(CreateSupportedVersionInfo()),
                NullLogger<EffectiveConfigSaveService>.Instance);

            var result = await service.RestoreAsync(
            [
                new DnsmasqManagedBackup(
                    DnsmasqManagedTargetKind.ManagedHosts,
                    target,
                    BackupPath: "",
                    TargetExisted: false)
            ]);

            Assert.True(result.Restored);
            Assert.True(result.Reloaded);
            Assert.False(File.Exists(target));
            Assert.Equal(1, reload.ReloadCalls);
        }
        finally
        {
            cache.Dispose();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_UsesOriginalTargetManifest_NotBackupFileMetadata()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dnsmasq-restore-metadata-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var mainPath = Path.Combine(dir, "dnsmasq.conf");
        var target = Path.Combine(dir, "managed.hosts");
        var backup = Path.Combine(dir, "managed.hosts.snapshot");
        File.WriteAllText(mainPath, "port=53\n");
        File.WriteAllText(target, "before-save\n");
        var originalMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        File.SetUnixFileMode(target, originalMode);
        var metadata = await CreateMetadataManifestAsync(target);
        File.WriteAllText(backup, "from-backup\n");
        File.SetUnixFileMode(backup, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        // Simulate the state after a save: content and mode are both no longer the originals.
        File.WriteAllText(target, "after-save\n");
        File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var options = Options.Create(new DnsmasqOptions { MainConfigPath = mainPath, ManagedFileName = "managed.conf" });
        using var cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
        var service = new EffectiveConfigSaveService(
            new DnsmasqConfigSetService(cache),
            new StubConfigService(),
            cache,
            new StubHostsFileService(),
            new StubValidationService(success: true),
            new EffectiveConfigSemanticValidationService(new OptionSemanticValidator(Array.Empty<IOptionSemanticHandler>())),
            new StubReloadService(success: true),
            new StubVersionService(CreateSupportedVersionInfo()),
            NullLogger<EffectiveConfigSaveService>.Instance);

        try
        {
            var result = await service.RestoreAsync(
            [
                new DnsmasqManagedBackup(
                    DnsmasqManagedTargetKind.ManagedHosts,
                    target,
                    backup,
                    MetadataPath: metadata)
            ]);

            Assert.True(result.Restored);
            Assert.Equal("from-backup\n", File.ReadAllText(target));
            Assert.Equal(originalMode, File.GetUnixFileMode(target));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_WhenMetadataManifestIsMissing_RefusesBeforeTargetMutation()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dnsmasq-restore-missing-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var mainPath = Path.Combine(dir, "dnsmasq.conf");
        var target = Path.Combine(dir, "managed.hosts");
        var backup = Path.Combine(dir, "managed.hosts.snapshot");
        File.WriteAllText(mainPath, "port=53\n");
        File.WriteAllText(target, "current-state\n");
        File.WriteAllText(backup, "backup-state\n");

        var options = Options.Create(new DnsmasqOptions { MainConfigPath = mainPath, ManagedFileName = "managed.conf" });
        using var cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
        var reload = new StubReloadService(success: true);
        var service = new EffectiveConfigSaveService(
            new DnsmasqConfigSetService(cache),
            new StubConfigService(),
            cache,
            new StubHostsFileService(),
            new StubValidationService(success: true),
            new EffectiveConfigSemanticValidationService(new OptionSemanticValidator(Array.Empty<IOptionSemanticHandler>())),
            reload,
            new StubVersionService(CreateSupportedVersionInfo()),
            NullLogger<EffectiveConfigSaveService>.Instance);

        try
        {
            var result = await service.RestoreAsync(
            [
                new DnsmasqManagedBackup(DnsmasqManagedTargetKind.ManagedHosts, target, backup)
            ]);

            Assert.False(result.Restored);
            Assert.Contains("metadata is missing", result.UserMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("current-state\n", File.ReadAllText(target));
            Assert.Equal(0, reload.Calls);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_WhenMetadataManifestIsMalformed_RefusesBeforeTargetMutation()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dnsmasq-restore-malformed-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var mainPath = Path.Combine(dir, "dnsmasq.conf");
        var target = Path.Combine(dir, "managed.hosts");
        var backup = Path.Combine(dir, "managed.hosts.snapshot");
        var metadata = Path.Combine(dir, "managed.hosts.metadata.json");
        File.WriteAllText(mainPath, "port=53\n");
        File.WriteAllText(target, "current-state\n");
        File.WriteAllText(backup, "backup-state\n");
        File.WriteAllText(metadata, "not JSON");

        var options = Options.Create(new DnsmasqOptions { MainConfigPath = mainPath, ManagedFileName = "managed.conf" });
        using var cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
        var reload = new StubReloadService(success: true);
        var service = new EffectiveConfigSaveService(
            new DnsmasqConfigSetService(cache),
            new StubConfigService(),
            cache,
            new StubHostsFileService(),
            new StubValidationService(success: true),
            new EffectiveConfigSemanticValidationService(new OptionSemanticValidator(Array.Empty<IOptionSemanticHandler>())),
            reload,
            new StubVersionService(CreateSupportedVersionInfo()),
            NullLogger<EffectiveConfigSaveService>.Instance);

        try
        {
            var result = await service.RestoreAsync(
            [
                new DnsmasqManagedBackup(
                    DnsmasqManagedTargetKind.ManagedHosts,
                    target,
                    backup,
                    MetadataPath: metadata)
            ]);

            Assert.False(result.Restored);
            Assert.Contains("could not be verified safely", result.UserMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("current-state\n", File.ReadAllText(target));
            Assert.Equal(0, reload.Calls);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_WhenValidationCleanupIsUnconfirmed_RestoresPreRestoreStateButBlocksAndRequiresManualRecovery()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dnsmasq-restore-validation-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var mainPath = Path.Combine(dir, "dnsmasq.conf");
        var target = Path.Combine(dir, "target.conf");
        var backup = Path.Combine(dir, "backup.snapshot");
        File.WriteAllText(mainPath, "port=53\n");
        File.WriteAllText(target, "before-restore\n");
        File.WriteAllText(backup, "candidate\n");
        var metadata = await CreateMetadataManifestAsync(target);

        var options = Options.Create(new DnsmasqOptions { MainConfigPath = mainPath, ManagedFileName = "managed.conf" });
        var cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
        var setService = new DnsmasqConfigSetService(cache);
        try
        {
            var validation = new SequenceValidationService(
                new ConfigValidationResult(false, true, 1, null, "cleanup unknown", "validation failed")
                {
                    CleanupCompleted = false
                });
            using var coordinator = new DnsmasqOperationCoordinator();
            var service = CreateRestoreService(setService, cache, validation, coordinator);

            var result = await service.RestoreAsync([new DnsmasqManagedBackup(
                DnsmasqManagedTargetKind.ManagedConfig, target, backup, MetadataPath: metadata)]);

            Assert.False(result.Restored);
            Assert.True(result.RolledBack);
            Assert.True(result.ManualRecoveryRequired);
            Assert.False(result.PreviousDaemonStateRecovered);
            Assert.False(result.ValidationCleanupCompleted);
            Assert.False(result.ValidationTimedOut);
            Assert.False(result.ValidationCancelled);
            Assert.Equal("before-restore\n", File.ReadAllText(target));
            Assert.NotNull(coordinator.BlockedReason);

            var independentScope = CreateRestoreService(setService, cache, validation, coordinator);
            var next = await independentScope.RestoreAsync([new DnsmasqManagedBackup(
                DnsmasqManagedTargetKind.ManagedConfig, target, backup, MetadataPath: metadata)]);

            Assert.False(next.Restored);
            Assert.True(next.ManualRecoveryRequired);
            Assert.Equal(1, validation.Calls);
        }
        finally
        {
            cache.Dispose();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_WhenValidationTimeoutHasConfirmedCleanup_RestoresAndAllowsALaterRestore()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dnsmasq-restore-validation-timeout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var mainPath = Path.Combine(dir, "dnsmasq.conf");
        var target = Path.Combine(dir, "target.conf");
        var backup = Path.Combine(dir, "backup.snapshot");
        File.WriteAllText(mainPath, "port=53\n");
        File.WriteAllText(target, "before-restore\n");
        File.WriteAllText(backup, "candidate\n");
        var metadata = await CreateMetadataManifestAsync(target);

        var options = Options.Create(new DnsmasqOptions { MainConfigPath = mainPath, ManagedFileName = "managed.conf" });
        var cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
        var setService = new DnsmasqConfigSetService(cache);
        try
        {
            var validation = new SequenceValidationService(
                new ConfigValidationResult(false, true, 1, null, "timed out", "validation failed")
                {
                    TimedOut = true,
                    CleanupCompleted = true
                },
                new ConfigValidationResult(true, true, 0, null, null, "validated"));
            var reload = new StubReloadService(success: true);
            using var coordinator = new DnsmasqOperationCoordinator();
            var service = CreateRestoreService(setService, cache, validation, coordinator, reload);

            var first = await service.RestoreAsync([new DnsmasqManagedBackup(
                DnsmasqManagedTargetKind.ManagedConfig, target, backup, MetadataPath: metadata)]);

            Assert.False(first.Restored);
            Assert.True(first.RolledBack);
            Assert.False(first.ManualRecoveryRequired);
            Assert.True(first.PreviousDaemonStateRecovered);
            Assert.True(first.ValidationTimedOut);
            Assert.False(first.ValidationCancelled);
            Assert.True(first.ValidationCleanupCompleted);
            Assert.Equal("before-restore\n", File.ReadAllText(target));
            Assert.Null(coordinator.BlockedReason);
            Assert.Equal(0, reload.RestartCalls);

            var second = await service.RestoreAsync([new DnsmasqManagedBackup(
                DnsmasqManagedTargetKind.ManagedConfig, target, backup, MetadataPath: metadata)]);

            Assert.True(second.Restored);
            Assert.True(second.Restarted);
            Assert.Equal("candidate\n", File.ReadAllText(target));
            Assert.Equal(2, validation.Calls);
            Assert.Equal(1, reload.RestartCalls);
            Assert.Null(coordinator.BlockedReason);
        }
        finally
        {
            cache.Dispose();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_WhenValidationThrows_RestoresPreRestoreStateAndBlocks()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dnsmasq-restore-validation-throw-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var mainPath = Path.Combine(dir, "dnsmasq.conf");
        var target = Path.Combine(dir, "target.conf");
        var backup = Path.Combine(dir, "backup.snapshot");
        File.WriteAllText(mainPath, "port=53\n");
        File.WriteAllText(target, "before-restore\n");
        File.WriteAllText(backup, "candidate\n");
        var metadata = await CreateMetadataManifestAsync(target);

        var options = Options.Create(new DnsmasqOptions { MainConfigPath = mainPath, ManagedFileName = "managed.conf" });
        var cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
        var setService = new DnsmasqConfigSetService(cache);
        try
        {
            using var coordinator = new DnsmasqOperationCoordinator();
            var reload = new StubReloadService(success: true);
            var service = CreateRestoreService(setService, cache, new ThrowingValidationService(), coordinator, reload);

            var result = await service.RestoreAsync([new DnsmasqManagedBackup(
                DnsmasqManagedTargetKind.ManagedConfig, target, backup, MetadataPath: metadata)]);

            Assert.False(result.Restored);
            Assert.True(result.RolledBack);
            Assert.True(result.ManualRecoveryRequired);
            Assert.False(result.PreviousDaemonStateRecovered);
            Assert.False(result.ValidationCleanupCompleted);
            Assert.Equal("before-restore\n", File.ReadAllText(target));
            Assert.NotNull(coordinator.BlockedReason);
            Assert.Equal(0, reload.RestartCalls);
        }
        finally
        {
            cache.Dispose();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RestoreAsync_WhenValidationReportsTimeoutOrCancellationWithSuccess_DoesNotApplyAndRestores(
        bool timedOut,
        bool cancelled)
    {
        var dir = Path.Combine(Path.GetTempPath(), "dnsmasq-restore-validation-inconsistent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var mainPath = Path.Combine(dir, "dnsmasq.conf");
        var target = Path.Combine(dir, "target.conf");
        var backup = Path.Combine(dir, "backup.snapshot");
        File.WriteAllText(mainPath, "port=53\n");
        File.WriteAllText(target, "before-restore\n");
        File.WriteAllText(backup, "candidate\n");
        var metadata = await CreateMetadataManifestAsync(target);

        var options = Options.Create(new DnsmasqOptions { MainConfigPath = mainPath, ManagedFileName = "managed.conf" });
        var cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
        var setService = new DnsmasqConfigSetService(cache);
        try
        {
            var validation = new SequenceValidationService(
                new ConfigValidationResult(true, true, 0, null, null, "validated")
                {
                    TimedOut = timedOut,
                    Cancelled = cancelled,
                    CleanupCompleted = true
                });
            var reload = new StubReloadService(success: true);
            using var coordinator = new DnsmasqOperationCoordinator();
            var service = CreateRestoreService(setService, cache, validation, coordinator, reload);

            var result = await service.RestoreAsync([new DnsmasqManagedBackup(
                DnsmasqManagedTargetKind.ManagedConfig, target, backup, MetadataPath: metadata)]);

            Assert.False(result.Restored);
            Assert.True(result.RolledBack);
            Assert.False(result.ManualRecoveryRequired);
            Assert.Equal(timedOut, result.ValidationTimedOut);
            Assert.Equal(cancelled, result.ValidationCancelled);
            Assert.True(result.ValidationCleanupCompleted);
            Assert.Equal("before-restore\n", File.ReadAllText(target));
            Assert.Equal(0, reload.RestartCalls);
            Assert.Null(coordinator.BlockedReason);
        }
        finally
        {
            cache.Dispose();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    private static EffectiveConfigSaveService CreateRestoreService(
        DnsmasqConfigSetService setService,
        ConfigSetCache cache,
        IConfigValidationService validation,
        IDnsmasqOperationCoordinator? coordinator = null,
        IReloadService? reload = null) =>
        new(
            setService,
            new StubConfigService(),
            cache,
            new StubHostsFileService(),
            validation,
            new EffectiveConfigSemanticValidationService(new OptionSemanticValidator(Array.Empty<IOptionSemanticHandler>())),
            reload ?? new StubReloadService(success: true),
            new StubVersionService(CreateSupportedVersionInfo()),
            NullLogger<EffectiveConfigSaveService>.Instance,
            operationCoordinator: coordinator);

    private static async Task<string> CreateMetadataManifestAsync(string target)
    {
        var snapshot = await AtomicFileWriter.CaptureSnapshotAsync(target);
        Assert.True(snapshot.Existed);
        Assert.NotNull(snapshot.Metadata);
        var path = target + ".metadata.json";
        await AtomicFileWriter.WriteMetadataManifestAsync(path, snapshot.Metadata!);
        return path;
    }

    private static DnsmasqVersionInfo CreateSupportedVersionInfo()
    {
        var capabilities = new DnsmasqCompileCapabilities(
            Dhcp: true, Tftp: true, Dnssec: true, Dbus: false,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "DHCP", "TFTP", "DNSSEC" });
        return new DnsmasqVersionInfo(
            new Version(2, 91), new Version(2, 91),
            ProbeSucceeded: true, IsSupported: true, "dnsmasq --version", null, capabilities);
    }

    private sealed class CapturingHostsFileService : IHostsFileService
    {
        private readonly List<IReadOnlyList<HostEntry>> _written;

        public CapturingHostsFileService(List<IReadOnlyList<HostEntry>> written) => _written = written;

        public Task<IReadOnlyList<HostEntry>> ReadAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<HostEntry>>(new List<HostEntry>());

        public Task WriteAsync(IReadOnlyList<HostEntry> entries, CancellationToken ct = default)
        {
            _written.Add(entries);
            return Task.CompletedTask;
        }
    }

    private sealed class StubVersionService : IDnsmasqVersionService
    {
        private readonly DnsmasqVersionInfo _info;
        public StubVersionService(DnsmasqVersionInfo info) => _info = info;
        public Task<DnsmasqVersionInfo> GetVersionInfoAsync(CancellationToken ct = default) => Task.FromResult(_info);
    }

    private sealed class StubValidationService : IConfigValidationService
    {
        private readonly bool _success;
        public StubValidationService(bool success) => _success = success;
        public int Calls { get; private set; }
        public Task<ConfigValidationResult> ValidateAsync(CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new ConfigValidationResult(_success, true, _success ? 0 : 1, null, null, null));
        }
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

    private sealed class ThrowingValidationService : IConfigValidationService
    {
        public Task<ConfigValidationResult> ValidateAsync(CancellationToken ct = default) =>
            throw new IOException("validation completion unknown");
    }

    private sealed class StubReloadService : IReloadService
    {
        private readonly bool _success;
        private readonly bool _cleanupCompleted;
        private readonly bool _throws;
        public StubReloadService(
            bool success,
            bool restartCommandConfigured = true,
            bool reloadCommandConfigured = true,
            bool cleanupCompleted = true,
            bool throws = false)
        {
            _success = success;
            _cleanupCompleted = cleanupCompleted;
            _throws = throws;
            RestartCommandConfigured = restartCommandConfigured;
            ReloadCommandConfigured = reloadCommandConfigured;
        }

        public bool RestartCommandConfigured { get; }
        public bool ReloadCommandConfigured { get; }
        public int RestartCalls { get; private set; }
        public int ReloadCalls { get; private set; }
        public int Calls => RestartCalls + ReloadCalls;

        public Task<ReloadResult> ReloadAsync(CancellationToken ct = default) =>
            RunReloadAsync();

        public Task<ReloadResult> RestartAsync(CancellationToken ct = default) =>
            RunRestartAsync();

        private Task<ReloadResult> RunReloadAsync()
        {
            ReloadCalls++;
            return Task.FromResult(new ReloadResult(_success, _success ? 0 : 1, null, null));
        }

        private Task<ReloadResult> RunRestartAsync()
        {
            RestartCalls++;
            if (_throws) throw new IOException("Apply completion unknown");
            return Task.FromResult(new ReloadResult(_success, _success ? 0 : 1, null, null) { CleanupCompleted = _cleanupCompleted });
        }
    }

    private sealed class StubHostsFileService : IHostsFileService
    {
        public Task<IReadOnlyList<HostEntry>> ReadAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<HostEntry>>(new List<HostEntry>());
        public Task WriteAsync(IReadOnlyList<HostEntry> entries, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubConfigService : IDnsmasqConfigService
    {
        public int ApplyCalls { get; private set; }
        public Task ApplyEffectiveConfigChangesAsync(IReadOnlyList<PendingEffectiveConfigChange> changes, CancellationToken ct = default)
        {
            ApplyCalls++;
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<DhcpHostEntry>> ReadDhcpHostsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DhcpHostEntry>>(Array.Empty<DhcpHostEntry>());
        public Task WriteDhcpHostsAsync(IReadOnlyList<DhcpHostEntry> entries, CancellationToken ct = default) => Task.CompletedTask;
        public Task<ManagedConfigContent> ReadManagedConfigAsync(CancellationToken ct = default) => Task.FromResult(new ManagedConfigContent(Array.Empty<DnsmasqConfLine>(), ""));
        public Task WriteManagedConfigAsync(IReadOnlyList<DnsmasqConfLine> lines, CancellationToken ct = default) => Task.CompletedTask;
    }
}
