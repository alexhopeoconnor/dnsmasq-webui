using DnsmasqWebUI.Infrastructure.Helpers.Config;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Metadata;
using DnsmasqWebUI.Infrastructure.Serialization.Parsers.DnsmasqConfig;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Config.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Hosts.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Common.Files;
using DnsmasqWebUI.Models.Hosts;
using Microsoft.Extensions.Logging;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Hosts;

public class HostsFileService : IHostsFileService
{
    private readonly IDnsmasqConfigSetService _configSetService;
    private readonly IHostsCache _hostsCache;
    private readonly ILogger<HostsFileService> _logger;

    public HostsFileService(IDnsmasqConfigSetService configSetService, IHostsCache hostsCache, ILogger<HostsFileService> logger)
    {
        _configSetService = configSetService;
        _hostsCache = hostsCache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<HostEntry>> ReadAsync(CancellationToken ct = default)
    {
        var snapshot = await _hostsCache.GetSnapshotAsync(ct);
        return snapshot.ManagedEntries;
    }

    public async Task WriteAsync(IReadOnlyList<HostEntry> entries, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var validationErrors = HostsEntryEditValidator.GetEntryErrors(entries);
        if (validationErrors.Count > 0)
            throw new ArgumentException("Managed hosts file contains invalid entries: " + string.Join(" ", validationErrors), nameof(entries));

        var set = await _configSetService.GetConfigSetAsync(ct);
        var path = set.ManagedHostsFilePath;
        if (string.IsNullOrEmpty(path))
            throw new InvalidOperationException("No managed hosts path configured. Set Dnsmasq:MainConfigPath and optionally Dnsmasq:ManagedFilesDirectory or Dnsmasq:ManagedHostsFileName to enable hosts editing.");
        var lines = entries.Select(HostsFileLineParser.ToLine).ToList();
        await AtomicFileWriter.WriteAllLinesAsync(path, lines, ct);

        _hostsCache.NotifyWeWroteManagedHosts(entries);
        _logger.LogInformation("Wrote managed hosts file: {Path}", path);
    }
}
