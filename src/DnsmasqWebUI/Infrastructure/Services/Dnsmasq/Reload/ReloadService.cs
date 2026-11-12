using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Reload.Abstractions;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Reload;

public class ReloadService : IReloadService
{
    private readonly IDnsmasqOperationCoordinator _coordinator;
    private readonly IDnsmasqApplyCommandExecutor _executor;

    public ReloadService(
        IDnsmasqOperationCoordinator coordinator,
        IDnsmasqApplyCommandExecutor executor)
    {
        _coordinator = coordinator;
        _executor = executor;
    }

    public bool RestartCommandConfigured => _executor.RestartCommandConfigured;

    public bool ReloadCommandConfigured => _executor.ReloadCommandConfigured;

    /// <summary>
    /// Reloads dnsmasq's dynamic data (for example hosts files). This intentionally does not
    /// use RestartCommand as a fallback: callers that need a restart must opt into it explicitly.
    /// </summary>
    public Task<ReloadResult> ReloadAsync(CancellationToken ct = default) =>
        ExecuteAsync(_executor.ReloadAsync, ct);

    /// <summary>
    /// Restarts dnsmasq so it re-reads the complete configuration and include topology.
    /// ReloadCommand/SIGHUP is never used as a fallback here.
    /// </summary>
    public Task<ReloadResult> RestartAsync(CancellationToken ct = default) =>
        ExecuteAsync(_executor.RestartAsync, ct);

    private async Task<ReloadResult> ExecuteAsync(Func<CancellationToken, Task<ReloadResult>> operation, CancellationToken ct)
    {
        try
        {
            return await _coordinator.ExecuteAsync(operation, ct);
        }
        catch (DnsmasqOperationsBlockedException ex)
        {
            return new ReloadResult(false, -1, null, ex.Message) { CleanupCompleted = false };
        }
    }
}
