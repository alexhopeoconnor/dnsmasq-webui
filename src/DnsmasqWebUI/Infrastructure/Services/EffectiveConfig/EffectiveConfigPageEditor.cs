using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Metadata;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Validation.Abstractions;
using DnsmasqWebUI.Models.Dnsmasq;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;

namespace DnsmasqWebUI.Infrastructure.Services.EffectiveConfig;

/// <summary>
/// Page-facing orchestrator: resolves descriptors via the shared provider, overlays pending changes,
/// and writes through the shared edit session. Runs cross-option evaluation after mutations.
/// </summary>
public sealed class EffectiveConfigPageEditor : IEffectiveConfigPageEditor
{
    private readonly IEffectiveConfigEditSession _session;
    private readonly IEffectiveConfigDescriptorProvider _descriptorProvider;
    private readonly IEffectiveConfigCrossOptionValidationService _crossOptionValidation;

    public EffectiveConfigPageEditor(
        IEffectiveConfigEditSession session,
        IEffectiveConfigDescriptorProvider descriptorProvider,
        IEffectiveConfigCrossOptionValidationService crossOptionValidation)
    {
        _session = session;
        _descriptorProvider = descriptorProvider ?? throw new ArgumentNullException(nameof(descriptorProvider));
        _crossOptionValidation = crossOptionValidation ?? throw new ArgumentNullException(nameof(crossOptionValidation));
    }

    public void EnsureEditMode()
    {
        if (!_session.Ui.IsEditMode)
            _session.Ui.EnterEditMode();
    }

    public EffectiveConfigFieldRef Field(string sectionId, string optionName)
        => EffectiveConfigFieldRef.For(sectionId, optionName);

    public object? GetEffectiveValue(DnsmasqServiceStatus status, EffectiveConfigFieldRef field)
    {
        var descriptor = ResolveDescriptor(status, field);
        if (descriptor == null) return null;

        var pending = GetPendingOptionChange(field);
        var fromDescriptor = descriptor.IsMultiValue
            ? (object?)(descriptor.GetItems()?.Select(i => i.Value).ToList() ?? new List<string>())
            : descriptor.GetValue();
        return pending != null ? pending.NewValue : fromDescriptor;
    }

    public IReadOnlyList<string> GetEffectiveMultiValues(DnsmasqServiceStatus status, EffectiveConfigFieldRef field)
    {
        var descriptor = ResolveDescriptor(status, field);
        if (descriptor == null) return new List<string>();

        var pending = GetPendingOptionChange(field);
        if (pending?.NewValue is IReadOnlyList<string> list)
            return list;
        return descriptor.GetItems()?.Select(i => i.Value).ToList() ?? new List<string>();
    }

    public void SetSingleValue(DnsmasqServiceStatus status, EffectiveConfigFieldRef field, object? newValue)
        => SetSingleValues(status, [(field, newValue)]);

    public void SetSingleValues(DnsmasqServiceStatus status,
        IReadOnlyList<(EffectiveConfigFieldRef Field, object? Value)> changes)
    {
        // Resolve and capture before entering edit mode, which also raises session events.
        var commits = new List<EffectiveConfigEditCommittedArgs>(changes.Count);
        foreach (var (field, newValue) in changes)
        {
            var descriptor = ResolveDescriptor(status, field);
            if (descriptor == null)
                throw new InvalidOperationException($"The {field.OptionName} option is no longer available. Refresh the configuration and try again.");
            if (descriptor.IsMultiValue)
                throw new InvalidOperationException($"The {field.OptionName} option requires a list editor.");
            if (descriptor.IsCapabilityDisabled)
                throw new InvalidOperationException(descriptor.CapabilityDisabledReason ?? $"The {field.OptionName} option is unsupported by this dnsmasq build.");
            var source = descriptor.GetSource();
            if (!EffectiveConfigManagedOverridePolicy.CanEditFromUi(field.OptionName, false, source))
                throw new InvalidOperationException(source?.GetReadOnlyTooltip() ?? $"The {field.OptionName} option is read-only.");
            var error = descriptor.Validate(newValue);
            if (error is not null)
                throw new InvalidOperationException($"{field.OptionName}: {error}");

            var pending = GetPendingOptionChange(field);
            var baseValue = descriptor.GetValue();
            var oldValue = pending is null ? baseValue : pending.OldValue;
            commits.Add(new EffectiveConfigEditCommittedArgs(
                field.SectionId, field.OptionName, oldValue, newValue, source?.FilePath));
        }

        if (commits.Count == 0) return;
        using var update = _session.BeginUpdate();
        EnsureEditMode();
        foreach (var commit in commits)
            _session.Draft.TrackCommit(commit);
        _session.Ui.DeactivateField();
        RefreshCrossOptionIssues(status);
    }

    public void ReplaceMultiValues(DnsmasqServiceStatus status, EffectiveConfigFieldRef field, IReadOnlyList<string> newValues)
    {
        EnsureEditMode();
        var descriptor = ResolveDescriptor(status, field);
        if (descriptor == null) return;

        var pending = GetPendingOptionChange(field);
        var baseValues = descriptor.GetItems()?.Select(i => i.Value).ToList() ?? new List<string>();
        var oldValues = pending?.OldValue is IReadOnlyList<string> list ? list.ToList() : baseValues;
        var source = descriptor.GetSource() ?? descriptor.GetItems()?.FirstOrDefault()?.Source;
        _session.Draft.TrackCommit(new EffectiveConfigEditCommittedArgs(
            field.SectionId, field.OptionName, oldValues, newValues.ToList(), source?.FilePath));
        _session.Ui.DeactivateField();
        RefreshCrossOptionIssues(status);
    }

    public void AppendMultiValue(DnsmasqServiceStatus status, EffectiveConfigFieldRef field, string newValue)
    {
        var current = GetEffectiveMultiValues(status, field);
        var next = current.Append(newValue).ToList();
        ReplaceMultiValues(status, field, next);
    }

    public void RemoveMultiValue(DnsmasqServiceStatus status, EffectiveConfigFieldRef field, string valueToRemove)
    {
        var current = GetEffectiveMultiValues(status, field);
        var next = current.Where(v => !string.Equals(v, valueToRemove, StringComparison.Ordinal)).ToList();
        ReplaceMultiValues(status, field, next);
    }

    public void Revert(EffectiveConfigFieldRef field)
    {
        _session.Draft.RevertChange(field.SectionId, field.OptionName);
    }

    public void SetFieldIssues(EffectiveConfigFieldRef field, IReadOnlyList<FieldIssue> issues)
    {
        _session.Draft.SetFieldIssues(field.FieldKey, issues);
    }

    public void ClearFieldIssues(EffectiveConfigFieldRef field)
    {
        _session.Draft.ClearFieldIssues(field.FieldKey);
    }

    public void RefreshCrossOptionIssues(DnsmasqServiceStatus status)
    {
        var issues = _crossOptionValidation.Validate(
            status,
            _session.Draft.PendingChanges.OfType<PendingOptionChange>().ToList());
        _session.Draft.SetCrossOptionIssues(issues);
    }

    public void Activate(EffectiveConfigFieldRef field)
    {
        EnsureEditMode();
        _session.Ui.ActivateField(field.FieldKey);
    }

    private PendingOptionChange? GetPendingOptionChange(EffectiveConfigFieldRef field)
    {
        return _session.Draft.PendingChanges.OfType<PendingOptionChange>().FirstOrDefault(c =>
            string.Equals(c.SectionId, field.SectionId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.OptionName, field.OptionName, StringComparison.OrdinalIgnoreCase));
    }

    private EffectiveConfigFieldDescriptor? ResolveDescriptor(DnsmasqServiceStatus status, EffectiveConfigFieldRef field)
    {
        return _descriptorProvider.Resolve(status, field);
    }
}
