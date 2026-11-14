using Bunit;
using DnsmasqWebUI.Components.Shared;
using DnsmasqWebUI.Tests.Components.Pages;

namespace DnsmasqWebUI.Tests.Components.Shared.Reliability;

public sealed class LocalUnsavedInputBoundaryReliabilityTests
{
    [Fact]
    public async Task HasUnsavedInputTracksObservedInputAndClearsOnDispose()
    {
        await using var context = new PageInteractionTestContext();
        var boundary = context.Render<LocalUnsavedInputBoundary>(parameters => parameters
            .Add(component => component.ChildContent, "<input id='boundary-input' />"));

        Assert.False(boundary.Instance.HasUnsavedInput);
        boundary.Find("div").Input("dirty");
        Assert.True(boundary.Instance.HasUnsavedInput);
        Assert.True(context.UnsavedWork.HasLocalEditorInput);

        await context.DisposeComponentsAsync();
        Assert.False(context.UnsavedWork.HasLocalEditorInput);
    }
}
