using DnsmasqWebUI.Infrastructure.Helpers.Config;

namespace DnsmasqWebUI.Infrastructure.Services.Common.Files;

/// <summary>
/// Replaces regular Linux files through unique siblings, preserving access metadata before
/// publication. New managed files are explicitly 0644, independent of the process umask.
/// Newly created parent directories are 0755; existing directory permissions are retained.
/// File content and parent directory are synchronized before a write reports success.
/// </summary>
public static class AtomicFileWriter
{
    public const UnixFileMode NewFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite |
                                           UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public static void EnsureDirectory(string path) => LinuxFileMetadata.EnsureDirectory(path, (UnixFileMode)0x1ed);

    /// <summary>
    /// Creates a transaction/backup directory with no access for other users. Unlike ordinary
    /// managed-file parents, an existing backup directory is tightened and verified: its content
    /// and metadata manifests are recovery credentials, not configuration input.
    /// </summary>
    public static void EnsurePrivateDirectory(string path)
    {
        LinuxFileMetadata.EnsurePrivateDirectory(Path.GetFullPath(path), PrivateDirectoryMode);
    }

    public static Task WriteAllLinesAsync(string path, IReadOnlyList<string> lines, CancellationToken ct = default)
    {
        var text = lines.Count == 0 ? "" : string.Join(Environment.NewLine, lines) + Environment.NewLine;
        return WriteAllBytesAsync(path, DnsmasqFileEncoding.Utf8NoBom.GetBytes(text), ct);
    }

    public static Task WriteAllBytesAsync(string path, ReadOnlyMemory<byte> content, CancellationToken ct = default) =>
        WriteAsync(path, content, restoreMetadata: null, NewFileMode, ct);

    /// <summary>Writes a newly-created private file with an explicit creation policy.</summary>
    public static Task WriteAllBytesAsync(
        string path,
        ReadOnlyMemory<byte> content,
        UnixFileMode newFileMode,
        CancellationToken ct = default) =>
        WriteAsync(path, content, restoreMetadata: null, newFileMode, ct);

    public static async Task<FileSnapshot> CaptureSnapshotAsync(string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Metadata-preserving managed file writes require Linux.");
        var fullPath = Path.GetFullPath(path);
        var metadata = LinuxFileMetadata.Capture(fullPath);
        if (metadata == null)
            return new FileSnapshot(fullPath, false, null, null);

        var content = await File.ReadAllBytesAsync(fullPath, ct);
        LinuxFileMetadata.VerifyUnchanged(fullPath, metadata);
        return new FileSnapshot(fullPath, true, content, metadata);
    }

    /// <summary>
    /// Stores a target's access metadata beside its content backup. The manifest is private to
    /// the transaction directory and is intentionally separate from the backup file's own
    /// metadata, which must never dictate permissions on a later restore.
    /// </summary>
    internal static Task WriteMetadataManifestAsync(
        string path,
        LinuxFileMetadata metadata,
        CancellationToken ct = default) =>
        WriteAllBytesAsync(path, metadata.ToManifestBytes(), PrivateFileMode, ct);

    /// <summary>Reads a validated private metadata manifest without trusting its file mode.</summary>
    internal static async Task<LinuxFileMetadata> ReadMetadataManifestAsync(
        string path,
        CancellationToken ct = default)
    {
        var snapshot = await CaptureSnapshotAsync(path, ct);
        if (!snapshot.Existed || snapshot.Content is null)
            throw new FileNotFoundException("Backup metadata manifest was not found.", path);
        return LinuxFileMetadata.FromManifestBytes(snapshot.Content);
    }

    public static async Task RestoreSnapshotAsync(FileSnapshot snapshot, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!snapshot.Existed)
        {
            // Do not follow/remove a link substituted for a target during recovery.
            if (LinuxFileMetadata.Capture(snapshot.Path) != null)
            {
                File.Delete(snapshot.Path);
                LinuxFileMetadata.SyncDirectory(Path.GetDirectoryName(Path.GetFullPath(snapshot.Path))!);
            }
            return;
        }
        if (snapshot.Content == null || snapshot.Metadata == null)
            throw new ArgumentException("An existing file snapshot must contain both content and access metadata.", nameof(snapshot));
        await WriteAsync(snapshot.Path, snapshot.Content, snapshot.Metadata, NewFileMode, ct);
    }

    private static async Task WriteAsync(
        string path,
        ReadOnlyMemory<byte> content,
        LinuxFileMetadata? restoreMetadata,
        UnixFileMode newFileMode,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Metadata-preserving managed file writes require Linux.");
        var fullPath = Path.GetFullPath(path);
        var before = LinuxFileMetadata.Capture(fullPath);
        var directory = Path.GetDirectoryName(fullPath)!;
        EnsureDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporaryPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
            {
                // The writer is also used by synchronous runtime-settings callers. Do not
                // capture their Blazor synchronization context while completing file I/O.
                await stream.WriteAsync(content, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                var metadata = restoreMetadata ?? before;
                if (metadata != null)
                    metadata.ApplyTo(stream.SafeFileHandle);
                else
                    LinuxFileMetadata.SetMode(stream.SafeFileHandle, newFileMode);
                stream.Flush(flushToDisk: true);
            }

            ct.ThrowIfCancellationRequested();
            LinuxFileMetadata.VerifyUnchanged(fullPath, before);
            // Do not overwrite a file created concurrently when the target was initially absent.
            File.Move(temporaryPath, fullPath, overwrite: before != null);
            // An fsync failure occurs after publication and must be treated by the caller as
            // a transaction failure requiring recovery, not as an untouched target.
            LinuxFileMetadata.SyncDirectory(directory);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }
}
