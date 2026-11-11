using System.Linq;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Abstractions;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;
using DnsmasqWebUI.Models.Hosts;
using Microsoft.Extensions.Logging.Abstractions;

namespace DnsmasqWebUI.Tests.Services.EffectiveConfig;

public class EffectiveConfigEditSessionChangedEventTests
{
    [Fact]
    public void NestedUpdates_NotifyOnceWithTheCompleteDraft()
    {
        var session = new EffectiveConfigEditSession(new StubSaveService());
        var observedCounts = new List<int>();
        session.Changed += () => observedCounts.Add(session.Draft.PendingChanges.Count);

        using (session.BeginUpdate())
        {
            session.Ui.EnterEditMode();
            session.Draft.TrackCommit(new("dns-records", "mx-target", null, "mail.example", null));
            using (session.BeginUpdate())
                session.Draft.TrackCommit(new("dns-records", "localmx", false, true, null));
            Assert.Empty(observedCounts);
        }

        Assert.Equal([2], observedCounts);
        session.Ui.DeactivateField();
        Assert.Equal([2, 2], observedCounts);
    }

    [Fact]
    public void UpdateScope_IsIdempotentAndDoesNotNotifyWithoutChanges()
    {
        var session = new EffectiveConfigEditSession(new StubSaveService());
        var notifications = 0;
        session.Changed += () => notifications++;
        var scope = session.BeginUpdate();
        scope.Dispose();
        scope.Dispose();
        Assert.Equal(0, notifications);
        session.Ui.EnterEditMode();
        Assert.Equal(1, notifications);
    }

    [Fact]
    public void TrackCommit_RaisesChanged()
    {
        var saveService = new StubSaveService();
        var session = new EffectiveConfigEditSession(saveService);
        session.Ui.EnterEditMode();
        var raised = false;
        session.Changed += () => raised = true;
        session.Draft.TrackCommit(new EffectiveConfigEditCommittedArgs("resolver", "port", null, 5353, null));
        Assert.True(raised);
    }

    [Fact]
    public void EnterEditMode_RaisesChanged()
    {
        var saveService = new StubSaveService();
        var session = new EffectiveConfigEditSession(saveService);
        var raised = false;
        session.Changed += () => raised = true;
        session.Ui.EnterEditMode();
        Assert.True(raised);
    }

    [Fact]
    public void RevertChange_RaisesChanged()
    {
        var saveService = new StubSaveService();
        var session = new EffectiveConfigEditSession(saveService);
        session.Ui.EnterEditMode();
        session.Draft.TrackCommit(new EffectiveConfigEditCommittedArgs("resolver", "port", null, 5353, null));
        var raised = false;
        session.Changed += () => raised = true;
        session.Draft.RevertChange("resolver", "port");
        Assert.True(raised);
    }

    [Fact]
    public void Ui_EnterEditMode_DoesNotClearDraft()
    {
        var saveService = new StubSaveService();
        var session = new EffectiveConfigEditSession(saveService);
        var oldEntries = new List<HostEntry> { new() { Address = "1.2.3.4", Names = new List<string> { "a" } } };
        var newEntries = new List<HostEntry> { new() { Address = "1.2.3.4", Names = new List<string> { "b" } } };
        session.Draft.SetManagedHostsDraft(oldEntries, newEntries, "/tmp/managed.hosts");
        Assert.Single(session.Draft.PendingChanges);
        session.Ui.EnterEditMode();
        Assert.Single(session.Draft.PendingChanges.OfType<PendingManagedHostsChange>());
    }

    [Fact]
    public void SetManagedHostsDraft_StoresChange_AndRevertManagedHostsDraft_RemovesIt()
    {
        var saveService = new StubSaveService();
        var session = new EffectiveConfigEditSession(saveService);
        session.Ui.EnterEditMode();
        var oldEntries = new List<HostEntry> { new() { Address = "1.2.3.4", Names = new List<string> { "a" } } };
        var newEntries = new List<HostEntry> { new() { Address = "1.2.3.4", Names = new List<string> { "a", "b" } } };
        session.Draft.SetManagedHostsDraft(oldEntries, newEntries, "/etc/hosts");
        Assert.Single(session.Draft.PendingChanges.OfType<PendingManagedHostsChange>());
        session.Draft.RevertManagedHostsDraft();
        Assert.Empty(session.Draft.PendingChanges.OfType<PendingManagedHostsChange>());
    }

    private sealed class StubSaveService : IEffectiveConfigSaveService
    {
        public Task<EffectiveConfigSaveResult> SaveAsync(IReadOnlyList<PendingDnsmasqChange> changes, CancellationToken ct = default) =>
            Task.FromResult(EffectiveConfigSaveResult.NoChanges());
        public Task<EffectiveConfigRestoreResult> RestoreAsync(IReadOnlyList<DnsmasqManagedBackup> backups, CancellationToken ct = default) =>
            Task.FromResult(new EffectiveConfigRestoreResult(false, false, -1, null, "Stub"));
    }
}
