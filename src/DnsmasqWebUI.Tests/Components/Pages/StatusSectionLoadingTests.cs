using Bunit;
using DnsmasqWebUI.Components.Dnsmasq.Status;
using DnsmasqWebUI.Models.Dnsmasq;

namespace DnsmasqWebUI.Tests.Components.Pages;

public sealed class StatusSectionLoadingTests
{
    [Fact]
    public async Task InitialFailureOffersRetryAndFailedRefreshKeepsPreviousOutput()
    {
        await using var context = new PageInteractionTestContext();
        context.ComponentFactories.Clear();
        context.StatusClient.Failure = new IOException("Unavailable");
        var section = context.Render<StatusSection>();
        Assert.Contains("Could not load service status", section.Find("[role=alert]").TextContent);

        context.StatusClient.Failure = null;
        context.StatusClient.Status = PageInteractionTestContext.EmptyStatus() with
        {
            StatusShowConfigured = true, StatusShowOutput = "dnsmasq running"
        };
        Button(section, "Retry").Click();
        Assert.Contains("dnsmasq running", section.Find("pre").TextContent);

        context.StatusClient.Failure = new IOException("Unavailable");
        Button(section, "Refresh").Click();
        Assert.Contains("Showing previously loaded data", section.Find("[role=status]").TextContent);
        Assert.Contains("dnsmasq running", section.Find("pre").TextContent);
        Assert.False(Button(section, "Retry").HasAttribute("disabled"));
    }

    [Fact]
    public async Task NavigationCancelsStatusReadWithoutCreatingAPollTimerAfterDisposal()
    {
        await using var context = new PageInteractionTestContext();
        context.ComponentFactories.Clear();
        var delayed = new TaskCompletionSource<DnsmasqServiceStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken pending = default;
        context.StatusClient.Handler = ct => { pending = ct; return delayed.Task; };
        context.Render<StatusSection>();
        Assert.Equal(1, context.StatusClient.Calls);

        await context.DisposeComponentsAsync();
        Assert.True(pending.IsCancellationRequested);
        delayed.SetResult(PageInteractionTestContext.EmptyStatus());
    }

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<StatusSection> component, string text) =>
        component.FindAll("button").Single(button => button.TextContent.Trim() == text);
}
