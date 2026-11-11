using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Reload.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Registration.Abstractions;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;

public interface IReloadOperationService : IApplicationScopedService
{
    Task<ReloadResult> ReloadAsync(CancellationToken ct = default);
}
