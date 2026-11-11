using Microsoft.Extensions.Hosting;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries;

/// <summary>
/// A deliberately narrow acceptance-fixture fault. It is inert unless the host explicitly runs
/// as <c>Testing</c> and supplies a marker path through configuration. A successful arm consumes
/// the marker before throwing, so Retry can exercise real recovery rather than a permanent fault.
/// </summary>
internal static class BrowserTestingStatusFault
{
    public const string MarkerPathConfigurationKey = "BrowserTesting:StatusLoadFailureMarkerPath";

    public static void ThrowIfArmed(IHostEnvironment environment, string? configuredMarkerPath)
    {
        if (!environment.IsEnvironment("Testing") || string.IsNullOrWhiteSpace(configuredMarkerPath))
            return;

        string markerPath;
        try
        {
            markerPath = Path.GetFullPath(configuredMarkerPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // A bad explicit test setting must not turn an ordinary status request into a fault.
            return;
        }

        if (!File.Exists(markerPath))
            return;

        var consumedPath = markerPath + ".consumed-" + Guid.NewGuid().ToString("N");
        try
        {
            // Same-directory rename is atomic on the harness filesystem. Concurrent requests can
            // therefore cause at most one status load to fail.
            File.Move(markerPath, consumedPath);
        }
        catch (FileNotFoundException)
        {
            return;
        }

        try
        {
            File.Delete(consumedPath);
        }
        catch
        {
            // The fault was still consumed because the original marker no longer exists.
        }

        throw new InvalidOperationException(
            "Browser acceptance fixture armed a one-shot status-load failure. Retry should recover.");
    }
}
