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

    private static HostEntry Host(string name) => new()
    {
        Id = $"192.0.2.1|{name}", LineNumber = 1, Address = "192.0.2.1", Names = [name]
    };
}
