using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply.Abstractions;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply;

public sealed class DnsmasqOperationCoordinator : IDnsmasqOperationCoordinator, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await _gate.WaitAsync(ct);
        try
        {
            return await operation(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ExecuteAsync(Func<CancellationToken, Task> operation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await ExecuteAsync(async operationCt =>
        {
            await operation(operationCt);
            return true;
        }, ct);
    }

    public void Dispose() => _gate.Dispose();
}
