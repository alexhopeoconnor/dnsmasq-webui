using DnsmasqWebUI.Infrastructure.Client.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Reload.Abstractions;

namespace DnsmasqWebUI.Infrastructure.Client.Server;

public sealed class ServerReloadClient(IReloadOperationService operation) : IReloadClient
{
    public Task<ReloadResult> ReloadAsync(CancellationToken ct = default) => operation.ReloadAsync(ct);
}
