using DnsmasqWebUI.Infrastructure.Services.Registration.Abstractions;
using DnsmasqWebUI.Models.Dhcp;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;

public interface ILeasesQueryService : IApplicationScopedService
{
    Task<LeasesResult> GetAsync(bool forceRefresh = false, CancellationToken ct = default);
}
