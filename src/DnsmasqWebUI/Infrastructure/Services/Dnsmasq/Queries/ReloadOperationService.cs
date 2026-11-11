using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Config.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Reload.Abstractions;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries;

public sealed class ReloadOperationService(IReloadService reloadService, IConfigSetCache configSetCache) : IReloadOperationService
{
    public async Task<ReloadResult> ReloadAsync(CancellationToken ct = default)
    {
        var result = await reloadService.ReloadAsync(ct);
        if (result.Success)
            configSetCache.Invalidate();
        return result;
    }
}
