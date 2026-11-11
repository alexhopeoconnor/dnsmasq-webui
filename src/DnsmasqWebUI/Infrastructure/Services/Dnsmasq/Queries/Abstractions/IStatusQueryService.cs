using DnsmasqWebUI.Infrastructure.Services.Registration.Abstractions;
using DnsmasqWebUI.Models.Dnsmasq;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;

public interface IStatusQueryService : IApplicationScopedService
{
    Task<DnsmasqServiceStatus> GetAsync(CancellationToken ct = default);
}
