using DnsmasqWebUI.Infrastructure.Client.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;
using DnsmasqWebUI.Models.Dhcp;

namespace DnsmasqWebUI.Infrastructure.Client.Server;

public sealed class ServerLeasesClient(ILeasesQueryService query) : ILeasesClient
{
    public Task<LeasesResult> GetLeasesAsync(bool forceRefresh = false, CancellationToken ct = default) => query.GetAsync(forceRefresh, ct);
}
