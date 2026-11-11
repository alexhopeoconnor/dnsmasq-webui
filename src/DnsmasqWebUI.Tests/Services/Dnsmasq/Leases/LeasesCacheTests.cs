using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Config;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Leases;
using DnsmasqWebUI.Models.Config;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DnsmasqWebUI.Tests.Services.Dnsmasq.Leases;

public sealed class LeasesCacheTests
{
    [Fact]
    public async Task GetOrRefreshAsync_Resolves_A_Cold_Config_Snapshot_Without_Blocking_Construction()
    {
        var directory = Path.Combine(Path.GetTempPath(), "dnsmasq-webui-leases-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var mainConfig = Path.Combine(directory, "dnsmasq.conf");
        var leasesPath = Path.Combine(directory, "dnsmasq.leases");
        ConfigSetCache? configCache = null;
        LeasesCache? leasesCache = null;

        try
        {
            await File.WriteAllTextAsync(mainConfig, $"dhcp-leasefile={leasesPath}\n");
            await File.WriteAllTextAsync(leasesPath, "1234567890 00:11:22:33:44:55 192.0.2.10 example *\n");

            configCache = new ConfigSetCache(
                Options.Create(new DnsmasqOptions { MainConfigPath = mainConfig, ManagedFileName = "managed.conf" }),
                NullLogger<ConfigSetCache>.Instance);
            leasesCache = new LeasesCache(configCache, NullLogger<LeasesCache>.Instance);

            var result = await leasesCache.GetOrRefreshAsync().WaitAsync(TimeSpan.FromSeconds(3));

            Assert.True(result.Available);
            Assert.NotNull(result.Entries);
            Assert.Single(result.Entries!);
            Assert.Equal("192.0.2.10", result.Entries![0].Address);
        }
        finally
        {
            leasesCache?.Dispose();
            configCache?.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }
}
