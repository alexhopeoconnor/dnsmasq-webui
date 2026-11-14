using AngleSharp.Dom;
using Bunit;
using DnsmasqWebUI.Components.Dhcp;
using DnsmasqWebUI.Infrastructure.Client.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Abstractions;
using DnsmasqWebUI.Models.Dhcp;
using DnsmasqWebUI.Models.Dnsmasq;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using DhcpPage = DnsmasqWebUI.Components.Pages.Dhcp;

namespace DnsmasqWebUI.Tests.Components.Pages;

public sealed class DhcpEditorInteractionTests
{
    [Fact]
    public async Task RangeDuplicateRemovalKeepsTheExternalOccurrenceProtected()
    {
        await using var context = CreateContext();
        const string value = "192.0.2.10,192.0.2.20,12h";
        var status = StatusWithDuplicates(value);
        var editor = context.Render<DhcpRangeEditor>(parameters => parameters.Add(p => p.Status, status));
        Assert.Equal(2, editor.FindAll("li").Count);
        Assert.Single(editor.FindAll("button"), button => button.TextContent.Trim() == "Remove");
        Assert.Single(editor.FindAll("button"), button => button.TextContent.Trim() == "Edit");

        Button(editor, "Remove").Click();

        Assert.Equal([value], PendingValues(context));
        Assert.Single(editor.FindAll("li"));
        Assert.Empty(editor.FindAll("li button"));
        Assert.Contains("read-only", editor.Find("li").TextContent);
        Button(editor, "Add range").Click();
        Assert.Equal(2, PendingValues(context).Count);
        Assert.Single(editor.FindAll("button"), button => button.TextContent.Trim() == "Edit");
    }

    [Fact]
    public async Task OptionDuplicateRemovalKeepsTheExternalOccurrenceProtected()
    {
        await using var context = CreateContext();
        var status = StatusWithDuplicates("option:router,192.0.2.1");
        var editor = context.Render<DhcpOptionsEditor>(parameters => parameters.Add(p => p.Status, status));
        Assert.Equal(2, editor.FindAll("li").Count);
        Assert.Single(editor.FindAll("li button"));

        Button(editor, "Remove").Click();

        Assert.Equal(["option:router,192.0.2.1"], PendingValues(context));
        Assert.Single(editor.FindAll("li"));
        Assert.Empty(editor.FindAll("li button"));
        Assert.Contains("read-only", editor.Find("li").TextContent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApplyingOneOptionFormPreservesTheOtherFormsUnsavedWarning(bool applyPreset)
    {
        await using var context = CreateContext();
        var editor = context.Render<DhcpOptionsEditor>(parameters => parameters.Add(p => p.Status, PageInteractionTestContext.EmptyStatus()));
        editor.Find("input[placeholder='tag:guest']").Input("tag:guest");
        editor.Find("input[placeholder='option:router,192.168.1.1']").Input("option:dns-server,192.0.2.2");

        Button(editor, applyPreset ? "Add" : "Append").Click();

        Assert.True(context.UnsavedWork.HasLocalEditorInput);
        Assert.Single(context.Session.Draft.PendingChanges);
        Button(editor, "Reset option inputs").Click();
        Assert.False(context.UnsavedWork.HasLocalEditorInput);
        Assert.True(context.UnsavedWork.HasSharedStagedChanges);
    }

    [Fact]
    public async Task HostLeaseEditing_FirstKeystrokeAndLeasePollKeepTheSameEditor()
    {
        await using var context = CreateContext();
        var leases = new ConfigurableLeasesClient();
        context.Services.AddSingleton<ILeasesClient>(leases);
        context.StatusClient.Status =
            StatusWithHostLines(ManagedHost("aa:bb:cc:dd:ee:01,192.168.1.10,host-one,12h"))
            with
            {
                LeasesPathConfigured = true,
                LeasesPath = "/leases",
                LeasesPathExists = true
            };
        var page = context.Render<DhcpPage>();
        page.WaitForAssertion(() => Assert.Single(HostRows(page)));

        var desktopInput = DesktopLeaseInput(page);
        var mobileInput = page.Find(".d-md-none input[list='dhcp-lease-dl-m']");
        desktopInput.Input("1");

        var afterFirstKeystroke = DesktopLeaseInput(page);
        Assert.Equal(desktopInput.Id, afterFirstKeystroke.Id);
        Assert.Equal(mobileInput.Id, page.Find(".d-md-none input[list='dhcp-lease-dl-m']").Id);

        afterFirstKeystroke.Input("12h");
        page.WaitForAssertion(() => Assert.True(leases.Calls >= 2), TimeSpan.FromSeconds(10));

        var afterPoll = DesktopLeaseInput(page);
        Assert.Equal(afterFirstKeystroke.Id, afterPoll.Id);
        Assert.Equal("12h", afterPoll.GetAttribute("value"));
    }

    [Fact]
    public async Task HostMacEditing_KeepsTheRawTypedBufferAcrossExternalRebuilds()
    {
        await using var context = CreateContext();
        context.StatusClient.Status =
            StatusWithHostLines(ManagedHost("aa:bb:cc:dd:ee:01,192.168.1.10,host-one"));
        var page = context.Render<DhcpPage>();
        page.WaitForAssertion(() => Assert.Single(HostRows(page)));

        const string raw = "aa:bb:cc:dd:ee:01,aa:bb:cc:dd:ee:02";
        var macInput = DesktopMacInput(page);
        var macInputId = macInput.Id;
        macInput.Input(raw);

        var afterInput = DesktopMacInput(page);
        Assert.Equal(macInputId, afterInput.Id);
        Assert.Equal(raw, afterInput.GetAttribute("value"));

        context.Session.Ui.DeactivateField();
        page.WaitForAssertion(() => Assert.Equal(macInputId, DesktopMacInput(page).Id));
        Assert.Equal(raw, DesktopMacInput(page).GetAttribute("value"));
    }

    [Fact]
    public async Task EditingManagedDuplicate_DoesNotPromoteTheExternalOccurrence()
    {
        await using var context = CreateContext();
        const string value = "aa:bb:cc:dd:ee:01,192.168.1.10,host-one";
        context.StatusClient.Status = StatusWithHostLines(ManagedHost(value), ExternalHost(value));
        var page = context.Render<DhcpPage>();
        page.WaitForAssertion(() => Assert.Equal(2, HostRows(page).Count));
        Assert.Single(HostRows(page), row => row.QuerySelector("input[placeholder='MAC']") != null);
        Assert.Single(HostRows(page), row => row.ClassList.Contains("table-light"));

        DesktopMacInput(page).Input("aa:bb:cc:dd:ee:10");

        var rows = HostRows(page);
        Assert.Equal(2, rows.Count);
        Assert.Single(rows, row => row.QuerySelector("input[placeholder='MAC']") != null);
        Assert.Single(rows, row => row.ClassList.Contains("table-light"));
        Assert.Contains("external.conf", page.Markup);
    }

    [Fact]
    public async Task DeletingManagedDuplicate_KeepsTheExternalOccurrenceProtected()
    {
        await using var context = CreateContext();
        const string value = "aa:bb:cc:dd:ee:01,192.168.1.10,host-one";
        context.StatusClient.Status = StatusWithHostLines(ManagedHost(value), ExternalHost(value));
        var page = context.Render<DhcpPage>();
        page.WaitForAssertion(() => Assert.Equal(2, HostRows(page).Count));

        var managedRow = Assert.Single(HostRows(page), row => row.QuerySelector("input[placeholder='MAC']") != null);
        Assert.IsAssignableFrom<IElement>(managedRow.QuerySelector("button.btn-danger")).Click();

        var remaining = Assert.Single(HostRows(page));
        Assert.True(remaining.ClassList.Contains("table-light"));
        Assert.Null(remaining.QuerySelector("input[placeholder='MAC']"));
        Assert.Contains("external.conf", page.Markup);

        // A later session refresh/poll must not let the generic value-based projection
        // promote the protected external occurrence back to an editable managed row.
        context.Session.Ui.DeactivateField();
        page.WaitForAssertion(() =>
        {
            var refreshed = Assert.Single(HostRows(page));
            Assert.True(refreshed.ClassList.Contains("table-light"));
            Assert.Null(refreshed.QuerySelector("input[placeholder='MAC']"));
        });
    }

    [Fact]
    public async Task DeletingAnEarlierDuplicate_KeepsTheLaterEditorAndItsRawLease()
    {
        await using var context = CreateContext();
        const string value = "aa:bb:cc:dd:ee:01,192.168.1.10,host-one";
        context.StatusClient.Status = StatusWithHostLines(ManagedHost(value), ManagedHost(value, line: 2));
        var page = context.Render<DhcpPage>();
        page.WaitForAssertion(() => Assert.Equal(2, HostRows(page).Count));

        var laterRow = HostRows(page)[1];
        var laterRowId = laterRow.Id;
        var laterLeaseInput = Assert.IsAssignableFrom<IElement>(laterRow.QuerySelector("input[list='dhcp-lease-dl']"));
        var laterLeaseInputId = laterLeaseInput.Id;
        laterLeaseInput.Input("12h");

        var laterRowAfterInput = HostRows(page)[1];
        var laterLeaseAfterInput = Assert.IsAssignableFrom<IElement>(laterRowAfterInput.QuerySelector("input[list='dhcp-lease-dl']"));
        Assert.Equal(laterLeaseInputId, laterLeaseAfterInput.Id);

        Assert.IsAssignableFrom<IElement>(HostRows(page)[0].QuerySelector("button.btn-danger")).Click();

        var surviving = Assert.Single(HostRows(page));
        Assert.Equal(laterRowId, surviving.Id);
        var survivingLease = surviving.QuerySelector("input[list='dhcp-lease-dl']");
        Assert.Equal(laterLeaseInputId, survivingLease!.Id);
        Assert.Equal("12h", survivingLease.GetAttribute("value"));
    }

    [Fact]
    public async Task HostMacInput_DoesNotAutofillFromALeaseBeforeChange()
    {
        await using var context = CreateContext();
        var lease = new LeaseEntry
        {
            Epoch = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
            Mac = "aa:bb:cc:dd:ee:01",
            Address = "192.168.1.50",
            Name = "leased"
        };
        context.Services.AddSingleton<ILeasesClient>(new ConfigurableLeasesClient(lease));
        context.StatusClient.Status =
            StatusWithHostLines(ManagedHost("aa:bb:cc:dd:ee:00,192.168.1.10,manual,12h"))
            with
            {
                LeasesPathConfigured = true,
                LeasesPath = "/leases",
                LeasesPathExists = true
            };
        var page = context.Render<DhcpPage>();
        page.WaitForAssertion(() => Assert.Single(HostRows(page)));

        DesktopMacInput(page).Input("aa:bb:cc:dd:ee:01");

        var fields = Assert.Single(HostRows(page)).QuerySelectorAll("input.form-control").ToList();
        Assert.Equal("aa:bb:cc:dd:ee:01", fields[0].GetAttribute("value"));
        Assert.Equal("manual", fields[1].GetAttribute("value"));
        Assert.Equal("192.168.1.10", fields[2].GetAttribute("value"));
        Assert.Equal("12h", fields[3].GetAttribute("value"));
    }

    [Fact]
    public async Task HostRawLeaseLocalDirtyClearsAfterSharedDraftDiscard()
    {
        await using var context = CreateContext();
        context.StatusClient.Status =
            StatusWithHostLines(ManagedHost("aa:bb:cc:dd:ee:01,192.168.1.10,host-one,6h"));
        var page = context.Render<DhcpPage>();
        page.WaitForAssertion(() => Assert.Single(HostRows(page)));

        DesktopLeaseInput(page).Input("12h");
        Assert.True(context.UnsavedWork.HasLocalEditorInput);

        context.Session.Draft.DiscardAllDraft();

        page.WaitForAssertion(() => Assert.False(context.UnsavedWork.HasLocalEditorInput));
        Assert.Equal("6h", DesktopLeaseInput(page).GetAttribute("value"));
    }

    [Fact]
    public async Task HostRawLeaseReturningToBaselineDoesNotClearLocalDirtyMidInput()
    {
        await using var context = CreateContext();
        context.StatusClient.Status =
            StatusWithHostLines(ManagedHost("aa:bb:cc:dd:ee:01,192.168.1.10,host-one,6h"));
        var page = context.Render<DhcpPage>();
        page.WaitForAssertion(() => Assert.Single(HostRows(page)));

        var leaseInput = DesktopLeaseInput(page);
        leaseInput.Input("1");
        DesktopLeaseInput(page).Input("6h");

        Assert.True(context.UnsavedWork.HasLocalEditorInput);
        Assert.Equal("6h", DesktopLeaseInput(page).GetAttribute("value"));
    }

    private static PageInteractionTestContext CreateContext()
    {
        var context = new PageInteractionTestContext();
        context.Services.AddSingleton<IEffectiveConfigDescriptorProvider, DhcpDescriptors>();
        return context;
    }

    private static IReadOnlyList<string> PendingValues(PageInteractionTestContext context) =>
        Assert.IsAssignableFrom<IReadOnlyList<string>>(
            Assert.IsType<PendingOptionChange>(Assert.Single(context.Session.Draft.PendingChanges)).NewValue);

    private static DnsmasqServiceStatus StatusWithDuplicates(string value)
    {
        var status = PageInteractionTestContext.EmptyStatus();
        ValueWithSource[] duplicates =
        [
            new(value, new ConfigValueSource("/managed.conf", "managed.conf", true, 1)),
            new(value, new ConfigValueSource("/external.conf", "external.conf", false, 1))
        ];
        return status with
        {
            EffectiveConfigSources = status.EffectiveConfigSources! with
            {
                DhcpRanges = duplicates, DhcpOptionLines = duplicates
            }
        };
    }

    private static DnsmasqServiceStatus StatusWithHostLines(params ValueWithSource[] lines)
    {
        var status = PageInteractionTestContext.EmptyStatus();
        return status with
        {
            DnsmasqSupportsDhcp = true,
            EffectiveConfigSources = status.EffectiveConfigSources! with { DhcpHostLines = lines }
        };
    }

    private static ValueWithSource ManagedHost(string value, int line = 1) =>
        new(value, new ConfigValueSource("/managed.conf", "managed.conf", true, line));

    private static ValueWithSource ExternalHost(string value, int line = 1) =>
        new(value, new ConfigValueSource("/external.conf", "external.conf", false, line));

    private static IReadOnlyList<IElement> HostRows(IRenderedComponent<DhcpPage> page) =>
        page.FindAll("tr")
            .Where(row => row.Id is { } id && id.StartsWith("dhcp-host-row-", StringComparison.Ordinal))
            .ToList();

    private static IElement DesktopMacInput(IRenderedComponent<DhcpPage> page) =>
        Assert.IsAssignableFrom<IElement>(
            HostRows(page)
                .Select(row => row.QuerySelector("input[placeholder='MAC']"))
                .FirstOrDefault(input => input != null));

    private static IElement DesktopLeaseInput(IRenderedComponent<DhcpPage> page) =>
        Assert.IsAssignableFrom<IElement>(
            Assert.Single(HostRows(page)).QuerySelector("input[list='dhcp-lease-dl']"));

    private static AngleSharp.Dom.IElement Button<T>(IRenderedComponent<T> component, string text) where T : IComponent =>
        component.FindAll("button").Single(button => button.TextContent.Trim() == text);

    private sealed class ConfigurableLeasesClient : ILeasesClient
    {
        private readonly IReadOnlyList<LeaseEntry> _entries;

        public ConfigurableLeasesClient(params LeaseEntry[] entries) => _entries = entries;

        public int Calls { get; private set; }

        public Task<LeasesResult> GetLeasesAsync(bool forceRefresh = false, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new LeasesResult(true, _entries, null));
        }
    }

    private sealed class DhcpDescriptors : IEffectiveConfigDescriptorProvider
    {
        public IReadOnlyList<EffectiveConfigFieldDescriptor> GetAll(DnsmasqServiceStatus status) =>
        [
            new("dhcp", "dhcp-range", true, status, null, null, s => s!.EffectiveConfigSources!.DhcpRanges),
            new("dhcp", "dhcp-option", true, status, null, null, s => s!.EffectiveConfigSources!.DhcpOptionLines),
            new("dhcp", "dhcp-option-force", true, status, null, null, s => s!.EffectiveConfigSources!.DhcpOptionForceLines),
            new("dhcp", "dhcp-host", true, status, null, null, s => s!.EffectiveConfigSources!.DhcpHostLines)
        ];
        public EffectiveConfigFieldDescriptor? Resolve(DnsmasqServiceStatus status, EffectiveConfigFieldRef field) =>
            GetAll(status).FirstOrDefault(descriptor => descriptor.OptionName == field.OptionName);
        public IReadOnlyDictionary<string, IReadOnlyList<EffectiveConfigFieldDescriptor>> GetBySection(
            DnsmasqServiceStatus status, IReadOnlyList<EffectiveConfigSectionView> views) =>
            new Dictionary<string, IReadOnlyList<EffectiveConfigFieldDescriptor>> { ["dhcp"] = GetAll(status) };
    }
}
