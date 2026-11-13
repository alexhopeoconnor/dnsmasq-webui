using System.Runtime.Versioning;
using DnsmasqWebUI.Infrastructure.Services.Common.Process.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Config;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Config.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Hosts.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Reload.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Validation;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Validation.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Version.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Metadata;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Validation;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Validation.Abstractions;
using DnsmasqWebUI.Models.Config;
using DnsmasqWebUI.Models.Contracts;
using DnsmasqWebUI.Models.Dnsmasq;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;
using DnsmasqWebUI.Models.Hosts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DnsmasqWebUI.Tests.Services.Dnsmasq.Validation;

[SupportedOSPlatform("linux")]
public class ConfigValidationServiceTests
{
    /// <summary>
    /// Regression: when the validator reports <see cref="ProcessRunResult.CleanupCompleted"/> = false,
    /// the save transaction may still restore the files, but it must not report that automatic
    /// recovery succeeded and must not let an independent operation through the coordinator.
    /// </summary>
    [Fact]
    public async Task SaveAsync_WhenValidatorCleanupIsUnconfirmed_RestoresFilesButBlocksNextOperationAndRequiresManualRecovery()
    {
        var directory = Path.Combine(Path.GetTempPath(), "dnsmasq-validation-cleanup-" + Guid.NewGuid().ToString("N"));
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
                ManagedHostsFileName = "zz-managed.hosts",
                ValidateCommand = "dnsmasq --test --conf-file=\"{{MainConfigPath}}\""
            });

            cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
            var setService = new DnsmasqConfigSetService(cache);
            var set = await setService.GetConfigSetAsync();
            const string originalManagedConfig = "# existing managed configuration\nport=53\n";
            File.WriteAllText(set.ManagedFilePath!, originalManagedConfig);

            // The real validation service sees a failed run whose owned process group could not
            // be confirmed gone. Only IProcessRunner is controlled; no validation stub.
            var processRunner = new StubProcessRunner(new ProcessRunResult(
                ExitCode: 1,
                Stdout: "",
                Stderr: "validation failed",
                TimedOut: false,
                ExceptionMessage: null,
                Cancelled: false,
                CleanupCompleted: false));
            using var coordinator = new DnsmasqOperationCoordinator();
            var validationService = new ConfigValidationService(
                options,
                processRunner,
                NullLogger<ConfigValidationService>.Instance,
                coordinator);

            var saveService = CreateSaveService(setService, cache, options, validationService, coordinator);
            var changes = CreatePortChange(set.ManagedFilePath!);

            var result = await saveService.SaveAsync(changes);

            Assert.False(result.Saved);
            Assert.True(result.RolledBack);
            Assert.True(result.PreviousFilesRestored);
            Assert.True(result.ManualRecoveryRequired);
            Assert.False(result.PreviousDaemonStateRecovered);
            Assert.False(result.ValidationCleanupCompleted);
            Assert.False(result.ValidationTimedOut);
            Assert.False(result.ValidationCancelled);
            Assert.True(result.BackupCreated);
            Assert.Equal(originalManagedConfig, File.ReadAllText(set.ManagedFilePath!));
            Assert.Contains("cleanup could not be confirmed", result.ValidationStdErr, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(coordinator.BlockedReason);

            // An independent service instance sharing the singleton coordinator must not reach
            // the validator. Under the regression it did, which was the unsafe "next scope" state.
            var independentScope = CreateSaveService(setService, cache, options, validationService, coordinator);
            var next = await independentScope.SaveAsync(changes);

            Assert.Equal(EffectiveConfigSaveResult.ErrorCodes.OperationBlocked, next.ErrorCode);
            Assert.True(next.ManualRecoveryRequired);
            Assert.Equal(1, processRunner.Calls);
        }
        finally
        {
            cache?.Dispose();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ValidateAsync_WhenNotConfigured_SucceedsWithoutRunningTheProcess()
    {
        using var coordinator = new DnsmasqOperationCoordinator();
        var runner = new StubProcessRunner(new ProcessRunResult(0, "", "", TimedOut: false));
        var service = new ConfigValidationService(
            Options.Create(new DnsmasqOptions { MainConfigPath = "/etc/dnsmasq.conf", ValidateCommand = null }),
            runner,
            NullLogger<ConfigValidationService>.Instance,
            coordinator);

        var result = await service.ValidateAsync();

        Assert.True(result.Success);
        Assert.False(result.Attempted);
        Assert.Equal(0, result.ExitCode);
        Assert.True(result.CleanupCompleted);
        Assert.False(result.TimedOut);
        Assert.False(result.Cancelled);
        Assert.Equal(0, runner.Calls);
        Assert.Null(coordinator.BlockedReason);
    }

    [Fact]
    public async Task ValidateAsync_WhenTimedOutWithConfirmedCleanup_ReportsTimeoutWithoutBlocking()
    {
        using var coordinator = new DnsmasqOperationCoordinator();
        var runner = new StubProcessRunner(new ProcessRunResult(
            ExitCode: null,
            Stdout: "",
            Stderr: "timed out",
            TimedOut: true,
            CleanupCompleted: true));
        var service = new ConfigValidationService(
            Options.Create(new DnsmasqOptions { MainConfigPath = "/etc/dnsmasq.conf", ValidateCommand = "validate" }),
            runner,
            NullLogger<ConfigValidationService>.Instance,
            coordinator);

        var result = await service.ValidateAsync();

        Assert.False(result.Success);
        Assert.True(result.Attempted);
        Assert.True(result.TimedOut);
        Assert.False(result.Cancelled);
        Assert.True(result.CleanupCompleted);
        Assert.Contains("Validation timed out after", result.StdErr, StringComparison.Ordinal);
        Assert.DoesNotContain("cleanup could not be confirmed", result.StdErr, StringComparison.OrdinalIgnoreCase);
        Assert.Null(coordinator.BlockedReason);
    }

    [Fact]
    public async Task ValidateAsync_WhenCancelledWithConfirmedCleanup_ReportsCancellationWithoutBlocking()
    {
        using var coordinator = new DnsmasqOperationCoordinator();
        var runner = new StubProcessRunner(new ProcessRunResult(
            ExitCode: null,
            Stdout: "",
            Stderr: "",
            TimedOut: false,
            Cancelled: true,
            CleanupCompleted: true));
        var service = new ConfigValidationService(
            Options.Create(new DnsmasqOptions { MainConfigPath = "/etc/dnsmasq.conf", ValidateCommand = "validate" }),
            runner,
            NullLogger<ConfigValidationService>.Instance,
            coordinator);

        var result = await service.ValidateAsync();

        Assert.False(result.Success);
        Assert.True(result.Cancelled);
        Assert.False(result.TimedOut);
        Assert.True(result.CleanupCompleted);
        Assert.Contains("Validation was cancelled.", result.StdErr, StringComparison.Ordinal);
        Assert.Null(coordinator.BlockedReason);
    }

    [Fact]
    public async Task ValidateAsync_WhenCleanupIsUnconfirmed_BlocksTheCoordinator()
    {
        using var coordinator = new DnsmasqOperationCoordinator();
        var runner = new StubProcessRunner(new ProcessRunResult(
            ExitCode: 1,
            Stdout: "",
            Stderr: "invalid configuration",
            TimedOut: false,
            CleanupCompleted: false));
        var service = new ConfigValidationService(
            Options.Create(new DnsmasqOptions { MainConfigPath = "/etc/dnsmasq.conf", ValidateCommand = "validate" }),
            runner,
            NullLogger<ConfigValidationService>.Instance,
            coordinator);

        var result = await service.ValidateAsync();

        Assert.False(result.Success);
        Assert.False(result.CleanupCompleted);
        Assert.NotNull(coordinator.BlockedReason);
        Assert.Contains("cleanup could not be confirmed", result.StdErr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ValidateAsync_WhenRunnerReportsAnExceptionMessage_TreatsCompletionAsUnconfirmed()
    {
        using var coordinator = new DnsmasqOperationCoordinator();
        var runner = new StubProcessRunner(new ProcessRunResult(
            ExitCode: null,
            Stdout: "",
            Stderr: "",
            TimedOut: false,
            ExceptionMessage: "could not start validation",
            CleanupCompleted: true));
        var service = new ConfigValidationService(
            Options.Create(new DnsmasqOptions { MainConfigPath = "/etc/dnsmasq.conf", ValidateCommand = "validate" }),
            runner,
            NullLogger<ConfigValidationService>.Instance,
            coordinator);

        var result = await service.ValidateAsync();

        Assert.False(result.Success);
        Assert.False(result.CleanupCompleted);
        Assert.Contains("could not start validation", result.StdErr, StringComparison.Ordinal);
        Assert.NotNull(coordinator.BlockedReason);
    }

    [Fact]
    public async Task ValidateAsync_WhenRunnerThrows_ReturnsAnUnsafeFailureAndBlocks()
    {
        using var coordinator = new DnsmasqOperationCoordinator();
        var service = new ConfigValidationService(
            Options.Create(new DnsmasqOptions { MainConfigPath = "/etc/dnsmasq.conf", ValidateCommand = "validate" }),
            new ThrowingProcessRunner(new IOException("validation runner failed")),
            NullLogger<ConfigValidationService>.Instance,
            coordinator);

        var result = await service.ValidateAsync();

        Assert.False(result.Success);
        Assert.True(result.Attempted);
        Assert.False(result.CleanupCompleted);
        Assert.Contains("validation runner failed", result.StdErr, StringComparison.Ordinal);
        Assert.NotNull(coordinator.BlockedReason);
    }

    [Fact]
    public async Task ValidateAsync_WhenRunnerThrowsCancellation_ReturnsUnsafeCancellationAndBlocks()
    {
        using var coordinator = new DnsmasqOperationCoordinator();
        var service = new ConfigValidationService(
            Options.Create(new DnsmasqOptions { MainConfigPath = "/etc/dnsmasq.conf", ValidateCommand = "validate" }),
            new ThrowingProcessRunner(new OperationCanceledException("validation was cancelled")),
            NullLogger<ConfigValidationService>.Instance,
            coordinator);

        var result = await service.ValidateAsync();

        Assert.False(result.Success);
        Assert.True(result.Cancelled);
        Assert.False(result.CleanupCompleted);
        Assert.NotNull(coordinator.BlockedReason);
    }

    private static List<PendingDnsmasqChange> CreatePortChange(string managedPath) =>
    [
        new PendingOptionChange(
            EffectiveConfigSections.SectionResolver,
            DnsmasqConfKeys.Port,
            "53",
            "5353",
            managedPath)
    ];

    private static EffectiveConfigSaveService CreateSaveService(
        DnsmasqConfigSetService setService,
        ConfigSetCache cache,
        IOptions<DnsmasqOptions> options,
        IConfigValidationService validationService,
        IDnsmasqOperationCoordinator? coordinator = null) =>
        new(
            setService,
            new DnsmasqConfigService(setService, cache, NullLogger<DnsmasqConfigService>.Instance),
            cache,
            new NoopHostsFileService(),
            validationService,
            new EffectiveConfigSemanticValidationService(new OptionSemanticValidator(Array.Empty<IOptionSemanticHandler>())),
            new UnexpectedReloadService(),
            new StubVersionService(SupportedVersion()),
            NullLogger<EffectiveConfigSaveService>.Instance,
            operationCoordinator: coordinator);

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

    private sealed class StubProcessRunner(ProcessRunResult result) : IProcessRunner
    {
        public int Calls { get; private set; }

        public Task<ProcessRunResult> RunAsync(string? command, TimeSpan timeout, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(result);
        }

        public Task<ProcessRunResult> RunAsync(string? command, TimeSpan timeout, int? maxOutputChars, CancellationToken ct = default) =>
            RunAsync(command, timeout, ct);

        public Task<IProcessHandle> StartAsync(string command, int? maxOutputChars = null, CancellationToken ct = default) =>
            throw new NotSupportedException("The save transaction uses run-to-completion validation only.");
    }

    private sealed class ThrowingProcessRunner(Exception exception) : IProcessRunner
    {
        public Task<ProcessRunResult> RunAsync(string? command, TimeSpan timeout, CancellationToken ct = default) =>
            throw exception;

        public Task<ProcessRunResult> RunAsync(string? command, TimeSpan timeout, int? maxOutputChars, CancellationToken ct = default) =>
            throw exception;

        public Task<IProcessHandle> StartAsync(string command, int? maxOutputChars = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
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
}
