using Xunit;

namespace DnsmasqWebUI.BrowserTests;

/// <summary>
/// Every scenario changes the same disposable DNS fixture. Keep them serial even when the test
/// runner has parallel execution enabled globally.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BrowserAcceptanceCollection
{
    public const string Name = "dnsmasq-browser-acceptance";
}
