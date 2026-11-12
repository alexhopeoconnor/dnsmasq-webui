using DnsmasqWebUI.Infrastructure.Services.Registration.Abstractions;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply.Abstractions;

/// <summary>
/// Serializes complete dnsmasq operations across request scopes.  The gate intentionally spans
/// snapshots, writes, validation, apply, and recovery so a second request cannot observe or
/// overwrite an in-progress transaction.
/// </summary>
public interface IDnsmasqOperationCoordinator : IApplicationSingleton
{
    string? BlockedReason { get; }

    /// <summary>Reject further mutations until an operator checks the daemon and restarts the UI.</summary>
    void BlockFurtherOperations(string reason);

    Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct = default);

    Task ExecuteAsync(Func<CancellationToken, Task> operation, CancellationToken ct = default);
}
