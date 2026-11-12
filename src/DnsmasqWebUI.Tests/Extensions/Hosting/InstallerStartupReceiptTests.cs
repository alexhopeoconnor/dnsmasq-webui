using DnsmasqWebUI.Extensions.Hosting;

namespace DnsmasqWebUI.Tests.Extensions.Hosting;

public sealed class InstallerStartupReceiptTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "dnsmasq-startup-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Ordinary_start_does_not_create_a_receipt_or_require_a_directory()
    {
        InstallerStartupReceipt.WriteIfRequested(_directory, 42);
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public void Requested_start_writes_the_exact_token_and_process_identity_privately()
    {
        Directory.CreateDirectory(Path.Combine(_directory, ".dnsmasq-webui-startup"));
        File.WriteAllText(Path.Combine(_directory, InstallerStartupReceipt.TokenFileName), "activation-123\n");

        InstallerStartupReceipt.WriteIfRequested(_directory, 42);

        var receipt = Path.Combine(_directory, InstallerStartupReceipt.ReadyFileName);
        Assert.Equal("activation-123 42\n", File.ReadAllText(receipt));
        if (OperatingSystem.IsLinux())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(receipt));
    }

    [Fact]
    public void Invalid_token_cannot_create_a_success_receipt()
    {
        Directory.CreateDirectory(Path.Combine(_directory, ".dnsmasq-webui-startup"));
        File.WriteAllText(Path.Combine(_directory, InstallerStartupReceipt.TokenFileName), "token\nother");

        Assert.Throws<IOException>(() => InstallerStartupReceipt.WriteIfRequested(_directory, 42));
        Assert.False(File.Exists(Path.Combine(_directory, InstallerStartupReceipt.ReadyFileName)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }
}
