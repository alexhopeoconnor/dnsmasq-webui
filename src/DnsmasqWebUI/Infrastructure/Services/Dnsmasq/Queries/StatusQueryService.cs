using DnsmasqWebUI.Infrastructure.Services.Common.Process.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Config.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Version.Abstractions;
using DnsmasqWebUI.Models.Config;
using DnsmasqWebUI.Models.Contracts;
using DnsmasqWebUI.Models.Dnsmasq;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries;

/// <summary>
/// Composes the status view used by both the public controller and the interactive server UI.
/// Keeping it in-process avoids a server-side HTTP callback through an authenticated proxy.
/// </summary>
public sealed class StatusQueryService : IStatusQueryService
{
    private readonly DnsmasqOptions _options;
    private readonly IDnsmasqConfigSetService _configSetService;
    private readonly IProcessRunner _processRunner;
    private readonly IDnsmasqVersionService _versionService;
    private readonly IHostEnvironment _hostEnvironment;
    private readonly string? _browserTestingStatusFaultMarkerPath;

    public StatusQueryService(
        IOptions<DnsmasqOptions> options,
        IDnsmasqConfigSetService configSetService,
        IProcessRunner processRunner,
        IDnsmasqVersionService versionService,
        IHostEnvironment hostEnvironment,
        IConfiguration configuration)
    {
        _options = options.Value;
        _configSetService = configSetService;
        _processRunner = processRunner;
        _versionService = versionService;
        _hostEnvironment = hostEnvironment;
        _browserTestingStatusFaultMarkerPath = configuration[BrowserTestingStatusFault.MarkerPathConfigurationKey];
    }

    public async Task<DnsmasqServiceStatus> GetAsync(CancellationToken ct = default)
    {
        BrowserTestingStatusFault.ThrowIfArmed(_hostEnvironment, _browserTestingStatusFaultMarkerPath);
        var set = await _configSetService.GetConfigSetAsync(ct);
        var effectiveLeasesPath = _configSetService.GetLeasesPath();
        var (effectiveConfig, effectiveConfigSources) = _configSetService.GetEffectiveConfigWithSources();
        var (dhcpRangeStart, dhcpRangeEnd) = _configSetService.GetDhcpRange();
        var systemHostsPath = _options.SystemHostsPath?.Trim();

        var statusResult = await _processRunner.RunAsync(_options.StatusCommand, _options.StatusTimeout, ct);
        var dnsmasqStatus = statusResult.TimedOut || statusResult.Cancelled || !statusResult.CleanupCompleted ||
                            statusResult.ExitCode is null || statusResult.ExceptionMessage is not null
            ? "unknown"
            : statusResult.ExitCode == 0 ? "active" : "inactive";
        var statusCommandStdout = string.IsNullOrWhiteSpace(statusResult.Stdout) ? null : statusResult.Stdout.Trim();
        var statusCommandStderr = string.IsNullOrWhiteSpace(statusResult.Stderr) ? null : statusResult.Stderr.Trim();
        if (statusResult.ExceptionMessage != null)
            statusCommandStderr = (statusCommandStderr ?? "") + (statusCommandStderr != null ? "\n" : "") + statusResult.ExceptionMessage;

        var versionTask = _versionService.GetVersionInfoAsync(ct);
        var showTask = string.IsNullOrWhiteSpace(_options.StatusShowCommand)
            ? Task.FromResult(new ProcessRunResult(null, "", "", false))
            : _processRunner.RunAsync(_options.StatusShowCommand, _options.StatusShowTimeout, ct);
        var logsTask = string.IsNullOrWhiteSpace(_options.LogsCommand)
            ? Task.FromResult(new ProcessRunResult(null, "", "", false))
            : _processRunner.RunAsync(_options.LogsCommand, _options.LogsTimeout, ct);
        await Task.WhenAll(versionTask, showTask, logsTask);

        var versionInfo = await versionTask;
        var showResult = await showTask;
        var logsResult = await logsTask;
        var statusShowOutput = !string.IsNullOrWhiteSpace(_options.StatusShowCommand)
            ? FormatStatusShowOutput(AppendCommandFailureMarker(showResult))
            : null;
        var logsOutput = !string.IsNullOrWhiteSpace(_options.LogsCommand)
            ? AppendCommandFailureMarker(logsResult)
            : null;

        return new DnsmasqServiceStatus(
            SystemHostsPath: string.IsNullOrEmpty(systemHostsPath) ? null : systemHostsPath,
            SystemHostsPathExists: !string.IsNullOrEmpty(systemHostsPath) && File.Exists(systemHostsPath),
            ManagedHostsFilePath: set.ManagedHostsFilePath,
            ManagedHostsPathExists: !string.IsNullOrEmpty(set.ManagedHostsFilePath) && File.Exists(set.ManagedHostsFilePath),
            NoHosts: effectiveConfig.NoHosts,
            AddnHostsPaths: effectiveConfig.AddnHostsPaths,
            EffectiveConfig: effectiveConfig,
            EffectiveConfigSources: effectiveConfigSources,
            MainConfigPath: _options.MainConfigPath,
            ManagedFilePath: set.ManagedFilePath,
            LeasesPath: effectiveLeasesPath,
            MainConfigPathExists: !string.IsNullOrEmpty(_options.MainConfigPath) && File.Exists(_options.MainConfigPath),
            ManagedFilePathExists: !string.IsNullOrEmpty(set.ManagedFilePath) && File.Exists(set.ManagedFilePath),
            LeasesPathConfigured: !string.IsNullOrEmpty(effectiveLeasesPath),
            LeasesPathExists: !string.IsNullOrEmpty(effectiveLeasesPath) && File.Exists(effectiveLeasesPath),
            ConfigFiles: set.Files.Count > 0 ? set.Files : null,
            ReloadCommandConfigured: !string.IsNullOrWhiteSpace(_options.ReloadCommand),
            StatusCommandConfigured: !string.IsNullOrWhiteSpace(_options.StatusCommand),
            StatusShowConfigured: !string.IsNullOrWhiteSpace(_options.StatusShowCommand),
            LogsConfigured: !string.IsNullOrWhiteSpace(_options.LogsCommand),
            LogsPath: EffectiveDnsmasqConfig.GetLogsPath(effectiveConfig),
            StatusShowCommand: string.IsNullOrWhiteSpace(_options.StatusShowCommand) ? null : _options.StatusShowCommand!.Trim(),
            LogsCommand: string.IsNullOrWhiteSpace(_options.LogsCommand) ? null : _options.LogsCommand!.Trim(),
            DnsmasqStatus: dnsmasqStatus,
            StatusCommandExitCode: dnsmasqStatus != "active" && statusResult.ExitCode.HasValue ? statusResult.ExitCode.Value : null,
            StatusCommandStdout: dnsmasqStatus != "active" ? statusCommandStdout : null,
            StatusCommandStderr: dnsmasqStatus != "active" ? statusCommandStderr : null,
            StatusShowOutput: statusShowOutput,
            LogsOutput: logsOutput,
            DhcpRangeStart: dhcpRangeStart,
            DhcpRangeEnd: dhcpRangeEnd,
            DnsmasqVersion: versionInfo.InstalledVersion?.ToString(),
            MinimumSupportedDnsmasqVersion: versionInfo.MinimumVersion.ToString(),
            DnsmasqVersionSupported: versionInfo.IsSupported,
            DnsmasqVersionError: versionInfo.Error,
            DnsmasqSupportsDhcp: versionInfo.Capabilities.Dhcp,
            DnsmasqSupportsTftp: versionInfo.Capabilities.Tftp,
            DnsmasqSupportsDnssec: versionInfo.Capabilities.Dnssec,
            DnsmasqSupportsDbus: versionInfo.Capabilities.Dbus);
    }

    private static string AppendCommandFailureMarker(ProcessRunResult result)
    {
        var output = result.Stdout;
        if (result.TimedOut)
            return output + "\n(Command timed out.)";
        if (result.Cancelled)
            return output + "\n(Command was cancelled.)";
        if (!result.CleanupCompleted)
            return output + "\n(Command cleanup could not be confirmed.)";
        if (!string.IsNullOrEmpty(result.ExceptionMessage))
            return output + "\n(Command failed: " + result.ExceptionMessage + ")";
        return output;
    }

    private static string FormatStatusShowOutput(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return raw;
        var lines = raw.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var activeIdx = line.IndexOf("Active:", StringComparison.Ordinal);
            if (activeIdx < 0) continue;
            var semiIdx = line.IndexOf(';', activeIdx);
            if (semiIdx < 0) continue;
            var afterSemi = semiIdx + 1;
            while (afterSemi < line.Length && line[afterSemi] == ' ') afterSemi++;
            var continuation = afterSemi < line.Length ? line[afterSemi..].TrimEnd() : "";
            var indent = new string(' ', activeIdx + "Active: ".Length);
            lines[i] = continuation.Length > 0
                ? line[..(semiIdx + 1)] + "\n" + indent + continuation
                : line[..(semiIdx + 1)];
        }
        return string.Join("\n", lines);
    }
}
