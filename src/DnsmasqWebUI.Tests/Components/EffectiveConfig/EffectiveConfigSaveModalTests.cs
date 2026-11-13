using Bunit;
using DnsmasqWebUI.Components.EffectiveConfig;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;
using Microsoft.Extensions.DependencyInjection;

namespace DnsmasqWebUI.Tests.Components.EffectiveConfig;

public class EffectiveConfigSaveModalTests
{
    [Fact]
    public void ValidationTimeout_WithConfirmedCleanup_AllowsCorrectedRetry()
    {
        using var context = new BunitContext();
        var session = SessionWithPendingChange();
        var result = SaveFailure(
            EffectiveConfigSaveResult.ErrorCodes.ValidateFailed,
            rolledBack: true,
            validationTimedOut: true);

        var modal = Render(
            context,
            session,
            EffectiveConfigSaveFlow.SaveUiState.ValidateFailed,
            saveResult: result);

        Assert.Empty(modal.FindAll(".ec-save-modal-manual-recovery"));
        Assert.NotNull(modal.Find(".ec-save-modal-reload-failed"));
        var save = modal.FindAll("button").Single(button => button.TextContent.Trim() == "Save");
        Assert.False(save.HasAttribute("disabled"));
        Assert.Single(session.Draft.PendingChanges);
    }

    [Fact]
    public void WriteFailure_ManualRecoveryDistinguishesUnrestoredFilesAndKeepsDraft()
    {
        using var context = new BunitContext();
        var session = SessionWithPendingChange();
        var result = SaveFailure(
            EffectiveConfigSaveResult.ErrorCodes.WriteFailed,
            rolledBack: false,
            manualRecoveryRequired: true);

        var modal = Render(
            context,
            session,
            EffectiveConfigSaveFlow.SaveUiState.WriteFailed,
            saveResult: result);

        var warning = modal.Find(".ec-save-modal-body > .ec-save-modal-manual-recovery");
        Assert.Contains("Manual recovery required.", warning.TextContent);
        Assert.Contains("may not match the state from before this save", warning.TextContent);
        Assert.Contains("process state could not be confirmed", warning.TextContent);
        Assert.Single(session.Draft.PendingChanges);
    }

    [Fact]
    public void ReloadFailure_RestoredFilesButUnconfirmedDaemonState_DisablesRetrySave()
    {
        using var context = new BunitContext();
        var session = SessionWithPendingChange();
        var result = SaveFailure(
            EffectiveConfigSaveResult.ErrorCodes.ReloadFailed,
            rolledBack: true,
            previousDaemonStateRecovered: false,
            manualRecoveryRequired: true);

        var modal = Render(
            context,
            session,
            EffectiveConfigSaveFlow.SaveUiState.ReloadFailed,
            saveResult: result);

        var warning = modal.Find(".ec-save-modal-body > .ec-save-modal-manual-recovery");
        Assert.Contains("Manual recovery required.", warning.TextContent);
        Assert.Contains("managed files were restored", warning.TextContent);
        Assert.Contains("process state could not be confirmed", warning.TextContent);
        var save = modal.FindAll("button").Single(button => button.TextContent.Trim() == "Save");
        Assert.True(save.HasAttribute("disabled"));
        Assert.Single(session.Draft.PendingChanges);
    }

    [Fact]
    public void ValidationCleanupIncomplete_ShowsCauseAndBlockedRecoveryGuidance()
    {
        using var context = new BunitContext();
        var session = SessionWithPendingChange();
        var result = SaveFailure(
            EffectiveConfigSaveResult.ErrorCodes.ValidateFailed,
            rolledBack: true,
            validationTimedOut: true,
            validationCleanupCompleted: false);

        var modal = Render(
            context,
            session,
            EffectiveConfigSaveFlow.SaveUiState.ValidateFailed,
            saveResult: result);

        var warning = modal.Find(".ec-save-modal-body > .ec-save-modal-manual-recovery");
        Assert.Contains("Validation cleanup could not be confirmed.", warning.TextContent);
        Assert.Contains("managed files were restored", warning.TextContent);
        Assert.Contains("owned process group could not be confirmed terminated", warning.TextContent);
        Assert.Contains("further operations are blocked", warning.TextContent);
        Assert.Contains("process state is checked and the UI is restarted", warning.TextContent);
        Assert.DoesNotContain("safe", warning.TextContent, StringComparison.OrdinalIgnoreCase);
        var save = modal.FindAll("button").Single(button => button.TextContent.Trim() == "Save");
        Assert.True(save.HasAttribute("disabled"));
        Assert.Single(session.Draft.PendingChanges);
    }

    [Fact]
    public void RestoreFailure_UnconfirmedValidationCleanup_ShowsRestoreSpecificWarning()
    {
        using var context = new BunitContext();
        var session = SessionWithPendingChange();
        var restore = new EffectiveConfigRestoreResult(
            Restored: false,
            Restarted: false,
            RestartExitCode: -1,
            RestartStdErr: "validation cancelled",
            UserMessage: "The backup could not be validated.")
        {
            RolledBack = true,
            ValidationCancelled = true,
            ValidationCleanupCompleted = false
        };

        var modal = Render(
            context,
            session,
            EffectiveConfigSaveFlow.SaveUiState.RestoreFailed,
            restoreResult: restore);

        var warning = modal.Find(".ec-save-modal-body > .ec-save-modal-manual-recovery");
        Assert.Contains("Validation cleanup could not be confirmed.", warning.TextContent);
        Assert.Contains("restored to the state from immediately before this restore", warning.TextContent);
        Assert.Contains("owned process group could not be confirmed terminated", warning.TextContent);
        Assert.Contains("process state is checked and the UI is restarted", warning.TextContent);
        Assert.Single(session.Draft.PendingChanges);
    }

    [Fact]
    public void RestoreFailure_ManualRecoveryKeepsDraftAndDescribesUnrestoredFiles()
    {
        using var context = new BunitContext();
        var session = SessionWithPendingChange();
        var restore = new EffectiveConfigRestoreResult(
            Restored: false,
            Restarted: false,
            RestartExitCode: -1,
            RestartStdErr: "recovery failed",
            UserMessage: "Restore failed and recovery needs attention.")
        {
            RolledBack = false,
            ManualRecoveryRequired = true
        };

        var modal = Render(
            context,
            session,
            EffectiveConfigSaveFlow.SaveUiState.RestoreFailed,
            restoreResult: restore);

        var warning = modal.Find(".ec-save-modal-body > .ec-save-modal-manual-recovery");
        Assert.Contains("Manual recovery required.", warning.TextContent);
        Assert.Contains("may not match the state from immediately before this restore", warning.TextContent);
        Assert.Contains("Your draft has not been discarded.", warning.TextContent);
        Assert.Single(session.Draft.PendingChanges);
    }

    [Fact]
    public void RecoveredValidationFailure_DoesNotShowManualRecoveryWarning()
    {
        using var context = new BunitContext();
        var session = SessionWithPendingChange();
        var result = SaveFailure(
            EffectiveConfigSaveResult.ErrorCodes.ValidateFailed,
            rolledBack: true);

        var modal = Render(
            context,
            session,
            EffectiveConfigSaveFlow.SaveUiState.ValidateFailed,
            saveResult: result);

        Assert.Empty(modal.FindAll(".ec-save-modal-manual-recovery"));
        Assert.Single(session.Draft.PendingChanges);
    }

    private static EffectiveConfigEditSession SessionWithPendingChange()
    {
        var session = new EffectiveConfigEditSession(null!);
        session.Draft.TrackCommit(new("dns-records", "mx-target", null, "staged.example", null));
        return session;
    }

    private static IRenderedComponent<EffectiveConfigSaveModal> Render(
        BunitContext context,
        EffectiveConfigEditSession session,
        EffectiveConfigSaveFlow.SaveUiState state,
        EffectiveConfigSaveResult? saveResult = null,
        EffectiveConfigRestoreResult? restoreResult = null)
    {
        context.Services.AddLogging();
        return context.Render<EffectiveConfigSaveModal>(parameters => parameters
            .Add(p => p.PendingChanges, session.Draft.PendingChanges)
            .Add(p => p.Session, session)
            .Add(p => p.SaveState, state)
            .Add(p => p.SaveResult, saveResult)
            .Add(p => p.RestoreResult, restoreResult));
    }

    private static EffectiveConfigSaveResult SaveFailure(
        string errorCode,
        bool rolledBack,
        bool previousDaemonStateRecovered = false,
        bool manualRecoveryRequired = false,
        bool validationTimedOut = false,
        bool validationCancelled = false,
        bool validationCleanupCompleted = true) =>
        new(
            Array.Empty<DnsmasqManagedBackup>(),
            Saved: false,
            Validated: false,
            ValidationExitCode: validationTimedOut || validationCancelled ? -1 : 1,
            ValidationStdOut: null,
            ValidationStdErr: "validation output",
            Restarted: false,
            RestartExitCode: -1,
            RestartStdOut: null,
            RestartStdErr: null,
            ErrorCode: errorCode,
            UserMessage: "Save failed.")
        {
            RolledBack = rolledBack,
            PreviousDaemonStateRecovered = previousDaemonStateRecovered,
            ManualRecoveryRequired = manualRecoveryRequired,
            ValidationTimedOut = validationTimedOut,
            ValidationCancelled = validationCancelled,
            ValidationCleanupCompleted = validationCleanupCompleted
        };
}
