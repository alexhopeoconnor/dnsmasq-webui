using DnsmasqWebUI.Models.Logs;

namespace DnsmasqWebUI.Infrastructure.Services.Logs.Abstractions;

/// <summary>
/// In-process fan-out feed for interactive-server log panels. Each subscription owns a bounded
/// queue, so one slow circuit cannot consume or block another circuit's updates.
/// </summary>
public interface ILocalLogsFeed
{
    ILocalLogsSubscription Subscribe(LocalLogsStream stream);
    ValueTask PublishAsync(LocalLogsStream stream, LogsUpdatePayload payload, CancellationToken ct = default);
}

public interface ILocalLogsSubscription : IAsyncDisposable
{
    IAsyncEnumerable<LogsUpdatePayload> ReadAllAsync(CancellationToken ct = default);
}

public enum LocalLogsStream
{
    Dnsmasq,
    Application
}
