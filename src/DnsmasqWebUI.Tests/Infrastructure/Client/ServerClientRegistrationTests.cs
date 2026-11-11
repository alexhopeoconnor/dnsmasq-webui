using DnsmasqWebUI.Extensions.DependencyInjection;
using DnsmasqWebUI.Infrastructure.Client.Abstractions;
using DnsmasqWebUI.Infrastructure.Client.Server;
using Microsoft.Extensions.DependencyInjection;

namespace DnsmasqWebUI.Tests.Infrastructure.Client;

public sealed class ServerClientRegistrationTests
{
    [Fact]
    public void AddDnsmasqApiHttpClients_RegistersOnlyInProcessAdaptersForServerUiContracts()
    {
        var services = new ServiceCollection();

        services.AddDnsmasqApiHttpClients();

        AssertAdapter<IStatusClient, ServerStatusClient>(services);
        AssertAdapter<IConfigSetClient, ServerConfigSetClient>(services);
        AssertAdapter<IReloadClient, ServerReloadClient>(services);
        AssertAdapter<IHostsClient, ServerHostsClient>(services);
        AssertAdapter<IDhcpHostsClient, ServerDhcpHostsClient>(services);
        AssertAdapter<ILeasesClient, ServerLeasesClient>(services);
        AssertAdapter<ILoggingClient, ServerLoggingClient>(services);
    }

    private static void AssertAdapter<TContract, TImplementation>(IServiceCollection services)
    {
        var descriptor = Assert.Single(services, service => service.ServiceType == typeof(TContract));
        Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime);
        Assert.Equal(typeof(TImplementation), descriptor.ImplementationType);
    }
}
