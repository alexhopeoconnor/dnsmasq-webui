using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply.Abstractions;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply;

public sealed class DnsmasqOperationCoordinator : IDnsmasqOperationCoordinator, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _blockedReason;

    public string? BlockedReason => Volatile.Read(ref _blockedReason);

    public void BlockFurtherOperations(string reason) =>
        Interlocked.CompareExchange(ref _blockedReason, reason, null);

    public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await _gate.WaitAsync(ct);
        try
        {
            if (BlockedReason is { } reason)
                throw new DnsmasqOperationsBlockedException(reason);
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
