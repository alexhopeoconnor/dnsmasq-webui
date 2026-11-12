using System.Globalization;
using System.Text;
using DnsmasqWebUI.Infrastructure.Services.Common.Files;

namespace DnsmasqWebUI.Extensions.Hosting;

/// <summary>
/// Optional installer handshake. The token exists only during activation, so ordinary launches
/// never require a writable application directory. ApplicationStarted runs after all hosted
/// startup services and the HTTP listener have completed startup.
/// </summary>
internal static class InstallerStartupReceipt
{
    internal const string TokenFileName = ".dnsmasq-webui-startup/token";
    internal const string ReadyFileName = ".dnsmasq-webui-startup/ready";

    internal static void WriteIfRequested(string directory, int processId)
    {
        var tokenPath = Path.Combine(directory, TokenFileName);
        if (!File.Exists(tokenPath))
            return;

        var token = File.ReadAllText(tokenPath).Trim();
        if (token.Length is 0 or > 256 || token.Any(char.IsWhiteSpace))
            throw new IOException("The installer startup token is invalid.");

        var content = Encoding.UTF8.GetBytes(token + " " + processId.ToString(CultureInfo.InvariantCulture) + "\n");
        AtomicFileWriter.WriteAllBytesAsync(
            Path.Combine(directory, ReadyFileName), content,
            UnixFileMode.UserRead | UnixFileMode.UserWrite).GetAwaiter().GetResult();
    }
}
