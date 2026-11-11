using DnsmasqWebUI.Infrastructure.Client.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;

namespace DnsmasqWebUI.Infrastructure.Client.Server;

public sealed class ServerConfigSetClient(IConfigSetQueryService query) : IConfigSetClient
{
    public Task<DnsmasqConfigSet> GetConfigSetAsync(CancellationToken ct = default) => query.GetAsync(ct);
}
