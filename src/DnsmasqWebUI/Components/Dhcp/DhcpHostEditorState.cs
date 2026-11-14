using DnsmasqWebUI.Models.Dhcp;
using DnsmasqWebUI.Models.Dhcp.Ui;

namespace DnsmasqWebUI.Components.Dhcp;

/// <summary>
/// Page-owned identity, raw input buffers, and provenance for the DHCP static-host editor.
/// Projection IDs and indices are deliberately treated as replaceable views over these rows.
/// </summary>
public sealed class DhcpHostEditorState
{
    private readonly List<DhcpHostEditorRow> _rows = new();

    public IReadOnlyList<DhcpHostEditorRow> Rows => _rows;

    public bool HasUnsavedInput => _rows.Any(row => row.HasLocalInput);

    public bool TryGet(string rowKey, out DhcpHostEditorRow row)
    {
        var found = _rows.FirstOrDefault(candidate =>
            string.Equals(candidate.RowKey, rowKey, StringComparison.Ordinal));
        if (found is null)
        {
            row = null!;
            return false;
        }

        row = found;
        return true;
    }

    public DhcpHostEditorRow AddDraft(string valueString, DhcpHostEntry entry, string? managedFilePath)
    {
        var row = DhcpHostEditorRow.CreateDraft(valueString, entry, managedFilePath);
        _rows.Add(row);
        return row;
    }

    public bool Remove(string rowKey) =>
        _rows.RemoveAll(row => string.Equals(row.RowKey, rowKey, StringComparison.Ordinal)) > 0;

    public bool SetRawMac(string rowKey, string? raw)
    {
        if (!TryGet(rowKey, out var row))
            return false;

        row.RawMac = raw ?? "";
        row.HasLocalInput = true;
        return true;
    }

    public bool SetRawLease(string rowKey, string? raw)
    {
        if (!TryGet(rowKey, out var row))
            return false;

        row.RawLease = raw ?? "";
        row.HasLocalInput = true;
        return true;
    }

    /// <summary>
    /// Announces the projection expected immediately after a page-known mutation. The expectation is
    /// consumed by the next reconcile, before a session notification can be treated as an external change.
    /// </summary>
    public void ExpectProjection(string rowKey, int effectiveIndex, string valueString)
    {
        if (!TryGet(rowKey, out var row))
            return;

        row.ExpectedEffectiveIndex = effectiveIndex;
        row.ExpectedValueString = valueString;
    }

    /// <summary>
    /// Reconciles projected rows into stable editor rows. Established source/editability wins over a
    /// projection relabel; unknown external changes never inherit an unrelated row's input buffer.
    /// </summary>
    public void ClearLocalInput()
    {
        foreach (var row in _rows)
            row.HasLocalInput = false;
    }

    public void Reconcile(IReadOnlyList<DhcpHostPageRow> projectedRows)
    {
        var projectedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var projected in projectedRows)
            projectedCounts[projected.ValueString] = projectedCounts.TryGetValue(projected.ValueString, out var count) ? count + 1 : 1;

        var unmatched = _rows.ToList();
        var next = new List<DhcpHostEditorRow>(projectedRows.Count);
        foreach (var projected in projectedRows)
        {
            if (IsAmbiguousMixedProvenanceDrop(unmatched, projected, projectedCounts))
            {
                // The projection cannot tell us which source supplied the surviving duplicate.
                // Fail closed: do not inherit either row's identity or buffer, and do not grant editability.
                next.Add(DhcpHostEditorRow.CreateProtectedFromProjection(projected));
                continue;
            }

            var match = FindMatch(unmatched, projected);
            if (match is null)
            {
                next.Add(DhcpHostEditorRow.CreateFromProjection(projected));
                continue;
            }

            unmatched.Remove(match);
            match.ApplyProjection(projected);
            next.Add(match);
        }

        // A newly added draft can briefly exist before its append reaches the shared draft.
        next.AddRange(unmatched.Where(row => row.EffectiveIndex < 0 && row.IsDraftOnly));
        _rows.Clear();
        _rows.AddRange(next);
    }

    public IReadOnlyList<DhcpHostPageRow> ToPageRows() => _rows.Select(row => row.ToPageRow()).ToList();

    private static bool IsAmbiguousMixedProvenanceDrop(
        List<DhcpHostEditorRow> candidates,
        DhcpHostPageRow projected,
        IReadOnlyDictionary<string, int> projectedCounts)
    {
        var sameValue = candidates
            .Where(row => string.Equals(row.ValueString, projected.ValueString, StringComparison.Ordinal))
            .ToList();
        if (sameValue.Count < 2)
            return false;

        var hasManaged = sameValue.Any(row => row.SourceKind == DhcpSourceKind.Managed);
        var hasExternal = sameValue.Any(row => row.SourceKind != DhcpSourceKind.Managed);
        if (!hasManaged || !hasExternal)
            return false;

        var known = sameValue.Any(row =>
            row.ExpectedEffectiveIndex == projected.EffectiveIndex &&
            string.Equals(row.ExpectedValueString, projected.ValueString, StringComparison.Ordinal));
        if (known)
            return false;

        return projectedCounts.TryGetValue(projected.ValueString, out var projectedCount)
            && projectedCount < sameValue.Count;
    }

    private static DhcpHostEditorRow? FindMatch(List<DhcpHostEditorRow> candidates, DhcpHostPageRow projected)
    {
        if (projected.IsDraftOnly)
        {
            var pendingDraft = candidates.FirstOrDefault(row =>
                row.IsDraftOnly &&
                row.EffectiveIndex < 0 &&
                string.Equals(row.ValueString, projected.ValueString, StringComparison.Ordinal));
            if (pendingDraft is not null)
                return pendingDraft;
        }

        // Known mutation first: this is the page's expected mapping, including the projection's
        // value-based relabel after a duplicate is removed.
        var match = candidates.FirstOrDefault(row =>
            row.ExpectedEffectiveIndex == projected.EffectiveIndex &&
            string.Equals(row.ExpectedValueString, projected.ValueString, StringComparison.Ordinal));
        if (match is not null)
            return match;

        // Unchanged refresh: use the last matched projection identity, which can differ from the
        // authoritative provenance retained for display/editability. This keeps a protected external
        // row stable across repeated reconciles even when the value-based projection keeps relabeling it.
        match = candidates.FirstOrDefault(row =>
            row.EffectiveIndex == projected.EffectiveIndex &&
            row.ProjectionSourceKind == projected.SourceKind &&
            SamePath(row.ProjectionSourcePath, projected.SourcePath) &&
            string.Equals(row.ValueString, projected.ValueString, StringComparison.Ordinal));
        if (match is not null)
            return match;

        // A sibling add/remove moved the row within the same projected source.
        var sameProjectedSource = candidates.Where(row =>
            row.ProjectionSourceKind == projected.SourceKind &&
            SamePath(row.ProjectionSourcePath, projected.SourcePath) &&
            string.Equals(row.ValueString, projected.ValueString, StringComparison.Ordinal)).ToList();
        if (sameProjectedSource.Count == 1)
            return sameProjectedSource[0];

        // The projection returned to the authoritative source recorded for this row.
        match = candidates.FirstOrDefault(row =>
            row.EffectiveIndex == projected.EffectiveIndex &&
            row.SourceKind == projected.SourceKind &&
            SamePath(row.SourcePath, projected.SourcePath) &&
            string.Equals(row.ValueString, projected.ValueString, StringComparison.Ordinal));
        if (match is not null)
            return match;

        return null;
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}

/// <summary>One stable page-owned dhcp-host editor row.</summary>
public sealed class DhcpHostEditorRow
{
    private DhcpHostEditorRow(
        Guid editorId,
        string valueString,
        DhcpHostEntry entry,
        int effectiveIndex,
        DhcpSourceKind sourceKind,
        string sourcePath,
        bool isDraftOnly,
        bool isEditable,
        DhcpHostConflictInfo? conflict,
        LeaseEntry? linkedLease,
        string rawMac,
        string rawLease)
    {
        EditorId = editorId;
        RowKey = "dhcp-host-row-" + editorId.ToString("N");
        OccurrenceId = "page:" + editorId.ToString("N");
        ValueString = valueString;
        Entry = entry;
        EffectiveIndex = effectiveIndex;
        SourceKind = sourceKind;
        SourcePath = sourcePath;
        ProjectionSourceKind = sourceKind;
        ProjectionSourcePath = sourcePath;
        IsDraftOnly = isDraftOnly;
        IsEditable = isEditable;
        IsActive = !entry.IsDeleted && !entry.IsComment;
        Conflict = conflict;
        LinkedLease = linkedLease;
        RawMac = rawMac;
        RawLease = rawLease;
    }

    public Guid EditorId { get; }

    public string RowKey { get; }

    public string OccurrenceId { get; }

    public int EffectiveIndex { get; internal set; }

    public string ValueString { get; internal set; }

    public DhcpSourceKind SourceKind { get; internal set; }

    public string SourcePath { get; internal set; }

    /// <summary>Last projection source matched to this stable row; view metadata, not authority.</summary>
    public DhcpSourceKind ProjectionSourceKind { get; internal set; }

    /// <summary>Last projection path matched to this stable row; view metadata, not authority.</summary>
    public string ProjectionSourcePath { get; internal set; }

    public bool IsDraftOnly { get; internal set; }

    public bool IsEditable { get; internal set; }

    public bool IsActive { get; internal set; }

    public DhcpHostEntry Entry { get; internal set; }

    public DhcpHostConflictInfo? Conflict { get; internal set; }

    public LeaseEntry? LinkedLease { get; internal set; }

    public string RawMac { get; internal set; }

    public string RawLease { get; internal set; }

    public bool HasLocalInput { get; internal set; }

    internal int? ExpectedEffectiveIndex { get; set; }

    internal string? ExpectedValueString { get; set; }

    public string CanonicalMac => string.Join(", ", Entry.MacAddresses);

    public string CanonicalLease => Entry.Lease ?? "";

    internal static DhcpHostEditorRow CreateFromProjection(DhcpHostPageRow projected) =>
        new(
            Guid.NewGuid(),
            projected.ValueString,
            projected.Entry,
            projected.EffectiveIndex,
            projected.SourceKind,
            projected.SourcePath,
            projected.IsDraftOnly,
            projected.IsEditable,
            projected.Conflict,
            projected.LinkedLease,
            string.Join(", ", projected.Entry.MacAddresses),
            projected.Entry.Lease ?? "");

    internal static DhcpHostEditorRow CreateProtectedFromProjection(DhcpHostPageRow projected)
    {
        var row = CreateFromProjection(projected);
        row.IsEditable = false;
        row.HasLocalInput = false;
        return row;
    }

    internal static DhcpHostEditorRow CreateDraft(string valueString, DhcpHostEntry entry, string? managedFilePath) =>
        new(
            Guid.NewGuid(),
            valueString,
            entry,
            -1,
            DhcpSourceKind.Managed,
            managedFilePath ?? "",
            true,
            true,
            null,
            null,
            string.Join(", ", entry.MacAddresses),
            entry.Lease ?? "");

    internal void ApplyProjection(DhcpHostPageRow projected)
    {
        EffectiveIndex = projected.EffectiveIndex;
        ValueString = projected.ValueString;
        ProjectionSourceKind = projected.SourceKind;
        ProjectionSourcePath = projected.SourcePath;
        IsDraftOnly = projected.IsDraftOnly;
        IsEditable = IsEditable && projected.IsEditable;
        Conflict = projected.Conflict;
        LinkedLease = projected.LinkedLease;
        ExpectedEffectiveIndex = null;
        ExpectedValueString = null;
        if (string.IsNullOrWhiteSpace(SourcePath) && !string.IsNullOrWhiteSpace(projected.SourcePath))
            SourcePath = projected.SourcePath;

        if (!HasLocalInput)
        {
            Entry = projected.Entry;
            IsActive = projected.IsActive;
            RawMac = CanonicalMac;
            RawLease = CanonicalLease;
        }
        else
        {
            IsActive = !Entry.IsDeleted && !Entry.IsComment;
        }
    }

    public DhcpHostPageRow ToPageRow() =>
        new(
            EffectiveIndex,
            ValueString,
            RowKey,
            OccurrenceId,
            SourceKind,
            SourcePath,
            IsDraftOnly,
            IsEditable,
            IsActive,
            Entry,
            Conflict,
            LinkedLease,
            MatchesManagedStatic: SourceKind == DhcpSourceKind.Managed && IsEditable);
}
