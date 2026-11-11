using Xunit;

namespace DnsmasqWebUI.BrowserTests;

/// <summary>
/// Discovery-time opt-in for browser tests. xUnit v2 reports a runtime dynamic skip as a
/// failure through some VSTest adapters, so disabled acceptance tests must be skipped before
/// their async fixture is initialized.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class BrowserFactAttribute : FactAttribute
{
    public BrowserFactAttribute()
    {
        if (!BrowserHarnessSettings.IsEnabledForCurrentProcess())
        {
            Skip = "Browser acceptance tests are opt-in. Run scripts/run-browser-tests.sh against an isolated fixture.";
        }
    }
}
