using Bunit;
using DnsmasqWebUI.Components.DnsRecords;
using DnsmasqWebUI.Components.DnsRecords.Editors;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Metadata;
using DnsmasqWebUI.Models.Dnsmasq;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;
using DnsmasqWebUI.Tests.Components.Pages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using DnsRecordsPage = DnsmasqWebUI.Components.Pages.DnsRecords;

namespace DnsmasqWebUI.Tests.Components.Pages.Reliability;

public sealed class DnsRecordsEditorReliabilityTests
{
    [Fact]
    public async Task CategoryFilterPreservesDirtyEditorInput()
    {
        await using var context = CreateContext();
        var page = context.Render<DnsRecordsPage>();
        WaitForLoadedPage(page);
        OpenHostRecordAdd(page);
        EnterEditorValue(page, 0, "dirty.example");
        Assert.True(context.UnsavedWork.HasLocalEditorInput);

        var chip = page.FindAll(".dns-record-chips button")
            .Single(button => button.TextContent.Trim() == "TXT");
        chip.Click();

        page.WaitForAssertion(() =>
        {
            Assert.Single(page.FindComponents<HostRecordEditor>());
            Assert.Equal(
                "dirty.example",
                page.FindComponent<HostRecordEditor>().FindAll("input")[0].GetAttribute("value"));
            Assert.True(context.UnsavedWork.HasLocalEditorInput);
        });
        context.JSInterop.VerifyNotInvoke("confirm");
    }

    [Fact]
    public async Task DirtyEditorAddDifferentRecordConfirmFalsePreservesInput()
    {
        await using var context = CreateContext();
        SetupConfirm(context, result: false);
        var page = context.Render<DnsRecordsPage>();
        WaitForLoadedPage(page);
        OpenHostRecordAdd(page);
        EnterEditorValue(page, 0, "dirty.example");
        Assert.True(context.UnsavedWork.HasLocalEditorInput);

        Button(page.FindComponent<AdvancedRecordSelector>(), "CNAME").Click();

        page.WaitForAssertion(() =>
        {
            context.JSInterop.VerifyInvoke("confirm");
            Assert.Single(page.FindComponents<HostRecordEditor>());
        });
        Assert.Equal(
            "dirty.example",
            page.FindComponent<HostRecordEditor>().FindAll("input")[0].GetAttribute("value"));
        Assert.True(context.UnsavedWork.HasLocalEditorInput);
    }

    [Fact]
    public async Task DirtyEditorAddDifferentRecordConfirmTrueReplacesAndClearsLocalDirty()
    {
        await using var context = CreateContext();
        SetupConfirm(context, result: true);
        var page = context.Render<DnsRecordsPage>();
        WaitForLoadedPage(page);
        OpenHostRecordAdd(page);
        EnterEditorValue(page, 0, "dirty.example");
        Assert.True(context.UnsavedWork.HasLocalEditorInput);

        Button(page.FindComponent<AdvancedRecordSelector>(), "CNAME").Click();

        page.WaitForAssertion(() =>
        {
            context.JSInterop.VerifyInvoke("confirm");
            Assert.Single(page.FindComponents<CnameRecordEditor>());
        });
        Assert.Empty(page.FindComponents<HostRecordEditor>());
        Assert.False(context.UnsavedWork.HasLocalEditorInput);
    }

    [Fact]
    public async Task DirtyEditorAddSameFormConfirmTrueStartsClean()
    {
        await using var context = CreateContext();
        SetupConfirm(context, result: true);
        var page = context.Render<DnsRecordsPage>();
        WaitForLoadedPage(page);
        OpenHostRecordAdd(page);
        EnterEditorValue(page, 0, "dirty.example");
        Assert.True(context.UnsavedWork.HasLocalEditorInput);

        Button(page.FindComponent<AdvancedRecordSelector>(), "host-record").Click();

        page.WaitForAssertion(() =>
        {
            context.JSInterop.VerifyInvoke("confirm");
            Assert.Equal(
                "",
                page.FindComponent<HostRecordEditor>().FindAll("input")[0].GetAttribute("value"));
        });
        Assert.False(context.UnsavedWork.HasLocalEditorInput);
    }

    [Fact]
    public async Task DirtyEditorEditAnotherRowConfirmFalseKeepsOriginalInput()
    {
        const string editedRaw = "one.example,192.0.2.10";
        const string otherRaw = "two.example,192.0.2.11";
        await using var context = CreateContext(editedRaw, otherRaw);
        SetupConfirm(context, result: false);
        var page = context.Render<DnsRecordsPage>();
        WaitForLoadedPage(page);
        OpenHostRecordEdit(page, editedRaw);
        EnterEditorValue(page, 0, "one.example,edited.example");
        Assert.True(context.UnsavedWork.HasLocalEditorInput);

        var otherRow = page.FindAll("tbody tr")
            .Single(row => row.TextContent.Contains(otherRaw, StringComparison.Ordinal));
        Button(otherRow, "Edit").Click();

        page.WaitForAssertion(() =>
        {
            context.JSInterop.VerifyInvoke("confirm");
            Assert.Equal(
                "one.example,edited.example",
                page.FindComponent<HostRecordEditor>().FindAll("input")[0].GetAttribute("value"));
        });
        Assert.True(context.UnsavedWork.HasLocalEditorInput);
    }

    [Fact]
    public async Task DirtyEditorEscapeConfirmFalseKeepsInput()
    {
        await using var context = CreateContext();
        SetupConfirm(context, result: false);
        var page = context.Render<DnsRecordsPage>();
        WaitForLoadedPage(page);
        OpenHostRecordAdd(page);
        EnterEditorValue(page, 0, "dirty.example");
        Assert.True(context.UnsavedWork.HasLocalEditorInput);

        page.Find(".app-page-controls-bar").KeyDown(Bunit.Key.Escape);

        page.WaitForAssertion(() =>
        {
            context.JSInterop.VerifyInvoke("confirm");
            Assert.Single(page.FindComponents<HostRecordEditor>());
        });
        Assert.Equal(
            "dirty.example",
            page.FindComponent<HostRecordEditor>().FindAll("input")[0].GetAttribute("value"));
    }

    [Fact]
    public async Task DirtyEditorDeleteUnrelatedRowKeepsInputWithoutConfirmation()
    {
        const string editedRaw = "one.example,192.0.2.10";
        const string removedRaw = "two.example,192.0.2.11";
        await using var context = CreateContext(editedRaw, removedRaw);
        var page = context.Render<DnsRecordsPage>();
        WaitForLoadedPage(page);
        OpenHostRecordEdit(page, editedRaw);
        EnterEditorValue(page, 0, "one.example,edited.example");
        Assert.True(context.UnsavedWork.HasLocalEditorInput);

        var removedRow = page.FindAll("tbody tr")
            .Single(row => row.TextContent.Contains(removedRaw, StringComparison.Ordinal));
        Button(removedRow, "Remove").Click();

        page.WaitForAssertion(() =>
        {
            Assert.Single(page.FindComponents<HostRecordEditor>());
            Assert.DoesNotContain(removedRaw, page.Markup);
        });
        Assert.Equal(
            "one.example,edited.example",
            page.FindComponent<HostRecordEditor>().FindAll("input")[0].GetAttribute("value"));
        Assert.True(context.UnsavedWork.HasLocalEditorInput);
        context.JSInterop.VerifyNotInvoke("confirm");
    }

    [Fact]
    public async Task DirtyEditorDeleteEditedRowConfirmFalseKeepsInputAndDoesNotStageRemoval()
    {
        const string editedRaw = "one.example,192.0.2.10";
        const string otherRaw = "two.example,192.0.2.11";
        await using var context = CreateContext(editedRaw, otherRaw);
        SetupConfirm(context, result: false);
        var page = context.Render<DnsRecordsPage>();
        WaitForLoadedPage(page);
        OpenHostRecordEdit(page, editedRaw);
        EnterEditorValue(page, 0, "one.example,edited.example");
        Assert.True(context.UnsavedWork.HasLocalEditorInput);

        var editedRow = page.FindAll("tbody tr")
            .Single(row => row.TextContent.Contains(editedRaw, StringComparison.Ordinal));
        Button(editedRow, "Remove").Click();

        page.WaitForAssertion(() =>
        {
            context.JSInterop.VerifyInvoke("confirm");
            Assert.Single(page.FindComponents<HostRecordEditor>());
        });
        Assert.Equal(
            "one.example,edited.example",
            page.FindComponent<HostRecordEditor>().FindAll("input")[0].GetAttribute("value"));
        Assert.Empty(context.Session.Draft.PendingChanges);
    }

    [Fact]
    public async Task DirtyEditorAddDifferentRecordConfirmFailureKeepsInput()
    {
        await using var context = CreateContext();
        context.JSInterop.Setup<bool>("confirm", _ => true)
            .SetException(new JSException("The circuit is disconnected."));
        var page = context.Render<DnsRecordsPage>();
        WaitForLoadedPage(page);
        OpenHostRecordAdd(page);
        EnterEditorValue(page, 0, "dirty.example");
        Assert.True(context.UnsavedWork.HasLocalEditorInput);

        Button(page.FindComponent<AdvancedRecordSelector>(), "CNAME").Click();

        page.WaitForAssertion(() =>
        {
            context.JSInterop.VerifyInvoke("confirm");
            Assert.Single(page.FindComponents<HostRecordEditor>());
        });
        Assert.Equal(
            "dirty.example",
            page.FindComponent<HostRecordEditor>().FindAll("input")[0].GetAttribute("value"));
    }

    [Fact]
    public async Task ExplicitCancelClosesWithoutConfirmation()
    {
        await using var context = CreateContext();
        var page = context.Render<DnsRecordsPage>();
        WaitForLoadedPage(page);
        OpenHostRecordAdd(page);
        EnterEditorValue(page, 0, "dirty.example");
        Assert.True(context.UnsavedWork.HasLocalEditorInput);

        Button(page.FindComponent<HostRecordEditor>(), "Cancel").Click();

        page.WaitForAssertion(() => Assert.Empty(page.FindComponents<HostRecordEditor>()));
        context.JSInterop.VerifyNotInvoke("confirm");
        Assert.False(context.UnsavedWork.HasLocalEditorInput);
    }

    [Fact]
    public async Task SuccessfulStageClosesWithoutConfirmation()
    {
        await using var context = CreateContext();
        var page = context.Render<DnsRecordsPage>();
        WaitForLoadedPage(page);
        OpenHostRecordAdd(page);
        EnterEditorValue(page, 0, "new.example");
        Assert.True(context.UnsavedWork.HasLocalEditorInput);

        Button(page.FindComponent<HostRecordEditor>(), "Save").Click();

        page.WaitForAssertion(() => Assert.Empty(page.FindComponents<HostRecordEditor>()));
        var pending = Assert.IsType<PendingOptionChange>(Assert.Single(context.Session.Draft.PendingChanges));
        Assert.Equal(
            ["new.example"],
            Assert.IsAssignableFrom<IReadOnlyList<string>>(pending.NewValue));
        context.JSInterop.VerifyNotInvoke("confirm");
        Assert.False(context.UnsavedWork.HasLocalEditorInput);
    }

    [Fact]
    public async Task ExistingMultiOwnerHostRecordPreservesRawContractThroughEditor()
    {
        const string raw = "one.example,two.example,192.0.2.53,2001:db8::53,300";
        await using var context = CreateContext(raw);
        var page = context.Render<DnsRecordsPage>();
        WaitForLoadedPage(page);
        OpenHostRecordEdit(page, raw);

        var editor = page.FindComponent<HostRecordEditor>();
        var inputs = editor.FindAll("input");
        Assert.Equal("one.example, two.example", inputs[0].GetAttribute("value"));
        Assert.Equal("192.0.2.53", inputs[1].GetAttribute("value"));
        Assert.Equal("2001:db8::53", inputs[2].GetAttribute("value"));
        Assert.Equal("300", inputs[3].GetAttribute("value"));

        editor.FindAll("input")[3].Input("301");
        Button(editor, "Save").Click();

        page.WaitForAssertion(() => Assert.Empty(page.FindComponents<HostRecordEditor>()));
        var pending = Assert.IsType<PendingOptionChange>(Assert.Single(context.Session.Draft.PendingChanges));
        Assert.Equal(
            ["one.example,two.example,192.0.2.53,2001:db8::53,301"],
            Assert.IsAssignableFrom<IReadOnlyList<string>>(pending.NewValue));
    }

    [Fact]
    public async Task PendingDiscardConfirmation_StaleResultDoesNotReplaceNewerEditor()
    {
        await using var context = CreateContext();
        var runtime = new DelayedConfirmJSRuntime(context.JSInterop.JSRuntime);
        context.Services.AddSingleton<IJSRuntime>(runtime);
        var page = context.Render<DnsRecordsPage>();
        WaitForLoadedPage(page);
        OpenHostRecordAdd(page);
        EnterEditorValue(page, 0, "dirty.example");
        Assert.True(context.UnsavedWork.HasLocalEditorInput);

        var selector = page.FindComponent<AdvancedRecordSelector>();
        var firstClick = page.InvokeAsync(() => Button(selector, "CNAME").ClickAsync());
        page.WaitForAssertion(() => Assert.Equal(1, runtime.PendingCount));

        var secondClick = page.InvokeAsync(() => Button(selector, "host-record").ClickAsync());
        page.WaitForAssertion(() => Assert.Equal(2, runtime.PendingCount));

        runtime.Complete(1, result: true);
        await secondClick;
        page.WaitForAssertion(() =>
        {
            Assert.Empty(page.FindComponents<CnameRecordEditor>());
            Assert.Equal(
                "",
                page.FindComponent<HostRecordEditor>().FindAll("input")[0].GetAttribute("value"));
        });

        runtime.Complete(0, result: true);
        await firstClick;

        Assert.Empty(page.FindComponents<CnameRecordEditor>());
        Assert.Single(page.FindComponents<HostRecordEditor>());
    }

    [Fact]
    public async Task PendingDiscardConfirmation_AfterPageDisposalIsIgnored()
    {
        await using var context = CreateContext();
        var runtime = new DelayedConfirmJSRuntime(context.JSInterop.JSRuntime);
        context.Services.AddSingleton<IJSRuntime>(runtime);
        var page = context.Render<DnsRecordsPage>();
        WaitForLoadedPage(page);
        OpenHostRecordAdd(page);
        EnterEditorValue(page, 0, "dirty.example");

        var click = page.InvokeAsync(() =>
            Button(page.FindComponent<AdvancedRecordSelector>(), "CNAME").ClickAsync());
        page.WaitForAssertion(() => Assert.Equal(1, runtime.PendingCount));

        page.Dispose();
        runtime.Complete(0, result: true);
        await click;

        Assert.True(page.IsDisposed);
    }

    private static PageInteractionTestContext CreateContext(params string[] hostRecordValues)
    {
        var context = new PageInteractionTestContext();
        context.Services.AddSingleton<IEffectiveConfigDescriptorProvider, HostRecordDescriptors>();
        var status = PageInteractionTestContext.EmptyStatus();
        var sources = hostRecordValues
            .Select((value, index) => new ValueWithSource(
                value,
                new ConfigValueSource("/managed.conf", "managed.conf", true, index + 1)))
            .ToArray();
        context.StatusClient.Status = status with
        {
            EffectiveConfig = status.EffectiveConfig! with { HostRecordValues = hostRecordValues },
            EffectiveConfigSources = status.EffectiveConfigSources! with { HostRecordValues = sources }
        };
        return context;
    }

    private static void SetupConfirm(PageInteractionTestContext context, bool result) =>
        context.JSInterop.Setup<bool>("confirm", _ => true).SetResult(result);

    private static void WaitForLoadedPage(IRenderedComponent<DnsRecordsPage> page) =>
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".dns-record-chips")));

    private static void OpenHostRecordAdd(IRenderedComponent<DnsRecordsPage> page)
    {
        Button(page.FindComponent<AdvancedRecordSelector>(), "host-record").Click();
        page.WaitForAssertion(() => Assert.Single(page.FindComponents<HostRecordEditor>()));
    }

    private static void OpenHostRecordEdit(IRenderedComponent<DnsRecordsPage> page, string rawValue)
    {
        page.WaitForAssertion(() => Assert.Contains(rawValue, page.Markup, StringComparison.Ordinal));
        var row = page.FindAll("tbody tr")
            .Single(candidate => candidate.TextContent.Contains(rawValue, StringComparison.Ordinal));
        Button(row, "Edit").Click();
        page.WaitForAssertion(() => Assert.Single(page.FindComponents<HostRecordEditor>()));
    }

    private static void EnterEditorValue(IRenderedComponent<DnsRecordsPage> page, int index, string value)
    {
        page.Find(".dns-record-editor-panel").QuerySelectorAll("input")[index].Input(value);
        // bUnit dispatches the event at the target only; mirror the browser's input bubbling
        // into the editor boundary so the page-level dirty contract is exercised.
        var boundary = page.Find(".dns-record-editor-panel").ParentElement;
        Assert.NotNull(boundary);
        boundary!.Input("dirty");
    }

    private static AngleSharp.Dom.IElement Button<T>(IRenderedComponent<T> component, string text)
        where T : Microsoft.AspNetCore.Components.IComponent =>
        component.FindAll("button").Single(button => button.TextContent.Trim() == text);

    private static AngleSharp.Dom.IElement Button(AngleSharp.Dom.IElement root, string text) =>
        root.QuerySelectorAll("button").Single(button => button.TextContent.Trim() == text);

    private sealed class HostRecordDescriptors : IEffectiveConfigDescriptorProvider
    {
        public IReadOnlyList<EffectiveConfigFieldDescriptor> GetAll(DnsmasqServiceStatus status) =>
            [HostRecord(status)];

        public IReadOnlyDictionary<string, IReadOnlyList<EffectiveConfigFieldDescriptor>> GetBySection(
            DnsmasqServiceStatus status,
            IReadOnlyList<EffectiveConfigSectionView> views) =>
            new Dictionary<string, IReadOnlyList<EffectiveConfigFieldDescriptor>>
            {
                [EffectiveConfigSections.SectionDnsRecords] = GetAll(status)
            };

        public EffectiveConfigFieldDescriptor? Resolve(
            DnsmasqServiceStatus status,
            EffectiveConfigFieldRef field) =>
            string.Equals(
                field.SectionId,
                EffectiveConfigSections.SectionDnsRecords,
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                field.OptionName,
                DnsmasqConfKeys.HostRecord,
                StringComparison.OrdinalIgnoreCase)
                ? HostRecord(status)
                : null;

        private static EffectiveConfigFieldDescriptor HostRecord(DnsmasqServiceStatus status) =>
            new(
                EffectiveConfigSections.SectionDnsRecords,
                DnsmasqConfKeys.HostRecord,
                IsMultiValue: true,
                Status: status,
                ResolveValue: null,
                ResolveSource: null,
                ResolveItems: current => current?.EffectiveConfigSources?.HostRecordValues);
    }

    private sealed class DelayedConfirmJSRuntime(IJSRuntime inner) : IJSRuntime
    {
        private readonly List<TaskCompletionSource<bool>> _pending = [];

        public int PendingCount
        {
            get
            {
                lock (_pending)
                    return _pending.Count;
            }
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args)
        {
            if (identifier == "confirm" && typeof(TValue) == typeof(bool))
            {
                var completion = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_pending)
                    _pending.Add(completion);
                return new ValueTask<TValue>((Task<TValue>)(object)completion.Task);
            }

            return inner.InvokeAsync<TValue>(identifier, cancellationToken, args);
        }

        public void Complete(int index, bool result)
        {
            TaskCompletionSource<bool> completion;
            lock (_pending)
                completion = _pending[index];
            completion.SetResult(result);
        }
    }
}
