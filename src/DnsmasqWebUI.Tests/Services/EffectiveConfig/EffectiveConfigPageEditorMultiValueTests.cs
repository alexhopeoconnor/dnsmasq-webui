using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Metadata;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Validation.Abstractions;
using DnsmasqWebUI.Models.Dnsmasq;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;

namespace DnsmasqWebUI.Tests.Services.EffectiveConfig;

public class EffectiveConfigPageEditorMultiValueTests
{
    [Theory]
    [InlineData("validation")]
    [InlineData("capability")]
    [InlineData("read-only")]
    [InlineData("missing")]
    public void SetSingleValues_ValidatesTheWholeBatchBeforeChangingTheSession(string failure)
    {
        var target = new EffectiveConfigFieldDescriptor(
            "dns-records", "mx-target", false, null, _ => null, null, null);
        var localMx = new EffectiveConfigFieldDescriptor(
            "dns-records", "localmx", false, null, _ => false,
            _ => failure == "read-only" ? new ConfigValueSource("/external.conf", "external.conf", false) : null,
            null, _ => failure == "validation" ? "invalid test value" : null,
            IsCapabilityDisabled: failure == "capability");
        var session = new EffectiveConfigEditSession(new StubSaveService());
        var descriptors = failure == "missing" ? new[] { target } : new[] { target, localMx };
        var editor = new EffectiveConfigPageEditor(session, new StubDescriptorProvider(descriptors), new NoopCrossOptionValidationService());
        var notifications = 0;
        session.Changed += () => notifications++;

        Assert.Throws<InvalidOperationException>(() => editor.SetSingleValues(null!,
        [
            (editor.Field("dns-records", "mx-target"), "mail.example"),
            (editor.Field("dns-records", "localmx"), true)
        ]));

        Assert.Empty(session.Draft.PendingChanges);
        Assert.False(session.Ui.IsEditMode);
        Assert.Equal(0, notifications);
    }

    [Fact]
    public void SetSingleValues_AllowsSafeManagedScalarOverride()
    {
        var source = new ConfigValueSource("/external.conf", "external.conf", false);
        var descriptor = new EffectiveConfigFieldDescriptor(
            "dns-records", "mx-target", false, null, _ => "old.example", _ => source, null);
        var session = new EffectiveConfigEditSession(new StubSaveService());
        var editor = new EffectiveConfigPageEditor(session, new StubDescriptorProvider(descriptor), new NoopCrossOptionValidationService());

        editor.SetSingleValue(null!, editor.Field("dns-records", "mx-target"), "mail.example");

        var change = Assert.IsType<PendingOptionChange>(Assert.Single(session.Draft.PendingChanges));
        Assert.Equal("mail.example", change.NewValue);
        Assert.Equal("old.example", change.OldValue);
    }

    [Fact]
    public void ReplaceMultiValues_PreservesDuplicateValuesInPendingDraft()
    {
        var descriptor = new EffectiveConfigFieldDescriptor(
            EffectiveConfigSections.SectionResolver,
            DnsmasqConfKeys.Address,
            IsMultiValue: true,
            Status: null,
            ResolveValue: null,
            ResolveSource: null,
            ResolveItems: _ => [new ValueWithSource("/example/1.2.3.4", null)]);
        var session = new EffectiveConfigEditSession(new StubSaveService());
        var editor = new EffectiveConfigPageEditor(
            session,
            new StubDescriptorProvider(descriptor),
            new NoopCrossOptionValidationService());
        var field = editor.Field(EffectiveConfigSections.SectionResolver, DnsmasqConfKeys.Address);

        editor.ReplaceMultiValues(null!, field, ["/example/1.2.3.4", "/example/1.2.3.4"]);

        var change = Assert.IsType<PendingOptionChange>(Assert.Single(session.Draft.PendingChanges));
        Assert.Equal(
            ["/example/1.2.3.4", "/example/1.2.3.4"],
            Assert.IsAssignableFrom<IReadOnlyList<string>>(change.NewValue));
    }

    private sealed class StubDescriptorProvider(params EffectiveConfigFieldDescriptor[] descriptors) : IEffectiveConfigDescriptorProvider
    {
        public IReadOnlyList<EffectiveConfigFieldDescriptor> GetAll(DnsmasqServiceStatus status) => descriptors;

        public IReadOnlyDictionary<string, IReadOnlyList<EffectiveConfigFieldDescriptor>> GetBySection(
            DnsmasqServiceStatus status,
            IReadOnlyList<EffectiveConfigSectionView> views) =>
            descriptors.GroupBy(descriptor => descriptor.SectionId)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<EffectiveConfigFieldDescriptor>)group.ToList());

        public EffectiveConfigFieldDescriptor? Resolve(DnsmasqServiceStatus status, EffectiveConfigFieldRef field) =>
            descriptors.FirstOrDefault(descriptor =>
                string.Equals(field.SectionId, descriptor.SectionId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(field.OptionName, descriptor.OptionName, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class NoopCrossOptionValidationService : IEffectiveConfigCrossOptionValidationService
    {
        public IReadOnlyList<FieldIssue> Validate(
            DnsmasqServiceStatus? status,
            IReadOnlyList<PendingOptionChange> pending) =>
            Array.Empty<FieldIssue>();
    }

    private sealed class StubSaveService : IEffectiveConfigSaveService
    {
        public Task<EffectiveConfigSaveResult> SaveAsync(
            IReadOnlyList<PendingDnsmasqChange> changes,
            CancellationToken ct = default) =>
            Task.FromResult(EffectiveConfigSaveResult.NoChanges());

        public Task<EffectiveConfigRestoreResult> RestoreAsync(
            IReadOnlyList<DnsmasqManagedBackup> backups,
            CancellationToken ct = default) =>
            Task.FromResult(new EffectiveConfigRestoreResult(false, false, -1, null, "Stub"));
    }
}
