namespace DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;

/// <summary>Result of restoring the managed config from a backup file, then running the restart command.</summary>
/// <param name="Restored">True when the backup was copied over the managed file.</param>
/// <param name="Restarted">True when the restart command succeeded after restoring managed <c>.conf</c> content.</param>
/// <param name="RestartExitCode">Restart command exit code; -1 when not run or failed to start.</param>
/// <param name="RestartStdErr">Standard error from the restart command.</param>
/// <param name="UserMessage">Short message for the user.</param>
public record EffectiveConfigRestoreResult(
    bool Restored,
    bool Restarted,
    int RestartExitCode,
    string? RestartStdErr,
    string? UserMessage)
{
    /// <summary>
    /// True when a hosts-only restore was applied by the lightweight reload command. This is
    /// separate from <see cref="Restarted"/> so a reload is not reported as a restart.
    /// </summary>
    public bool Reloaded { get; init; }

    /// <summary>True when the validation command reported a timeout.</summary>
    public bool ValidationTimedOut { get; init; }

    /// <summary>True when the validation command was cancelled by its caller.</summary>
    public bool ValidationCancelled { get; init; }

    /// <summary>
    /// True when the validation process's owned process group was confirmed terminated.
    /// Defaults to true when validation was skipped.
    /// </summary>
    public bool ValidationCleanupCompleted { get; init; } = true;

    /// <summary>True when a failed restore was reverted to the state that existed just before it started.</summary>
    public bool RolledBack { get; init; }

    /// <summary>True when recovery also successfully re-established the known-good daemon state.</summary>
    public bool PreviousDaemonStateRecovered { get; init; }

    /// <summary>True when automatic recovery could not restore and apply a known-good state.</summary>
    public bool ManualRecoveryRequired { get; init; }

    /// <summary>True when either the required restart or the hosts-only reload completed.</summary>
    public bool Applied => Restarted || Reloaded;
}
