using DnsmasqWebUI.Infrastructure.Services.Registration.Abstractions;
using DnsmasqWebUI.Models.Hosts;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;

public interface IHostsQueryService : IApplicationScopedService
{
    Task<IReadOnlyList<HostEntry>> GetManagedAsync(CancellationToken ct = default);
    Task<IReadOnlyList<ReadOnlyHostsFile>> GetReadOnlyAsync(CancellationToken ct = default);
    Task<IReadOnlyList<HostSource>> GetSourcesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<HostsPageRow>> GetUnifiedRowsAsync(CancellationToken ct = default);
}
