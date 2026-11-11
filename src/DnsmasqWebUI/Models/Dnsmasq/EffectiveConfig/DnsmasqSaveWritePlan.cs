namespace DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;

/// <summary>Kind of managed file written by the save flow.</summary>
public enum DnsmasqManagedTargetKind
{
    ManagedConfig,
    ManagedHosts
}

/// <summary>One file that may be written during save (config or managed hosts).</summary>
public sealed record DnsmasqManagedWriteTarget(
    DnsmasqManagedTargetKind Kind,
    string TargetPath);

/// <summary>
/// One snapshot retained before write. Missing targets are represented as a backup with
/// <see cref="TargetExisted"/> false so a manual restore can remove a file created by the save.
/// Existing targets have a private metadata manifest captured from the original target; restores
/// use that manifest rather than permissions on the content-backup file.
/// </summary>
public sealed record DnsmasqManagedBackup(
    DnsmasqManagedTargetKind Kind,
    string TargetPath,
    string BackupPath,
    bool TargetExisted = true,
    string? MetadataPath = null);

/// <summary>Plan built from pending changes: which option changes, hosts change, and which targets to back up and write.</summary>
public sealed record DnsmasqSaveWritePlan(
    IReadOnlyList<PendingOptionChange> OptionChanges,
    PendingManagedHostsChange? ManagedHostsChange,
    IReadOnlyList<DnsmasqManagedWriteTarget> Targets);
