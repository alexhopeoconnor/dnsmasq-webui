using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;
using DnsmasqWebUI.Models.Hosts;

namespace DnsmasqWebUI.Tests.Services.EffectiveConfig;

public class EffectiveConfigDraftBaselineTests
{
    [Fact]
    public void HostsEditingAfterRefresh_PreservesOriginalBaselineAndDetectsExternalEdit()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hosts-draft-{Guid.NewGuid():N}");
        try
        {
            var draft = new EffectiveConfigDraft(null!);
            draft.SetManagedHostsDraft([Host("original")], [Host("my-first-edit")], path);
            File.WriteAllText(path, "192.0.2.1 external-edit\n");

            // The page has refreshed its disk snapshot, then the user edits another row.
            draft.SetManagedHostsDraft([Host("external-edit")], [Host("my-second-edit")], path);

            var pending = Assert.IsType<PendingManagedHostsChange>(Assert.Single(draft.PendingChanges));
            Assert.Equal("original", Assert.Single(pending.OldEntries).Names.Single());
            Assert.Equal("my-second-edit", Assert.Single(pending.NewEntries).Names.Single());
            Assert.False(EffectiveConfigSaveConflictDetector.CheckManagedHosts(pending).IsCurrent);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void HostsDraft_SnapshotsMutableEntriesAndRetainsDraftWhenDestinationChanges()
    {
        var draft = new EffectiveConfigDraft(null!);
        var original = Host("original");
        var edited = Host("mine");
        draft.SetManagedHostsDraft([original], [edited], "/managed.hosts");
        original.Names[0] = "mutated-original";
        edited.Names[0] = "mutated-draft";

        Assert.Throws<InvalidOperationException>(() =>
            draft.SetManagedHostsDraft([Host("another")], [Host("new")], "/different.hosts"));

        Assert.Equal("original", draft.ManagedHostsDraft!.OldEntries[0].Names[0]);
        Assert.Equal("mine", draft.ManagedHostsDraft.NewEntries[0].Names[0]);
        Assert.Equal("/managed.hosts", draft.ManagedHostsDraft.ManagedHostsFilePath);
    }

    [Fact]
    public void ScalarEditingAfterRefresh_RetainsAbsentOriginalValue()
    {
        var draft = new EffectiveConfigDraft(null!);
        draft.TrackCommit(new("dns-records", "mx-target", null, "mine", "/original.conf"));
        draft.TrackCommit(new("dns-records", "mx-target", "external", "mine-again", "/external.conf"));

        var pending = Assert.IsType<PendingOptionChange>(Assert.Single(draft.PendingChanges));
        Assert.Null(pending.OldValue);
        Assert.Equal("mine-again", pending.NewValue);
        Assert.Equal("/original.conf", pending.CurrentSourceFilePath);

        draft.TrackCommit(new("dns-records", "mx-target", "external", null, "/external.conf"));
        Assert.Empty(draft.PendingChanges);
    }

    [Fact]
    public void MultiValueDraft_DoesNotShareMutableInputLists()
    {
        var draft = new EffectiveConfigDraft(null!);
        var original = new List<string> { "original" };
        var edited = new List<string> { "mine" };
        draft.TrackCommit(new("resolver", "server", original, edited, null));
        original[0] = "changed";
        edited[0] = "changed";

        var pending = Assert.IsType<PendingOptionChange>(Assert.Single(draft.PendingChanges));
        Assert.Equal(["original"], Assert.IsAssignableFrom<IReadOnlyList<string>>(pending.OldValue));
        Assert.Equal(["mine"], Assert.IsAssignableFrom<IReadOnlyList<string>>(pending.NewValue));
    }

    private static HostEntry Host(string name) => new()
    {
        Id = $"192.0.2.1|{name}", LineNumber = 1, Address = "192.0.2.1", Names = [name]
    };
}
