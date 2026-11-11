using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Config.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;
using DnsmasqWebUI.Models.Dhcp;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries;

public sealed class DhcpHostsQueryService(IDnsmasqConfigService configService) : IDhcpHostsQueryService
{
    public Task<IReadOnlyList<DhcpHostEntry>> GetAsync(CancellationToken ct = default) => configService.ReadDhcpHostsAsync(ct);
}
