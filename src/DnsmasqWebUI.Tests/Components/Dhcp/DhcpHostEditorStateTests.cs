using DnsmasqWebUI.Components.Dhcp;
using DnsmasqWebUI.Models.Dhcp;
using DnsmasqWebUI.Models.Dhcp.Ui;

namespace DnsmasqWebUI.Tests.Components.Dhcp;

public sealed class DhcpHostEditorStateTests
{
    [Fact]
    public void Reconcile_PreservesProjectionConflictAndLiveLeaseMetadata()
    {
        var lease = new LeaseEntry
        {
            Epoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Mac = "aa:bb:cc:dd:ee:01",
            Address = "192.168.1.50",
            Name = "printer"
        };
        var conflict = new DhcpHostConflictInfo(true, false, false, false);
        var projected = Row(
            0,
            "aa:bb:cc:dd:ee:01,192.168.1.10,printer",
            DhcpSourceKind.Managed,
            "/managed.conf",
            editable: true,
            conflict: conflict,
            linkedLease: lease);
        var state = new DhcpHostEditorState();

        state.Reconcile([projected]);
        var pageRow = Assert.Single(state.ToPageRows());

        Assert.Same(conflict, pageRow.Conflict);
        Assert.Same(lease, pageRow.LinkedLease);
        Assert.True(pageRow.Conflict!.DuplicateMac);
        Assert.Equal("192.168.1.50", pageRow.LinkedLease!.Address);
    }

    [Fact]
    public void Reconcile_KnownEarlierDuplicateRemovalKeepsExternalSourceProtected()
    {
        const string value = "aa:bb:cc:dd:ee:01,192.168.1.10,printer";
        var state = new DhcpHostEditorState();
        state.Reconcile(
        [
            Row(0, value, DhcpSourceKind.Managed, "/managed.conf", editable: true),
            Row(1, value, DhcpSourceKind.OtherIncluded, "/external.conf", editable: false)
        ]);

        var managed = state.Rows[0];
        var external = state.Rows[1];
        state.Remove(managed.RowKey);
        state.ExpectProjection(external.RowKey, 0, value);

        // The generic projection relabels the surviving duplicate as managed because it matches
        // the first unused baseline occurrence by value.
        state.Reconcile([Row(0, value, DhcpSourceKind.Managed, "/managed.conf", editable: true)]);

        var surviving = Assert.Single(state.Rows);
        Assert.Equal(external.EditorId, surviving.EditorId);
        Assert.Equal(DhcpSourceKind.OtherIncluded, surviving.SourceKind);
        Assert.Equal("/external.conf", surviving.SourcePath);
        Assert.False(surviving.IsEditable);

        state.Reconcile([Row(0, value, DhcpSourceKind.Managed, "/managed.conf", editable: true)]);

        var afterRepeatedRefresh = Assert.Single(state.Rows);
        Assert.Equal(external.EditorId, afterRepeatedRefresh.EditorId);
        Assert.Equal(DhcpSourceKind.OtherIncluded, afterRepeatedRefresh.SourceKind);
        Assert.False(afterRepeatedRefresh.IsEditable);
    }

    [Fact]
    public void Reconcile_UnknownSourceChangeDoesNotTransferOneRowsRawBuffer()
    {
        var state = new DhcpHostEditorState();
        state.Reconcile(
        [
            Row(0, "aa:bb:cc:dd:ee:01,192.168.1.10,printer", DhcpSourceKind.Managed, "/managed.conf", editable: true)
        ]);
        var original = Assert.Single(state.Rows);
        state.SetRawMac(original.RowKey, "aa:bb:cc:dd:ee:99");

        state.Reconcile(
        [
            Row(0, "aa:bb:cc:dd:ee:01,192.168.1.10,printer", DhcpSourceKind.OtherIncluded, "/external.conf", editable: false)
        ]);

        var replacement = Assert.Single(state.Rows);
        Assert.NotEqual(original.EditorId, replacement.EditorId);
        Assert.Equal("aa:bb:cc:dd:ee:01", replacement.RawMac);
        Assert.False(replacement.HasLocalInput);
        Assert.False(state.HasUnsavedInput);
    }

    [Fact]
    public void Reconcile_UnknownMixedProvenanceCountDropFailsClosed()
    {
        const string value = "aa:bb:cc:dd:ee:01,192.168.1.10,printer";
        var state = new DhcpHostEditorState();
        state.Reconcile(
        [
            Row(0, value, DhcpSourceKind.Managed, "/managed.conf", editable: true),
            Row(1, value, DhcpSourceKind.OtherIncluded, "/external.conf", editable: false)
        ]);
        var managed = state.Rows[0];
        state.SetRawMac(managed.RowKey, "aa:bb:cc:dd:ee:99");

        // No page-known removal: the projection cannot tell which same-value source survived.
        state.Reconcile([Row(0, value, DhcpSourceKind.Managed, "/managed.conf", editable: true)]);

        var survivor = Assert.Single(state.Rows);
        Assert.NotEqual(managed.EditorId, survivor.EditorId);
        Assert.False(survivor.IsEditable);
        Assert.False(survivor.HasLocalInput);
        Assert.Equal("aa:bb:cc:dd:ee:01", survivor.RawMac);
        Assert.False(state.HasUnsavedInput);

        state.Reconcile([Row(0, value, DhcpSourceKind.Managed, "/managed.conf", editable: true)]);

        var afterRepeatedRefresh = Assert.Single(state.Rows);
        Assert.Equal(survivor.EditorId, afterRepeatedRefresh.EditorId);
        Assert.False(afterRepeatedRefresh.IsEditable);
    }

    [Fact]
    public void Reconcile_KnownRemovalKeepsLaterRowIdentityAndRawLease()
    {
        var state = new DhcpHostEditorState();
        state.Reconcile(
        [
            Row(0, "aa:bb:cc:dd:ee:01,192.168.1.10,one", DhcpSourceKind.Managed, "/managed.conf", editable: true),
            Row(1, "aa:bb:cc:dd:ee:02,192.168.1.11,two", DhcpSourceKind.Managed, "/managed.conf", editable: true)
        ]);

        var later = state.Rows[1];
        state.SetRawLease(later.RowKey, "12h");
        state.Remove(state.Rows[0].RowKey);
        state.ExpectProjection(later.RowKey, 0, later.ValueString);

        state.Reconcile(
        [
            Row(0, "aa:bb:cc:dd:ee:02,192.168.1.11,two", DhcpSourceKind.Managed, "/managed.conf", editable: true)
        ]);

        var surviving = Assert.Single(state.Rows);
        Assert.Equal(later.EditorId, surviving.EditorId);
        Assert.Equal("12h", surviving.RawLease);
        Assert.True(surviving.HasLocalInput);
    }

    [Fact]
    public void Reconcile_UnchangedRefreshKeepsStableIdAndRawLease()
    {
        var state = new DhcpHostEditorState();
        state.Reconcile(
        [
            Row(0, "aa:bb:cc:dd:ee:01,192.168.1.10,printer", DhcpSourceKind.Managed, "/managed.conf", editable: true)
        ]);
        var original = Assert.Single(state.Rows);
        state.SetRawLease(original.RowKey, "1");

        state.Reconcile(
        [
            Row(0, "aa:bb:cc:dd:ee:01,192.168.1.10,printer", DhcpSourceKind.Managed, "/managed.conf", editable: true)
        ]);

        var refreshed = Assert.Single(state.Rows);
        Assert.Equal(original.EditorId, refreshed.EditorId);
        Assert.Equal(original.RowKey, refreshed.RowKey);
        Assert.Equal("1", refreshed.RawLease);
    }

    private static DhcpHostPageRow Row(
        int effectiveIndex,
        string value,
        DhcpSourceKind sourceKind,
        string sourcePath,
        bool editable,
        DhcpHostConflictInfo? conflict = null,
        LeaseEntry? linkedLease = null)
    {
        var parts = value.Split(',', StringSplitOptions.TrimEntries);
        var entry = new DhcpHostEntry
        {
            LineNumber = effectiveIndex + 1,
            MacAddresses = parts.Length > 0 ? new List<string> { parts[0] } : new List<string>(),
            Name = parts.Length > 2 ? parts[2] : null,
            Address = parts.Length > 1 ? parts[1] : null,
            Lease = parts.Length > 3 ? parts[3] : null,
            IsEditable = editable
        };
        return new DhcpHostPageRow(
            effectiveIndex,
            value,
            $"projection:{effectiveIndex}",
            $"projection-occurrence:{effectiveIndex}",
            sourceKind,
            sourcePath,
            false,
            editable,
            true,
            entry,
            conflict,
            linkedLease,
            MatchesManagedStatic: sourceKind == DhcpSourceKind.Managed && editable);
    }
}
