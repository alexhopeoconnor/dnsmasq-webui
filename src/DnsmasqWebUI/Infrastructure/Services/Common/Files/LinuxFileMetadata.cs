using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace DnsmasqWebUI.Infrastructure.Services.Common.Files;

/// <summary>
/// Linux regular-file access metadata. Captures owner, group, mode and extended attributes,
/// including POSIX access ACLs and SELinux labels. Unsupported metadata is an error, never a
/// reason to replace a file with different permissions. Timestamps and inode identity are
/// used to detect concurrent changes, but are not restored by an atomic content replacement.
/// </summary>
public sealed class LinuxFileMetadata
{
    private const int AtCurrentDirectory = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const int AtEmptyPath = 0x1000;
    private const uint RequiredStats = 0x3df; // type, mode, nlink, uid, gid, mtime, ctime, inode, size
    private const int NoEntry = 2;
    private const int NotSupported = 95;
    private const int AlreadyExists = 17;
    private const int MaxAttributeBytes = 1024 * 1024;
    private readonly Statx _stat;
    private readonly IReadOnlyDictionary<string, byte[]> _attributes;

    private LinuxFileMetadata(Statx stat, IReadOnlyDictionary<string, byte[]> attributes)
    {
        _stat = stat;
        _attributes = attributes;
    }

    public uint OwnerId => _stat.OwnerId;
    public uint GroupId => _stat.GroupId;
    public UnixFileMode Mode => (UnixFileMode)(_stat.Mode & 0xfff);

    /// <summary>
    /// Serializes only the access metadata required to recreate an original target. Backups
    /// deliberately keep this separately from their own file metadata: a backup can be copied
    /// or have its mode tightened without changing the permissions restored to the live target.
    /// </summary>
    internal byte[] ToManifestBytes()
    {
        var attributes = _attributes.ToDictionary(
            pair => pair.Key,
            pair => Convert.ToBase64String(pair.Value),
            StringComparer.Ordinal);
        return JsonSerializer.SerializeToUtf8Bytes(new MetadataManifest(OwnerId, GroupId, (ushort)Mode, attributes));
    }

    /// <summary>Reads a metadata manifest written by <see cref="ToManifestBytes"/>.</summary>
    internal static LinuxFileMetadata FromManifestBytes(ReadOnlySpan<byte> bytes)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<MetadataManifest>(bytes)
                ?? throw new IOException("The metadata manifest is empty.");
            if (manifest.Mode > 0xfff)
                throw new IOException("The metadata manifest contains an invalid Unix file mode.");

            var attributes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var totalAttributeBytes = 0;
            foreach (var pair in manifest.Attributes ?? new Dictionary<string, string>(StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || pair.Key.IndexOf('\0') >= 0)
                    throw new IOException("The metadata manifest contains an invalid extended-attribute name.");
                if (pair.Key is "security.capability" or "security.ima" or "security.evm")
                    throw new IOException($"The metadata manifest contains unsupported extended attribute '{pair.Key}'.");
                var value = Convert.FromBase64String(pair.Value);
                totalAttributeBytes = checked(totalAttributeBytes + value.Length);
                if (totalAttributeBytes > MaxAttributeBytes)
                    throw new IOException("The metadata manifest contains too much extended-attribute data.");
                attributes.Add(pair.Key, value);
            }

            return new LinuxFileMetadata(
                new Statx
                {
                    OwnerId = manifest.OwnerId,
                    GroupId = manifest.GroupId,
                    Mode = manifest.Mode
                },
                attributes);
        }
        catch (JsonException ex)
        {
            throw new IOException("The metadata manifest is not valid JSON.", ex);
        }
        catch (FormatException ex)
        {
            throw new IOException("The metadata manifest contains invalid extended-attribute data.", ex);
        }
        catch (OverflowException ex)
        {
            throw new IOException("The metadata manifest contains too much extended-attribute data.", ex);
        }
    }

    internal static void EnsureDirectory(string path, UnixFileMode creationMode)
    {
        EnsureLinux();
        var missing = new Stack<string>();
        var current = Path.GetFullPath(path);
        while (!Directory.Exists(current))
        {
            missing.Push(current);
            current = Path.GetDirectoryName(current)
                ?? throw new IOException($"Cannot find an existing parent directory for '{path}'.");
        }

        while (missing.TryPop(out var directory))
        {
            if (Native.Mkdir(directory, (uint)creationMode) != 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == AlreadyExists && Directory.Exists(directory))
                    continue; // Another writer created it; its permissions are not ours to change.
                throw NativeError($"create directory '{directory}'", error);
            }
            using (var handle = OpenDirectory(directory))
            {
                // mkdir respects umask. Set the policy only on a directory we created.
                SetMode(handle, creationMode);
                SyncHandle(handle, directory);
            }
            SyncDirectory(Path.GetDirectoryName(directory)!);
        }
    }

    /// <summary>
    /// Makes a transaction directory private without relying on managed APIs that are unavailable
    /// on other platforms. A symlink is rejected before it can become a recovery-data location.
    /// </summary>
    internal static void EnsurePrivateDirectory(string path, UnixFileMode mode)
    {
        EnsureLinux();
        var fullPath = Path.GetFullPath(path);
        var existing = ReadPathStat(fullPath);
        if (existing != null && (existing.Value.Mode & 0xf000) != 0x4000)
            throw new IOException($"Cannot use '{fullPath}' as a private backup directory: it is not a directory.");

        EnsureDirectory(fullPath, mode);
        using var handle = OpenDirectory(fullPath);
        SetMode(handle, mode);
        var applied = ReadHandleStat(handle);
        if ((applied.Mode & 0xfff) != (ushort)mode)
            throw new IOException($"Cannot make backup directory '{fullPath}' private.");
        SyncHandle(handle, fullPath);
    }

    internal static void SyncDirectory(string directory)
    {
        using var handle = OpenDirectory(directory);
        SyncHandle(handle, directory);
    }

    private static SafeFileHandle OpenDirectory(string directory)
    {
        // O_DIRECTORY differs on 32-bit ARM; O_CLOEXEC and O_NONBLOCK have the same values
        // on our Linux x64, arm64 and arm targets. Verify the opened file's type via statx.
        var descriptor = Native.Open(directory, 0x80000 | 0x800); // O_CLOEXEC | O_NONBLOCK, O_RDONLY
        if (descriptor < 0)
            throw NativeError($"open directory '{directory}' for synchronization");
        var handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        try
        {
            if ((ReadHandleStat(handle).Mode & 0xf000) != 0x4000)
                throw new IOException($"Cannot synchronize '{directory}': the opened path is not a directory.");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void SyncHandle(SafeFileHandle handle, string path)
    {
        if (Native.Fsync(handle) != 0)
            throw NativeError($"synchronize '{path}'");
    }

    /// <summary>Missing files return null. Links, directories and other nonregular files are rejected.</summary>
    public static LinuxFileMetadata? Capture(string path)
    {
        EnsureLinux();
        var stat = ReadPathStat(path);
        if (stat == null)
            return null;

        ValidateRegularFile(stat.Value, path);
        var attributes = ReadAttributes(path);
        foreach (var name in attributes.Keys)
        {
            // These attributes describe executable privileges or content signatures. Reusing
            // them on new configuration content is not a faithful or safe preservation policy.
            if (name is "security.capability" or "security.ima" or "security.evm")
                throw new IOException($"Cannot replace '{path}': extended attribute '{name}' is not supported for managed configuration files.");
        }

        var metadata = new LinuxFileMetadata(stat.Value, attributes);
        metadata.VerifyUnchanged(path);
        return metadata;
    }

    internal static void VerifyUnchanged(string path, LinuxFileMetadata? expected)
    {
        if (expected != null)
        {
            expected.VerifyUnchanged(path);
            return;
        }
        if (ReadPathStat(path) != null)
            throw new IOException($"Cannot replace '{path}': the target was created while the write was being prepared.");
    }

    private void VerifyUnchanged(string path)
    {
        var current = ReadPathStat(path);
        if (current == null || !_stat.SameVersionAs(current.Value))
            throw new IOException($"Cannot replace '{path}': the target changed while the write was being prepared.");
    }

    internal void ApplyTo(SafeFileHandle handle)
    {
        var current = ReadHandleStat(handle);
        if ((current.OwnerId != OwnerId || current.GroupId != GroupId) &&
            Native.Fchown(handle, OwnerId, GroupId) != 0)
            throw NativeError("preserve file owner/group");

        // Ownership changes can clear mode bits; mode changes can alter ACL masks. Restore
        // ownership first, mode second, then the complete original attribute set.
        SetMode(handle, Mode);
        var inherited = ReadAttributes(handle);
        foreach (var name in inherited.Keys.Except(_attributes.Keys, StringComparer.Ordinal))
        {
            if (Native.Fremovexattr(handle, name) != 0)
                throw NativeError($"remove inherited extended attribute '{name}'");
        }
        foreach (var (name, value) in _attributes)
        {
            if (inherited.TryGetValue(name, out var existing) && existing.AsSpan().SequenceEqual(value))
                continue;
            if (Native.Fsetxattr(handle, name, value, (nuint)value.Length, 0) != 0)
                throw NativeError($"preserve extended attribute '{name}'");
        }

        var applied = ReadHandleStat(handle);
        var appliedAttributes = ReadAttributes(handle);
        if (applied.OwnerId != OwnerId || applied.GroupId != GroupId ||
            (applied.Mode & 0xfff) != (ushort)Mode || !AttributesEqual(_attributes, appliedAttributes))
            throw new IOException("The replacement file's owner, permissions, or extended attributes could not be preserved exactly.");
    }

    internal static void SetMode(SafeFileHandle handle, UnixFileMode mode)
    {
        if (Native.Fchmod(handle, (uint)mode) != 0)
            throw NativeError("set replacement file permissions");
    }

    private static bool AttributesEqual(IReadOnlyDictionary<string, byte[]> expected, IReadOnlyDictionary<string, byte[]> actual) =>
        expected.Count == actual.Count && expected.All(pair =>
            actual.TryGetValue(pair.Key, out var value) && value.AsSpan().SequenceEqual(pair.Value));

    private static Statx? ReadPathStat(string path)
    {
        EnsureLinux();
        if (Native.Statx(AtCurrentDirectory, path, AtSymlinkNoFollow, RequiredStats, out var stat) == 0)
        {
            ValidateAvailableStats(stat);
            return stat;
        }
        var error = Marshal.GetLastPInvokeError();
        if (error == NoEntry)
            return null;
        throw NativeError($"inspect '{path}'", error);
    }

    private static Statx ReadHandleStat(SafeFileHandle handle)
    {
        if (Native.StatxHandle(handle, "", AtEmptyPath, RequiredStats, out var stat) != 0)
            throw NativeError("inspect replacement file");
        ValidateAvailableStats(stat);
        return stat;
    }

    private static void ValidateAvailableStats(Statx stat)
    {
        if ((stat.Mask & RequiredStats) != RequiredStats)
            throw new IOException("The filesystem did not provide the metadata required for a safe atomic replacement.");
    }

    private static void ValidateRegularFile(Statx stat, string path)
    {
        if ((stat.Mode & 0xf000) != 0x8000)
            throw new IOException($"Cannot replace '{path}': only regular files are supported; symbolic links and other file types are not supported.");
        if (stat.LinkCount != 1)
            throw new IOException($"Cannot replace '{path}': files with multiple hard links are not supported.");
    }

    private static IReadOnlyDictionary<string, byte[]> ReadAttributes(string path) => ReadAttributes(
        buffer => Native.Llistxattr(path, buffer, (nuint)(buffer?.Length ?? 0)),
        (name, buffer) => Native.Lgetxattr(path, name, buffer, (nuint)(buffer?.Length ?? 0)));

    private static IReadOnlyDictionary<string, byte[]> ReadAttributes(SafeFileHandle handle) => ReadAttributes(
        buffer => Native.Flistxattr(handle, buffer, (nuint)(buffer?.Length ?? 0)),
        (name, buffer) => Native.Fgetxattr(handle, name, buffer, (nuint)(buffer?.Length ?? 0)));

    private static IReadOnlyDictionary<string, byte[]> ReadAttributes(
        Func<byte[]?, nint> list,
        Func<string, byte[]?, nint> get)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var length = list(null);
        if (length < 0 && Marshal.GetLastPInvokeError() == NotSupported)
            return result;
        var names = new byte[CheckedLength(length, "list extended attributes")];
        if (names.Length == 0)
            return result;
        var actualLength = CheckedLength(list(names), "read extended attribute names");
        foreach (var name in Encoding.UTF8.GetString(names, 0, actualLength).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var value = new byte[CheckedLength(get(name, null), $"measure extended attribute '{name}'")];
            var read = CheckedLength(get(name, value), $"read extended attribute '{name}'");
            if (read != value.Length)
                throw new IOException($"Extended attribute '{name}' changed while it was being read.");
            result.Add(name, value);
        }
        return result;
    }

    private static int CheckedLength(nint length, string operation)
    {
        if (length < 0)
            throw NativeError(operation);
        if (length > MaxAttributeBytes)
            throw new IOException($"Cannot {operation}: metadata exceeds the supported size.");
        return (int)length;
    }

    private static IOException NativeError(string operation, int? error = null) =>
        new($"Cannot {operation}: {new Win32Exception(error ?? Marshal.GetLastPInvokeError()).Message}.");

    private sealed record MetadataManifest(
        uint OwnerId,
        uint GroupId,
        ushort Mode,
        Dictionary<string, string>? Attributes);

    private static void EnsureLinux()
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Metadata-preserving managed file writes require Linux.");
    }

    // Linux statx is a fixed-size kernel ABI, unlike libc's architecture-dependent struct stat.
    // Offsets are defined by linux/stat.h; reserved fields are retained through Size = 256.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint LinkCount;
        [FieldOffset(20)] public uint OwnerId;
        [FieldOffset(24)] public uint GroupId;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(96)] public long ChangeSeconds;
        [FieldOffset(104)] public uint ChangeNanoseconds;
        [FieldOffset(112)] public long ModifiedSeconds;
        [FieldOffset(120)] public uint ModifiedNanoseconds;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;

        public readonly bool SameVersionAs(Statx other) =>
            Inode == other.Inode && DeviceMajor == other.DeviceMajor && DeviceMinor == other.DeviceMinor &&
            LinkCount == other.LinkCount && OwnerId == other.OwnerId && GroupId == other.GroupId &&
            Mode == other.Mode && Size == other.Size &&
            ChangeSeconds == other.ChangeSeconds && ChangeNanoseconds == other.ChangeNanoseconds &&
            ModifiedSeconds == other.ModifiedSeconds && ModifiedNanoseconds == other.ModifiedNanoseconds;
    }

    private static class Native
    {
        [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
        internal static extern int Statx(int directory, string path, int flags, uint mask, out Statx stat);
        [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
        internal static extern int StatxHandle(SafeFileHandle directory, string path, int flags, uint mask, out Statx stat);
        [DllImport("libc", EntryPoint = "fchown", SetLastError = true)]
        internal static extern int Fchown(SafeFileHandle handle, uint owner, uint group);
        [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
        internal static extern int Mkdir(string path, uint mode);
        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        internal static extern int Open(string path, int flags);
        [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
        internal static extern int Fsync(SafeFileHandle handle);
        [DllImport("libc", EntryPoint = "fchmod", SetLastError = true)]
        internal static extern int Fchmod(SafeFileHandle handle, uint mode);
        [DllImport("libc", EntryPoint = "llistxattr", SetLastError = true)]
        internal static extern nint Llistxattr(string path, [Out] byte[]? buffer, nuint size);
        [DllImport("libc", EntryPoint = "lgetxattr", SetLastError = true)]
        internal static extern nint Lgetxattr(string path, string name, [Out] byte[]? buffer, nuint size);
        [DllImport("libc", EntryPoint = "flistxattr", SetLastError = true)]
        internal static extern nint Flistxattr(SafeFileHandle handle, [Out] byte[]? buffer, nuint size);
        [DllImport("libc", EntryPoint = "fgetxattr", SetLastError = true)]
        internal static extern nint Fgetxattr(SafeFileHandle handle, string name, [Out] byte[]? buffer, nuint size);
        [DllImport("libc", EntryPoint = "fsetxattr", SetLastError = true)]
        internal static extern int Fsetxattr(SafeFileHandle handle, string name, byte[] value, nuint size, int flags);
        [DllImport("libc", EntryPoint = "fremovexattr", SetLastError = true)]
        internal static extern int Fremovexattr(SafeFileHandle handle, string name);
    }
}
