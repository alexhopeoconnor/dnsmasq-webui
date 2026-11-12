using Microsoft.Extensions.Logging;

namespace DnsmasqWebUI.Infrastructure.Services.Common.Files;

/// <summary>Shared bounded file recovery for save, startup attachment, and manual restore.</summary>
internal static class FileRecovery
{
    public static async Task<(bool Success, string? Error)> RestoreAllAsync(
        IEnumerable<FileSnapshot> snapshots, TimeSpan timeout, ILogger logger)
    {
        // Recovery must remain possible after the initiating request has been cancelled.
        using var recovery = new CancellationTokenSource(timeout);
        var errors = new List<string>();
        foreach (var snapshot in snapshots)
        {
            try
            {
                await AtomicFileWriter.RestoreSnapshotAsync(snapshot, recovery.Token);
                logger.LogInformation("Restored {Path} to its pre-operation snapshot", snapshot.Path);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not restore {Path} to its pre-operation snapshot", snapshot.Path);
                errors.Add($"{snapshot.Path}: {ex.Message}");
            }
        }
        return errors.Count == 0 ? (true, null) : (false, string.Join("; ", errors));
    }
}
