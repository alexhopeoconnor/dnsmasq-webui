using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace DnsmasqWebUI.Tests.Services.Dnsmasq.Queries;

public sealed class BrowserTestingStatusFaultTests
{
    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    [InlineData("Staging")]
    public void Marker_cannot_activate_outside_explicit_Testing_environment(string environmentName)
    {
        var marker = CreateMarker();
        try
        {
            BrowserTestingStatusFault.ThrowIfArmed(new TestHostEnvironment(environmentName), marker);

            Assert.True(File.Exists(marker));
        }
        finally
        {
            DeleteDirectory(marker);
        }
    }

    [Fact]
    public void Missing_explicit_marker_path_cannot_activate_even_in_Testing()
    {
        var marker = CreateMarker();
        try
        {
            BrowserTestingStatusFault.ThrowIfArmed(new TestHostEnvironment("Testing"), null);

            Assert.True(File.Exists(marker));
        }
        finally
        {
            DeleteDirectory(marker);
        }
    }

    [Fact]
    public void Testing_marker_is_consumed_once_before_throwing()
    {
        var marker = CreateMarker();
        try
        {
            var environment = new TestHostEnvironment("Testing");
            var error = Assert.Throws<InvalidOperationException>(() =>
                BrowserTestingStatusFault.ThrowIfArmed(environment, marker));

            Assert.Contains("one-shot status-load failure", error.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(marker));
            BrowserTestingStatusFault.ThrowIfArmed(environment, marker);
        }
        finally
        {
            DeleteDirectory(marker);
        }
    }

    private static string CreateMarker()
    {
        var directory = Path.Combine(Path.GetTempPath(), "dnsmasq-browser-status-fault-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var marker = Path.Combine(directory, "fail-once");
        File.WriteAllText(marker, "armed");
        return marker;
    }

    private static void DeleteDirectory(string marker)
    {
        var directory = Path.GetDirectoryName(marker);
        if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "DnsmasqWebUI.Tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
