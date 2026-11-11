using DnsmasqWebUI.Infrastructure.Client.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;
using DnsmasqWebUI.Models.Hosts;

namespace DnsmasqWebUI.Infrastructure.Client.Server;

public sealed class ServerHostsClient(IHostsQueryService query) : IHostsClient
{
    public Task<IReadOnlyList<HostEntry>> GetHostsAsync(CancellationToken ct = default) => query.GetManagedAsync(ct);
    public Task<IReadOnlyList<ReadOnlyHostsFile>> GetReadOnlyHostsAsync(CancellationToken ct = default) => query.GetReadOnlyAsync(ct);
    public Task<IReadOnlyList<HostSource>> GetSourcesAsync(CancellationToken ct = default) => query.GetSourcesAsync(ct);
    public Task<IReadOnlyList<HostsPageRow>> GetUnifiedRowsAsync(bool expandHosts, bool noHosts, string? managedHostsPath, CancellationToken ct = default) =>
        query.GetUnifiedRowsAsync(ct);
}
