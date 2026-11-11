using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.UI.UnsavedWork;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;

namespace DnsmasqWebUI.Tests.Services.UI.UnsavedWork;

public sealed class UnsavedWorkRegistryTests
{
    [Fact]
    public void SharedDraft_IsUnsavedButNotLocalEditorInput()
    {
        var session = new EffectiveConfigEditSession(new StubSaveService());
        using var registry = new UnsavedWorkRegistry(session);

        session.Draft.TrackCommit(new EffectiveConfigEditCommittedArgs("dhcp", "dhcp-range", null, "10.0.0.1,10.0.0.2", null));

        Assert.True(registry.HasSharedStagedChanges);
        Assert.False(registry.HasLocalEditorInput);
        Assert.True(registry.HasAnyUnsavedWork);
    }

    [Fact]
    public void LocalRegistration_IsRemovedWhenTheOwningEditorDisposes()
    {
        var session = new EffectiveConfigEditSession(new StubSaveService());
        using var registry = new UnsavedWorkRegistry(session);
        var first = registry.RegisterLocalEditor();
        var second = registry.RegisterLocalEditor();

        first.SetDirty(true);
        Assert.True(registry.HasLocalEditorInput);
        first.Dispose();
        Assert.False(registry.HasLocalEditorInput);

        second.SetDirty(true);
        Assert.True(registry.HasLocalEditorInput);
        second.Dispose();
        Assert.False(registry.HasLocalEditorInput);
    }

    [Fact]
    public void ChangeEvents_TrackBothSharedAndLocalWork()
    {
        var session = new EffectiveConfigEditSession(new StubSaveService());
        using var registry = new UnsavedWorkRegistry(session);
        var notifications = 0;
        registry.Changed += () => notifications++;
        using var local = registry.RegisterLocalEditor();

        local.SetDirty(true);
        session.Draft.TrackCommit(new EffectiveConfigEditCommittedArgs("dhcp", "dhcp-option", null, "option:router,10.0.0.1", null));

        Assert.True(notifications >= 2);
    }

    private sealed class StubSaveService : IEffectiveConfigSaveService
    {
        public Task<EffectiveConfigSaveResult> SaveAsync(IReadOnlyList<PendingDnsmasqChange> changes, CancellationToken ct = default) =>
            Task.FromResult(EffectiveConfigSaveResult.NoChanges());

        public Task<EffectiveConfigRestoreResult> RestoreAsync(IReadOnlyList<DnsmasqManagedBackup> backups, CancellationToken ct = default) =>
            Task.FromResult(new EffectiveConfigRestoreResult(false, false, -1, null, "stub"));
    }
}
