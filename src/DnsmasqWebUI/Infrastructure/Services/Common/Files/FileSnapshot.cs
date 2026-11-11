namespace DnsmasqWebUI.Infrastructure.Services.Common.Files;

/// <summary>
/// The content, existence, and access metadata of a regular file before a transaction.
/// Metadata belongs to the original target, not to any backup used to store its content.
/// </summary>
public sealed record FileSnapshot(
    string Path,
    bool Existed,
    byte[]? Content,
    LinuxFileMetadata? Metadata);
