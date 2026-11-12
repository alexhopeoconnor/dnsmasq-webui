using Bunit;
using DnsmasqWebUI.Components.Dhcp;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Abstractions;
using DnsmasqWebUI.Models.Dnsmasq;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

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

    private static AngleSharp.Dom.IElement Button<T>(IRenderedComponent<T> component, string text) where T : IComponent =>
        component.FindAll("button").Single(button => button.TextContent.Trim() == text);

    private sealed class DhcpDescriptors : IEffectiveConfigDescriptorProvider
    {
        public IReadOnlyList<EffectiveConfigFieldDescriptor> GetAll(DnsmasqServiceStatus status) =>
        [
            new("dhcp", "dhcp-range", true, status, null, null, s => s!.EffectiveConfigSources!.DhcpRanges),
            new("dhcp", "dhcp-option", true, status, null, null, s => s!.EffectiveConfigSources!.DhcpOptionLines),
            new("dhcp", "dhcp-option-force", true, status, null, null, s => s!.EffectiveConfigSources!.DhcpOptionForceLines)
        ];
        public EffectiveConfigFieldDescriptor? Resolve(DnsmasqServiceStatus status, EffectiveConfigFieldRef field) =>
            GetAll(status).FirstOrDefault(descriptor => descriptor.OptionName == field.OptionName);
        public IReadOnlyDictionary<string, IReadOnlyList<EffectiveConfigFieldDescriptor>> GetBySection(
            DnsmasqServiceStatus status, IReadOnlyList<EffectiveConfigSectionView> views) =>
            new Dictionary<string, IReadOnlyList<EffectiveConfigFieldDescriptor>> { ["dhcp"] = GetAll(status) };
    }
}
