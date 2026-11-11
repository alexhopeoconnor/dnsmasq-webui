using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Reload.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Registration.Abstractions;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply.Abstractions;

/// <summary>
/// Executes configured apply commands without acquiring the operation gate.  Transactional
/// callers use this while already coordinated; public reload endpoints use the wrapper service.
/// </summary>
public interface IDnsmasqApplyCommandExecutor : IApplicationScopedService
{
    bool RestartCommandConfigured { get; }
    bool ReloadCommandConfigured { get; }
    Task<ReloadResult> ReloadAsync(CancellationToken ct = default);
    Task<ReloadResult> RestartAsync(CancellationToken ct = default);
}
