using DnsmasqWebUI.Infrastructure.Client.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;
using DnsmasqWebUI.Models.Dhcp;

namespace DnsmasqWebUI.Infrastructure.Client.Server;

public sealed class ServerDhcpHostsClient(IDhcpHostsQueryService query) : IDhcpHostsClient
{
    public Task<IReadOnlyList<DhcpHostEntry>> GetDhcpHostsAsync(CancellationToken ct = default) => query.GetAsync(ct);
}
