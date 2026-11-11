using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Leases.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;
using DnsmasqWebUI.Models.Dhcp;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries;

public sealed class LeasesQueryService(ILeasesFileService leasesService, ILeasesCache cache) : ILeasesQueryService
{
    public async Task<LeasesResult> GetAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (forceRefresh)
            cache.Invalidate();

        var (available, entries) = await leasesService.TryReadAsync(ct);
        if (!available)
            return new LeasesResult(false, null, "Leases not configured.");
        return entries == null
            ? new LeasesResult(true, Array.Empty<LeaseEntry>(), "Leases file not readable.")
            : new LeasesResult(true, entries, null);
    }
}
