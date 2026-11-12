using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using DnsmasqWebUI.Infrastructure.Services.Common.Files;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Config;
using DnsmasqWebUI.Models.Config;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DnsmasqWebUI.Tests.Services.Common.Files;

// umask-changing cases execute only in a filtered child test process. The collection also
// serializes theory rows inside that child; the main test runner never changes its umask.
[CollectionDefinition("Linux file permissions", DisableParallelization = true)]
public sealed class LinuxFilePermissionsCollection;

[Collection("Linux file permissions")]
[SupportedOSPlatform("linux")]
public sealed class AtomicFileWriterTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "dnsmasq-atomic-" + Guid.NewGuid().ToString("N"));
    private string Target => Path.Combine(_directory, "managed.hosts");

    public AtomicFileWriterTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public async Task New_file_is_readable_by_dnsmasq_even_with_a_private_umask()
    {
        if (await RunInChildProcessAsync()) return;
        var previousMask = Native.Umask(0x3f); // 0077
        try
        {
            await AtomicFileWriter.WriteAllLinesAsync(Target, ["192.0.2.1 router"]);

            Assert.Equal((UnixFileMode)0x1a4, File.GetUnixFileMode(Target)); // 0644
            Assert.Equal("192.0.2.1 router" + Environment.NewLine, await File.ReadAllTextAsync(Target));
        }
        finally
        {
            Native.Umask(previousMask);
        }
    }

    [Fact]
    public async Task Config_writer_creates_readable_implicit_hosts_and_preserves_config_permissions()
    {
        if (await RunInChildProcessAsync()) return;
        var main = Path.Combine(_directory, "dnsmasq.conf");
        var managedConfig = Path.Combine(_directory, "managed.conf");
        await File.WriteAllTextAsync(main, "port=53\n");
        var options = Options.Create(new DnsmasqOptions
        {
            MainConfigPath = main,
            ManagedFileName = "managed.conf",
            ManagedHostsFileName = "managed.hosts"
        });
        using var cache = new ConfigSetCache(options, NullLogger<ConfigSetCache>.Instance);
        var service = new DnsmasqConfigService(new DnsmasqConfigSetService(cache), cache, NullLogger<DnsmasqConfigService>.Instance);
        var previousMask = Native.Umask(0x3f);
        try
        {
            await service.WriteManagedConfigAsync([]);
            Assert.Equal((UnixFileMode)0x1a4, File.GetUnixFileMode(Target));
            Assert.Equal((UnixFileMode)0x1a4, File.GetUnixFileMode(managedConfig));

            File.SetUnixFileMode(managedConfig, (UnixFileMode)0x1a0);
            await service.WriteManagedConfigAsync([]);

            Assert.Equal((UnixFileMode)0x1a0, File.GetUnixFileMode(managedConfig));
            Assert.Contains($"addn-hosts={Target}", await File.ReadAllTextAsync(managedConfig));
        }
        finally
        {
            Native.Umask(previousMask);
        }
    }

    [Fact]
    public async Task New_parent_directories_are_traversable_under_private_umask_without_changing_existing_parents()
    {
        if (await RunInChildProcessAsync()) return;
        File.SetUnixFileMode(_directory, (UnixFileMode)0x1c0); // existing 0700
        var first = Path.Combine(_directory, "new-parent");
        var second = Path.Combine(first, "new-child");
        var previousMask = Native.Umask(0x3f);
        try
        {
            await AtomicFileWriter.WriteAllLinesAsync(Path.Combine(second, "hosts"), ["192.0.2.1 router"]);

            Assert.Equal((UnixFileMode)0x1ed, File.GetUnixFileMode(first)); // new 0755
            Assert.Equal((UnixFileMode)0x1ed, File.GetUnixFileMode(second));
            Assert.Equal((UnixFileMode)0x1c0, File.GetUnixFileMode(_directory));
        }
        finally
        {
            Native.Umask(previousMask);
        }
    }

    [Fact]
    public void Private_backup_directory_is_tightened_and_verified()
    {
        var backupDirectory = Path.Combine(_directory, ".dnsmasq-webui-backups");
        Directory.CreateDirectory(backupDirectory);
        File.SetUnixFileMode(backupDirectory, (UnixFileMode)0x1ed); // deliberately too broad

        AtomicFileWriter.EnsurePrivateDirectory(backupDirectory);

        Assert.Equal((UnixFileMode)0x1c0, File.GetUnixFileMode(backupDirectory)); // 0700
    }

    [Theory]
    [InlineData(0x180)] // 0600
    [InlineData(0x1a0)] // 0640
    [InlineData(0x1a4)] // 0644
    public async Task Replacement_preserves_existing_mode_owner_and_group(int mode)
    {
        if (await RunInChildProcessAsync()) return;
        await File.WriteAllTextAsync(Target, "original");
        File.SetUnixFileMode(Target, (UnixFileMode)mode);
        var before = LinuxFileMetadata.Capture(Target)!;
        var previousMask = Native.Umask(0x3f);
        try
        {
            await AtomicFileWriter.WriteAllBytesAsync(Target, "replacement"u8.ToArray());

            var after = LinuxFileMetadata.Capture(Target)!;
            Assert.Equal(before.Mode, after.Mode);
            Assert.Equal(before.OwnerId, after.OwnerId);
            Assert.Equal(before.GroupId, after.GroupId);
            Assert.Equal("replacement", await File.ReadAllTextAsync(Target));
            AssertNoTemporaryFiles();
        }
        finally
        {
            Native.Umask(previousMask);
        }
    }

    private static async Task<bool> RunInChildProcessAsync([CallerMemberName] string testMethod = "")
    {
        const string childVariable = "DNSMASQ_WEBUI_UMASK_CHILD";
        if (Environment.GetEnvironmentVariable(childVariable) == testMethod)
            return false;

        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(typeof(AtomicFileWriterTests).Assembly.Location);
        start.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName=" + typeof(AtomicFileWriterTests).FullName + "." + testMethod);
        start.Environment[childVariable] = testMethod;
        using var child = System.Diagnostics.Process.Start(start)!;
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));
        }
        catch
        {
            child.Kill(entireProcessTree: true);
            throw;
        }
        Assert.True(child.ExitCode == 0, await stdout + Environment.NewLine + await stderr);
        return true;
    }

    [Fact]
    public async Task Replacement_preserves_extended_attributes_and_named_access_acl()
    {
        await File.WriteAllTextAsync(Target, "original");
        SetAttribute(Target, "user.dnsmasq-test", "source metadata"u8.ToArray());
        var acl = NamedUserAcl();
        SetAttribute(Target, "system.posix_acl_access", acl);
        var mode = File.GetUnixFileMode(Target);

        await AtomicFileWriter.WriteAllBytesAsync(Target, "replacement"u8.ToArray());

        Assert.Equal("source metadata"u8.ToArray(), ReadAttribute(Target, "user.dnsmasq-test"));
        Assert.Equal(acl, ReadAttribute(Target, "system.posix_acl_access"));
        Assert.Equal(mode, File.GetUnixFileMode(Target));
    }

    [Fact]
    public async Task Metadata_application_failure_leaves_the_original_file_untouched()
    {
        await File.WriteAllTextAsync(Target, "original");
        File.SetUnixFileMode(Target, (UnixFileMode)0x1a0);
        var before = LinuxFileMetadata.Capture(Target)!;

        // An ACL xattr must contain a v2 header followed by complete entries. This deliberately
        // malformed value is accepted by the manifest parser but rejected by the kernel's
        // fsetxattr call, exercising failure after the temporary file is written but before
        // its atomic rename can publish it.
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            before.OwnerId,
            before.GroupId,
            Mode = (ushort)before.Mode,
            Attributes = new Dictionary<string, string>
            {
                ["system.posix_acl_access"] = "AQID"
            }
        });
        var invalidMetadata = LinuxFileMetadata.FromManifestBytes(manifest);
        var snapshot = new FileSnapshot(Target, true, "replacement"u8.ToArray(), invalidMetadata);

        await Assert.ThrowsAsync<IOException>(() => AtomicFileWriter.RestoreSnapshotAsync(snapshot));

        Assert.Equal("original", await File.ReadAllTextAsync(Target));
        Assert.Equal((UnixFileMode)0x1a0, File.GetUnixFileMode(Target));
        Assert.Null(ReadAttribute(Target, "system.posix_acl_access"));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task Replacement_removes_temp_acl_inherited_from_directory_when_original_had_none()
    {
        await File.WriteAllTextAsync(Target, "original");
        File.SetUnixFileMode(Target, (UnixFileMode)0x1a0);
        Assert.Null(ReadAttribute(Target, "system.posix_acl_access"));
        SetAttribute(_directory, "system.posix_acl_default", NamedUserAcl());

        await AtomicFileWriter.WriteAllBytesAsync(Target, "replacement"u8.ToArray());

        Assert.Null(ReadAttribute(Target, "system.posix_acl_access"));
        Assert.Equal((UnixFileMode)0x1a0, File.GetUnixFileMode(Target));
    }

    [Fact]
    public async Task Snapshot_restore_recovers_original_content_permissions_and_attributes()
    {
        await File.WriteAllTextAsync(Target, "original");
        File.SetUnixFileMode(Target, (UnixFileMode)0x1a0);
        SetAttribute(Target, "user.dnsmasq-test", "original metadata"u8.ToArray());
        var snapshot = await AtomicFileWriter.CaptureSnapshotAsync(Target);
        await AtomicFileWriter.WriteAllBytesAsync(Target, "changed"u8.ToArray());
        File.SetUnixFileMode(Target, (UnixFileMode)0x180);
        SetAttribute(Target, "user.dnsmasq-test", "changed metadata"u8.ToArray());
        SetAttribute(Target, "user.new-attribute", "added during transaction"u8.ToArray());

        await AtomicFileWriter.RestoreSnapshotAsync(snapshot);

        Assert.Equal("original", await File.ReadAllTextAsync(Target));
        Assert.Equal((UnixFileMode)0x1a0, File.GetUnixFileMode(Target));
        Assert.Equal("original metadata"u8.ToArray(), ReadAttribute(Target, "user.dnsmasq-test"));
        Assert.Null(ReadAttribute(Target, "user.new-attribute"));
        Assert.Equal(snapshot.Metadata!.OwnerId, LinuxFileMetadata.Capture(Target)!.OwnerId);
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task Snapshot_restore_recreates_deleted_file_with_original_metadata()
    {
        await File.WriteAllTextAsync(Target, "original");
        File.SetUnixFileMode(Target, (UnixFileMode)0x1a0);
        var snapshot = await AtomicFileWriter.CaptureSnapshotAsync(Target);
        File.Delete(Target);

        await AtomicFileWriter.RestoreSnapshotAsync(snapshot);

        Assert.Equal("original", await File.ReadAllTextAsync(Target));
        Assert.Equal((UnixFileMode)0x1a0, File.GetUnixFileMode(Target));
    }

    [Fact]
    public async Task Snapshot_restore_removes_file_created_by_transaction()
    {
        var snapshot = await AtomicFileWriter.CaptureSnapshotAsync(Target);
        await AtomicFileWriter.WriteAllBytesAsync(Target, "new file"u8.ToArray());

        await AtomicFileWriter.RestoreSnapshotAsync(snapshot);

        Assert.False(File.Exists(Target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Symbolic_link_targets_are_rejected_without_changing_the_link_or_referent(bool dangling)
    {
        var referent = Path.Combine(_directory, "external.hosts");
        if (!dangling)
            await File.WriteAllTextAsync(referent, "external");
        File.CreateSymbolicLink(Target, referent);

        var exception = await Assert.ThrowsAsync<IOException>(() => AtomicFileWriter.WriteAllBytesAsync(Target, "new"u8.ToArray()));

        Assert.Contains("symbolic links", exception.Message);
        Assert.Equal(referent, new FileInfo(Target).LinkTarget);
        if (!dangling)
            Assert.Equal("external", await File.ReadAllTextAsync(referent));
        else
            Assert.False(File.Exists(referent));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task Hard_link_targets_are_rejected_without_breaking_aliases()
    {
        await File.WriteAllTextAsync(Target, "original");
        var alias = Path.Combine(_directory, "alias.hosts");
        Assert.Equal(0, Native.Link(Target, alias));

        var exception = await Assert.ThrowsAsync<IOException>(() => AtomicFileWriter.WriteAllBytesAsync(Target, "new"u8.ToArray()));

        Assert.Contains("hard links", exception.Message);
        Assert.Equal("original", await File.ReadAllTextAsync(Target));
        Assert.Equal("original", await File.ReadAllTextAsync(alias));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task Fifo_is_rejected_without_opening_or_blocking_on_it()
    {
        Assert.Equal(0, Native.Mkfifo(Target, 0x180));

        var exception = await Assert.ThrowsAsync<IOException>(() => AtomicFileWriter.WriteAllBytesAsync(Target, "new"u8.ToArray()));

        Assert.Contains("regular files", exception.Message);
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task Directory_target_is_rejected_without_changing_its_children()
    {
        Directory.CreateDirectory(Target);
        await File.WriteAllTextAsync(Path.Combine(Target, "keep"), "original");

        await Assert.ThrowsAsync<IOException>(() => AtomicFileWriter.WriteAllBytesAsync(Target, "new"u8.ToArray()));

        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(Target, "keep")));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task Cancellation_during_preparation_does_not_replace_original_or_leave_temporary_files()
    {
        await File.WriteAllTextAsync(Target, "original");
        using var cancellation = new CancellationTokenSource();
        using var content = new CallbackMemory("new"u8.ToArray(), cancellation.Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AtomicFileWriter.WriteAllBytesAsync(Target, content.Buffer, cancellation.Token));

        Assert.Equal("original", await File.ReadAllTextAsync(Target));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task External_change_during_preparation_is_retained_and_replacement_is_rejected()
    {
        await File.WriteAllTextAsync(Target, "original");
        using var content = new CallbackMemory("new"u8.ToArray(), () => File.WriteAllText(Target, "external change"));

        var exception = await Assert.ThrowsAsync<IOException>(() => AtomicFileWriter.WriteAllBytesAsync(Target, content.Buffer));

        Assert.Contains("changed", exception.Message);
        Assert.Equal("external change", await File.ReadAllTextAsync(Target));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task Restore_of_missing_snapshot_does_not_delete_a_substituted_symbolic_link()
    {
        var snapshot = await AtomicFileWriter.CaptureSnapshotAsync(Target);
        File.CreateSymbolicLink(Target, "external.hosts");

        await Assert.ThrowsAsync<IOException>(() => AtomicFileWriter.RestoreSnapshotAsync(snapshot));

        Assert.Equal("external.hosts", new FileInfo(Target).LinkTarget);
    }

    private void AssertNoTemporaryFiles() => Assert.Empty(Directory.GetFiles(_directory, ".*.tmp"));

    private static void SetAttribute(string path, string name, byte[] value) =>
        Assert.True(Native.Setxattr(path, name, value, (nuint)value.Length, 0) == 0,
            $"setxattr {name} failed with errno {Marshal.GetLastPInvokeError()}; these Linux tests require a filesystem with xattr/ACL support.");

    private static byte[]? ReadAttribute(string path, string name)
    {
        var size = Native.Getxattr(path, name, null, 0);
        if (size < 0 && Marshal.GetLastPInvokeError() == 61) // ENODATA
            return null;
        Assert.True(size >= 0, $"getxattr failed: {Marshal.GetLastPInvokeError()}");
        var bytes = new byte[(int)size];
        Assert.Equal(size, Native.Getxattr(path, name, bytes, (nuint)bytes.Length));
        return bytes;
    }

    private static byte[] NamedUserAcl()
    {
        // Linux POSIX ACL xattr ABI: v2 header followed by little-endian tag/permissions/id.
        (ushort Tag, ushort Permissions, uint Id)[] entries =
        [
            (0x01, 6, uint.MaxValue),
            (0x02, 4, 65534),
            (0x04, 0, uint.MaxValue),
            (0x10, 4, uint.MaxValue),
            (0x20, 0, uint.MaxValue)
        ];
        var bytes = new byte[4 + entries.Length * 8];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 2);
        for (var i = 0; i < entries.Length; i++)
        {
            var offset = 4 + i * 8;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), entries[i].Tag);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset + 2), entries[i].Permissions);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 4), entries[i].Id);
        }
        return bytes;
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class CallbackMemory(byte[] bytes, Action onFirstAccess) : MemoryManager<byte>
    {
        private int _accessed;
        public Memory<byte> Buffer => CreateMemory(bytes.Length);
        private void Access()
        {
            if (Interlocked.Exchange(ref _accessed, 1) == 0)
                onFirstAccess();
        }
        public override Span<byte> GetSpan() { Access(); return bytes; }
        public override MemoryHandle Pin(int elementIndex = 0) { Access(); return bytes.AsMemory(elementIndex).Pin(); }
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    private static class Native
    {
        [DllImport("libc", EntryPoint = "umask")] internal static extern uint Umask(uint mode);
        [DllImport("libc", EntryPoint = "link", SetLastError = true)] internal static extern int Link(string oldPath, string newPath);
        [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)] internal static extern int Mkfifo(string path, uint mode);
        [DllImport("libc", EntryPoint = "setxattr", SetLastError = true)] internal static extern int Setxattr(string path, string name, byte[] value, nuint size, int flags);
        [DllImport("libc", EntryPoint = "getxattr", SetLastError = true)] internal static extern nint Getxattr(string path, string name, [Out] byte[]? value, nuint size);
    }
}
