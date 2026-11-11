using DnsmasqWebUI.Infrastructure.Client.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;
using DnsmasqWebUI.Models.Dnsmasq;

namespace DnsmasqWebUI.Infrastructure.Client.Server;

public sealed class ServerStatusClient(IStatusQueryService query) : IStatusClient
{
    // Status composition invokes local process and file-cache work. Keep that work off the
    // interactive circuit dispatcher, while the page's continuation remains on the dispatcher
    // and safely owns component state and JS interop.
    public Task<DnsmasqServiceStatus> GetStatusAsync(CancellationToken ct = default) =>
        Task.Run(() => query.GetAsync(ct), ct);
}
