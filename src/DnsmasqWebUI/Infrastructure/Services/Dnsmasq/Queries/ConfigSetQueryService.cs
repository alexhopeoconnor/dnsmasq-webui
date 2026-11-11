using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Config.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries;

public sealed class ConfigSetQueryService(IDnsmasqConfigSetService configSetService) : IConfigSetQueryService
{
    public Task<DnsmasqConfigSet> GetAsync(CancellationToken ct = default) => configSetService.GetConfigSetAsync(ct);
}
