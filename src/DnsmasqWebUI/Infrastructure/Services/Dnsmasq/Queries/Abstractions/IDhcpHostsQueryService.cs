using DnsmasqWebUI.Infrastructure.Services.Registration.Abstractions;
using DnsmasqWebUI.Models.Dhcp;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;

public interface IDhcpHostsQueryService : IApplicationScopedService
{
    Task<IReadOnlyList<DhcpHostEntry>> GetAsync(CancellationToken ct = default);
}
