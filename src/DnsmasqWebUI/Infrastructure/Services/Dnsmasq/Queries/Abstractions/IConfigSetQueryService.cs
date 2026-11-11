using DnsmasqWebUI.Infrastructure.Services.Registration.Abstractions;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;

public interface IConfigSetQueryService : IApplicationScopedService
{
    Task<DnsmasqConfigSet> GetAsync(CancellationToken ct = default);
}
