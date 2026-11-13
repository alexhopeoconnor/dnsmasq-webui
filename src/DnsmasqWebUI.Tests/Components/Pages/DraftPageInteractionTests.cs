using Bunit;
using Bunit.TestDoubles;
using DnsmasqWebUI.Components.EffectiveConfig;
using DnsmasqWebUI.Models.Dnsmasq;
using Microsoft.AspNetCore.Components;
using DnsmasqWebUI.Components.DnsRecords.Editors;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.DnsRecords;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;
using DnsmasqWebUI.Models.Hosts;
using DnsRecordsPage = DnsmasqWebUI.Components.Pages.DnsRecords;
using HostsPage = DnsmasqWebUI.Components.Pages.Hosts;
using FiltersPage = DnsmasqWebUI.Components.Pages.Filters;
using DhcpPage = DnsmasqWebUI.Components.Pages.Dhcp;
using DnsmasqPage = DnsmasqWebUI.Components.Pages.Dnsmasq;

namespace DnsmasqWebUI.Tests.Components.Pages;

public class DraftPageInteractionTests
{
    [Fact]
    public Task DnsRecords_SaveRefreshSupersedesAnOlderRead() =>
        AssertNewRefreshWinsAsync<DnsRecordsPage>();

    [Fact]
    public Task ResolverPolicy_SaveRefreshSupersedesAnOlderRead() =>
        AssertNewRefreshWinsAsync<FiltersPage>();

    private static async Task AssertNewRefreshWinsAsync<TPage>() where TPage : class, IComponent
    {
        await using var context = new PageInteractionTestContext();
        var page = context.Render<TPage>();
        var delayedRead = new TaskCompletionSource<DnsmasqServiceStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken oldRequest = default;
        context.StatusClient.Handler = ct =>
        {
            oldRequest = ct;
            // Intentionally model a provider that finishes after cancellation.
            return delayedRead.Task;
        };
        var editor = page.FindComponent<Stub<EffectiveConfigSection>>();
        var refresh = editor.Instance.Parameters.Get(p => p.OnSaveCompleted);
        var firstRefresh = page.InvokeAsync(() => refresh.InvokeAsync());
        page.WaitForAssertion(() => Assert.Equal(2, context.StatusClient.Calls));

        var latest = PageInteractionTestContext.EmptyStatus() with { DnsmasqVersion = "latest" };
        context.StatusClient.Handler = _ => Task.FromResult(latest);
        await page.InvokeAsync(() => refresh.InvokeAsync());

        Assert.True(oldRequest.IsCancellationRequested);
        Assert.Same(latest, editor.Instance.Parameters.Get(p => p.Status));
        delayedRead.SetResult(PageInteractionTestContext.EmptyStatus() with { DnsmasqVersion = "stale" });
        await firstRefresh;
        Assert.Same(latest, editor.Instance.Parameters.Get(p => p.Status));
    }

    [Fact]
    public Task DnsRecords_NavigationCancelsPendingRead() => AssertDisposalCancelsReadAsync<DnsRecordsPage>();

    [Fact]
    public Task ResolverPolicy_NavigationCancelsPendingRead() => AssertDisposalCancelsReadAsync<FiltersPage>();

    private static async Task AssertDisposalCancelsReadAsync<TPage>() where TPage : IComponent, IAsyncDisposable
    {
        await using var context = new PageInteractionTestContext();
        var delayedRead = new TaskCompletionSource<DnsmasqServiceStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken pending = default;
        context.StatusClient.Handler = ct => { pending = ct; return delayedRead.Task; };
        var page = context.Render<TPage>();
        page.WaitForAssertion(() => Assert.Equal(1, context.StatusClient.Calls));
        await context.DisposeComponentsAsync();
        Assert.True(pending.IsCancellationRequested);
        delayedRead.SetResult(PageInteractionTestContext.EmptyStatus());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MxApply_StagesAllInputsTogetherWithoutReloadingStatus(bool alreadyEditing)
    {
        await using var context = new PageInteractionTestContext();
        if (alreadyEditing) context.Session.Ui.EnterEditMode();
        var page = context.Render<DnsRecordsPage>();
        page.Find("#mx-target-input").Input("mail.example.test");
        page.Find("#localmx-check").Change(true);
        page.Find("#selfmx-check").Change(true);
        var notifications = new List<int>();
        context.Session.Changed += () => notifications.Add(context.Session.Draft.PendingChanges.Count);

        Button(page, "Apply MX defaults").Click();

        page.WaitForAssertion(() =>
        {
            var changes = context.Session.Draft.PendingChanges.OfType<PendingOptionChange>().ToDictionary(c => c.OptionName);
            Assert.Equal("mail.example.test", changes["mx-target"].NewValue);
            Assert.Equal(true, changes["localmx"].NewValue);
            Assert.Equal(true, changes["selfmx"].NewValue);
            Assert.Equal([3], notifications);
            Assert.Equal(1, context.Validation.Calls);
            Assert.Equal(1, context.StatusClient.Calls);
        });
    }

    [Fact]
    public async Task UnrelatedSessionEvent_PreservesDirtyMxInputs_AndResetUsesSharedDraft()
    {
        await using var context = new PageInteractionTestContext();
        var page = context.Render<DnsRecordsPage>();
        page.Find("#mx-target-input").Input("uncommitted.example");
        Assert.True(context.UnsavedWork.HasLocalEditorInput);
        await page.InvokeAsync(() => context.Session.Draft.TrackCommit(
            new("dns-records", "mx-target", null, "staged.example", null)));

        Assert.Equal("uncommitted.example", page.Find("#mx-target-input").GetAttribute("value"));
        Button(page, "Reset MX inputs").Click();
        Assert.Equal("staged.example", page.Find("#mx-target-input").GetAttribute("value"));
        Assert.False(context.UnsavedWork.HasLocalEditorInput);
    }

    [Fact]
    public async Task AdvancedSelector_OpensEveryRegisteredEditor()
    {
        await using var context = new PageInteractionTestContext();
        var page = context.Render<DnsRecordsPage>();

        foreach (var template in DnsRecordAdvancedTemplates.All)
        {
            page.Find("#advanced-record-type").Change(template.OptionName);
            Assert.True(context.UnsavedWork.HasLocalEditorInput);
            Button(page, "Add advanced record").Click();
            Assert.Equal(template.OptionName, page.FindComponent<AdvancedDnsRecordEditor>().Instance.OptionName);
            Assert.True(Button(page, "Add advanced record").HasAttribute("disabled"));
            Assert.False(context.UnsavedWork.HasLocalEditorInput);
        }
    }

    [Fact]
    public async Task DnsRecords_LoadFailureHasRetry_AndSuccessRetainsDraft()
    {
        await using var context = new PageInteractionTestContext();
        context.StatusClient.Failure = new HttpRequestException("Unavailable");
        context.Session.Draft.TrackCommit(new("dns-records", "mx-target", null, "staged.example", null));
        var page = context.Render<DnsRecordsPage>();
        Assert.Contains("Could not load DNS records", page.Find("[role=alert]").TextContent);
        Assert.Empty(page.FindAll(".spinner-border"));

        context.StatusClient.Failure = null;
        Button(page, "Retry").Click();

        page.WaitForAssertion(() => Assert.Equal("staged.example", page.Find("#mx-target-input").GetAttribute("value")));
        Assert.Empty(page.FindAll("[role=alert]"));
        Assert.Single(context.Session.Draft.PendingChanges);
    }

    [Fact]
    public async Task ResolverPolicy_LoadFailureHasWorkingRetry()
    {
        await using var context = new PageInteractionTestContext();
        context.StatusClient.Failure = new HttpRequestException("Unavailable");
        var page = context.Render<FiltersPage>();
        Assert.Contains("Could not load resolver policy", page.Find("[role=alert]").TextContent);
        context.StatusClient.Failure = null;
        Button(page, "Retry").Click();
        page.WaitForAssertion(() => Assert.NotNull(page.Find("#filters-search")));
        Assert.Empty(page.FindAll("[role=alert]"));
    }

    [Fact]
    public async Task Hosts_RefreshAndRevisitPreserveOriginalBaselineAndDraft()
    {
        await using var context = new PageInteractionTestContext();
        context.HostsClient.Entries = [Host("original")];
        context.Session.Draft.SetManagedHostsDraft([Host("original")], [Host("mine")], "/managed.hosts");
        var page = context.Render<HostsPage>();
        context.HostsClient.Entries = [Host("external")];

        Button(page, "Refresh").Click();
        Assert.Equal("original", context.Session.Draft.ManagedHostsDraft!.OldEntries[0].Names[0]);
        Assert.Equal("mine", context.Session.Draft.ManagedHostsDraft.NewEntries[0].Names[0]);
        Assert.Contains("mine", page.Markup);

        page.Dispose();
        var revisited = context.Render<HostsPage>();
        Assert.Equal("original", context.Session.Draft.ManagedHostsDraft.OldEntries[0].Names[0]);
        Assert.Contains("mine", revisited.Markup);
    }

    [Fact]
    public async Task Hosts_ExternalManagedFileChange_ShowsAccessibleConflictBeforeSave()
    {
        await using var context = new PageInteractionTestContext();
        context.HostsClient.Entries = [Host("original")];
        context.Session.Draft.SetManagedHostsDraft([Host("original")], [Host("mine")], "/managed.hosts");
        var page = context.Render<HostsPage>();

        context.HostsClient.Entries = [Host("external")];
        Button(page, "Refresh").Click();

        page.WaitForAssertion(() =>
        {
            var warning = page.Find(".hosts-draft-conflict");
            Assert.Equal("alert", warning.GetAttribute("role"));
            Assert.Contains("changed outside this draft", warning.TextContent);
            var discard = warning.QuerySelectorAll("button")
                .Single(button => button.TextContent.Trim() == "Discard Hosts draft and reload");
            Assert.NotNull(discard);
            Assert.Equal("original", context.Session.Draft.ManagedHostsDraft!.OldEntries[0].Names[0]);
        });
    }

    [Fact]
    public async Task Hosts_RevisitAfterExternalChange_ShowsConflictWithoutRebasingDraft()
    {
        await using var context = new PageInteractionTestContext();
        context.HostsClient.Entries = [Host("original")];
        context.Session.Draft.SetManagedHostsDraft([Host("original")], [Host("mine")], "/managed.hosts");
        var page = context.Render<HostsPage>();
        page.Dispose();

        context.HostsClient.Entries = [Host("external")];
        var revisited = context.Render<HostsPage>();

        revisited.WaitForAssertion(() =>
        {
            Assert.NotNull(revisited.Find(".hosts-draft-conflict"));
            Assert.Equal("original", context.Session.Draft.ManagedHostsDraft!.OldEntries[0].Names[0]);
            Assert.Equal("mine", context.Session.Draft.ManagedHostsDraft.NewEntries[0].Names[0]);
        });
    }

    [Fact]
    public async Task Hosts_DiscardConflictDraft_ReloadsDiskAndPreservesOtherStagedChanges()
    {
        await using var context = new PageInteractionTestContext();
        context.HostsClient.Entries = [Host("original")];
        context.Session.Draft.SetManagedHostsDraft([Host("original")], [Host("mine")], "/managed.hosts");
        context.Session.Draft.TrackCommit(new("dns-records", "mx-target", null, "staged.example", null));
        var page = context.Render<HostsPage>();

        context.HostsClient.Entries = [Host("external")];
        Button(page, "Refresh").Click();
        page.WaitForAssertion(() => Assert.NotNull(page.Find(".hosts-draft-conflict")));

        page.Find(".hosts-draft-conflict").QuerySelectorAll("button")
            .Single(button => button.TextContent.Trim() == "Discard Hosts draft and reload")
            .Click();

        page.WaitForAssertion(() =>
        {
            Assert.Null(context.Session.Draft.ManagedHostsDraft);
            var pending = Assert.IsType<PendingOptionChange>(Assert.Single(context.Session.Draft.PendingChanges));
            Assert.Equal("mx-target", pending.OptionName);
            Assert.Empty(page.FindAll(".hosts-draft-conflict"));
            Assert.Contains("external", page.Markup);
        });
    }

    [Fact]
    public async Task Hosts_DiscardReadFailure_RetainsDraftInlineEditAndOffersRetry()
    {
        await using var context = new PageInteractionTestContext();
        context.HostsClient.Entries = [Host("original")];
        context.Session.Draft.SetManagedHostsDraft([Host("original")], [Host("mine")], "/managed.hosts");
        context.Session.Draft.TrackCommit(new("dns-records", "mx-target", null, "staged.example", null));
        var page = context.Render<HostsPage>();

        context.HostsClient.Entries = [Host("external")];
        Button(page, "Refresh").Click();
        page.WaitForAssertion(() => Assert.NotNull(page.Find(".hosts-draft-conflict")));

        page.Find("tr.hosts-row--editable").Click();
        Button(page, "Edit").Click();
        page.Find("tr.hosts-row--editing input").Input("192.0.2.77");

        context.HostsClient.Failure = new HttpRequestException("Unavailable");
        Button(page.Find(".hosts-draft-conflict"), "Discard Hosts draft and reload").Click();

        page.WaitForAssertion(() =>
        {
            var warning = page.Find(".hosts-draft-conflict");
            Assert.Contains("could not be read", warning.TextContent);
            Assert.Equal("192.0.2.77", page.Find("tr.hosts-row--editing input").GetAttribute("value"));
            Assert.Equal("original", context.Session.Draft.ManagedHostsDraft!.OldEntries[0].Names[0]);
            Assert.Equal("mine", context.Session.Draft.ManagedHostsDraft.NewEntries[0].Names[0]);
            Assert.Single(context.Session.Draft.PendingChanges.OfType<PendingOptionChange>());
            Assert.NotNull(Button(warning, "Retry"));
        });

        context.HostsClient.Failure = null;
        context.HostsClient.Entries = [Host("external-updated")];
        Button(page.Find(".hosts-draft-conflict"), "Retry").Click();

        page.WaitForAssertion(() =>
        {
            Assert.Null(context.Session.Draft.ManagedHostsDraft);
            Assert.Empty(page.FindAll(".hosts-draft-conflict"));
            Assert.Empty(page.FindAll("tr.hosts-row--editing"));
            Assert.Contains("external-updated", page.Markup);
            Assert.Single(context.Session.Draft.PendingChanges.OfType<PendingOptionChange>());
        });
    }

    [Fact]
    public async Task Hosts_SupersededDiscardRead_DoesNotClearDraft()
    {
        await using var context = new PageInteractionTestContext();
        context.HostsClient.Entries = [Host("original")];
        context.Session.Draft.SetManagedHostsDraft([Host("original")], [Host("mine")], "/managed.hosts");
        var page = context.Render<HostsPage>();

        context.HostsClient.Entries = [Host("external")];
        Button(page, "Refresh").Click();
        page.WaitForAssertion(() => Assert.NotNull(page.Find(".hosts-draft-conflict")));

        var delayedRead = new TaskCompletionSource<IReadOnlyList<HostEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        context.HostsClient.Handler = _ =>
        {
            var call = Interlocked.Increment(ref calls);
            return call == 1
                ? delayedRead.Task
                : Task.FromResult<IReadOnlyList<HostEntry>>([Host("external-refresh")]);
        };

        var discardClick = page.InvokeAsync(() =>
            Button(page.Find(".hosts-draft-conflict"), "Discard Hosts draft and reload").ClickAsync());
        page.WaitForAssertion(() => Assert.Equal(1, Volatile.Read(ref calls)));

        Button(page, "Refresh").Click();
        page.WaitForAssertion(() => Assert.Equal(2, Volatile.Read(ref calls)));

        delayedRead.SetResult([Host("external")]);
        page.WaitForAssertion(() =>
        {
            Assert.NotNull(context.Session.Draft.ManagedHostsDraft);
            Assert.Equal("mine", context.Session.Draft.ManagedHostsDraft!.NewEntries[0].Names[0]);
            Assert.NotNull(page.Find(".hosts-draft-conflict"));
        });
        await discardClick;
    }

    [Fact]
    public async Task Hosts_AliasOnlyExternalChange_ShowsConflictBeforeSave()
    {
        await using var context = new PageInteractionTestContext();
        context.HostsClient.Entries = [HostWithNames("original", "alias-one")];
        context.Session.Draft.SetManagedHostsDraft(
            [HostWithNames("original", "alias-one")],
            [Host("mine")],
            "/managed.hosts");
        var page = context.Render<HostsPage>();

        context.HostsClient.Entries = [HostWithNames("original", "alias-two")];
        Button(page, "Refresh").Click();

        page.WaitForAssertion(() =>
        {
            var warning = page.Find(".hosts-draft-conflict");
            Assert.Contains("changed outside this draft", warning.TextContent);
            Assert.Equal(
                ["original", "alias-one"],
                context.Session.Draft.ManagedHostsDraft!.OldEntries[0].Names);
        });
    }

    [Fact]
    public async Task Hosts_DestinationChange_ShowsDestinationWarningInsteadOfStaleConflict()
    {
        await using var context = new PageInteractionTestContext();
        context.HostsClient.Entries = [Host("original")];
        context.Session.Draft.SetManagedHostsDraft([Host("original")], [Host("mine")], "/old-managed.hosts");

        var page = context.Render<HostsPage>();

        page.WaitForAssertion(() =>
        {
            Assert.Contains("destination changed", page.Markup);
            Assert.Empty(page.FindAll(".hosts-draft-conflict"));
        });
    }

    [Fact]
    public async Task Hosts_InitialLoadFailureShowsRetryInsteadOfEndlessSpinner()
    {
        await using var context = new PageInteractionTestContext();
        context.StatusClient.Failure = new HttpRequestException("Unavailable");
        var page = context.Render<HostsPage>();
        Assert.Contains("Unavailable", page.Find("[role=alert]").TextContent);
        Assert.Empty(page.FindAll(".spinner-border"));
        context.StatusClient.Failure = null;
        Button(page, "Retry").Click();
        page.WaitForAssertion(() => Assert.NotNull(Button(page, "Refresh")));
    }

    [Fact]
    public async Task Dhcp_InitialLoadFailureStopsSpinner_AndRetryLoadsThePage()
    {
        await using var context = new PageInteractionTestContext();
        context.StatusClient.Failure = new HttpRequestException("Unavailable");

        var page = context.Render<DhcpPage>();
        page.WaitForAssertion(() =>
        {
            Assert.Contains("Could not load DHCP configuration", page.Find("[role=alert]").TextContent);
            Assert.Empty(page.FindAll(".spinner-border"));
        });

        context.StatusClient.Failure = null;
        Button(page, "Retry").Click();

        page.WaitForAssertion(() =>
        {
            Assert.Contains("DHCP not available", page.Markup);
            Assert.Empty(page.FindAll("[role=alert]"));
        });
    }

    [Fact]
    public async Task Dnsmasq_InitialLoadFailureHasRetry_AndRetryShowsThePreviousViewContract()
    {
        await using var context = new PageInteractionTestContext();
        context.StatusClient.Failure = new HttpRequestException("Unavailable");

        var page = context.Render<DnsmasqPage>();
        page.WaitForAssertion(() =>
        {
            Assert.Contains("Could not load service configuration", page.Find("[role=alert]").TextContent);
            Assert.Empty(page.FindAll(".spinner-border"));
        });

        context.StatusClient.Failure = null;
        Button(page, "Retry").Click();

        page.WaitForAssertion(() =>
        {
            Assert.NotNull(Button(page, "Refresh configuration"));
            Assert.Empty(page.FindAll("[role=alert]"));
        });
    }

    [Fact]
    public async Task Hosts_FailedRefreshKeepsRowsAndPendingDraft_AndMarksThemStale()
    {
        await using var context = new PageInteractionTestContext();
        context.HostsClient.Entries = [Host("original")];
        context.Session.Draft.SetManagedHostsDraft([Host("original")], [Host("mine")], "/managed.hosts");
        var page = context.Render<HostsPage>();

        context.StatusClient.Failure = new HttpRequestException("Unavailable");
        Button(page, "Refresh").Click();

        page.WaitForAssertion(() =>
        {
            Assert.Contains("Showing previously loaded data", page.Find("[role=status]").TextContent);
            Assert.Contains("mine", page.Markup);
            Assert.Equal("original", context.Session.Draft.ManagedHostsDraft!.OldEntries[0].Names[0]);
        });
    }

    private static AngleSharp.Dom.IElement Button<T>(IRenderedComponent<T> page, string text)
        where T : Microsoft.AspNetCore.Components.IComponent =>
        page.FindAll("button").Single(button => button.TextContent.Trim() == text);

    private static AngleSharp.Dom.IElement Button(AngleSharp.Dom.IElement root, string text) =>
        root.QuerySelectorAll("button").Single(button => button.TextContent.Trim() == text);

    private static HostEntry Host(string name) => new()
    {
        Id = $"192.0.2.1|{name}", LineNumber = 1, Address = "192.0.2.1", Names = [name]
    };

    private static HostEntry HostWithNames(params string[] names) => new()
    {
        Id = $"192.0.2.1|{string.Join(",", names)}",
        LineNumber = 1,
        Address = "192.0.2.1",
        Names = [.. names]
    };
}
