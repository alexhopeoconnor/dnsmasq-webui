using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Hosts.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;
using DnsmasqWebUI.Models.Hosts;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries;

public sealed class HostsQueryService(IHostsFileService hostsFileService, IHostsCache hostsCache) : IHostsQueryService
{
    public Task<IReadOnlyList<HostEntry>> GetManagedAsync(CancellationToken ct = default) => hostsFileService.ReadAsync(ct);
    public async Task<IReadOnlyList<ReadOnlyHostsFile>> GetReadOnlyAsync(CancellationToken ct = default) =>
        (await hostsCache.GetSnapshotAsync(ct)).ReadOnlyFiles;
    public Task<IReadOnlyList<HostSource>> GetSourcesAsync(CancellationToken ct = default) => hostsCache.GetSourcesAsync(ct);
    public Task<IReadOnlyList<HostsPageRow>> GetUnifiedRowsAsync(CancellationToken ct = default) => hostsCache.GetUnifiedRowsAsync(ct);
}
