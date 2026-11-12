using Bunit;
using DnsmasqWebUI.Components.EffectiveConfig;
using DnsmasqWebUI.Components.EffectiveConfig.CustomDisplays;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Rendering.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Validation.Abstractions;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig.Abstractions;
using DnsmasqWebUI.Tests.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace DnsmasqWebUI.Tests.Components.EffectiveConfig;

public sealed class GenericEditorUnsavedWorkTests
{
    [Fact]
    public async Task InvalidScalarInputRemainsProtectedUntilExplicitCancel()
    {
        await using var context = new PageInteractionTestContext();
        context.Services.AddSingleton<IEffectiveConfigRenderFragmentRegistry, DefaultFragments>();
        var descriptor = new EffectiveConfigFieldDescriptor(
            "dns-records", "mx-target", false, null, _ => "original.example", null, null,
            value => Equals(value, "invalid") ? "Invalid value" : null);
        var component = context.Render<EffectiveConfigFieldDisplay>(parameters => parameters
            .Add(p => p.Descriptor, descriptor).Add(p => p.FieldKey, "dns-records:mx-target")
            .Add(p => p.IsEditMode, true).Add(p => p.IsActive, true)
            .AddCascadingValue(EffectiveConfigDisplayMode.Edit)
            .AddCascadingValue<IEffectiveConfigEditSession>(context.Session));

        component.Find("input").Input("invalid");
        component.Find("input").FocusOut();
        Assert.True(context.UnsavedWork.HasLocalEditorInput);
        Assert.Empty(context.Session.Draft.PendingChanges);

        component.Find("[aria-label='Cancel edit']").Click();
        Assert.False(context.UnsavedWork.HasLocalEditorInput);
        await context.DisposeComponentsAsync();
        Assert.False(context.UnsavedWork.HasAnyUnsavedWork);
    }

    [Fact]
    public async Task GenericListInvalidInputRemainsProtectedAndCancelClearsIt()
    {
        await using var context = new PageInteractionTestContext();
        var component = context.Render<EffectiveConfigMultiValueListEditor>(parameters => parameters
            .Add(p => p.OptionName, "server").Add(p => p.IsEditMode, true)
            .Add(p => p.Validator, new RejectValues()));

        component.Find("input").Input("unfinished");
        component.Find("[aria-label='Add']").Click();
        Assert.True(context.UnsavedWork.HasLocalEditorInput);
        component.Find("[aria-label='Cancel']").Click();
        Assert.False(context.UnsavedWork.HasLocalEditorInput);
    }

    [Fact]
    public async Task DomainListUncommittedInputClearsItsRegistrationOnNavigation()
    {
        await using var context = new PageInteractionTestContext();
        var component = context.Render<DomainEffectiveConfigListEditor>(parameters => parameters.Add(p => p.IsEditMode, true));
        component.Find("input[type='text'],input:not([type])").Input("example.test");
        Assert.True(context.UnsavedWork.HasLocalEditorInput);

        await context.DisposeComponentsAsync();

        Assert.False(context.UnsavedWork.HasLocalEditorInput);
    }

    private sealed class RejectValues : IMultiValueOptionValidator
    {
        public string? ValidateItem(string normalized, IReadOnlyList<string> current, int? editIndex = null) => "Invalid test value";
    }

    private sealed class DefaultFragments : IEffectiveConfigRenderFragmentRegistry
    {
        public RenderFragment<EffectiveConfigFieldDescriptor>? BuildFieldComponentFragment(string sectionId, string optionName) => null;
        public RenderFragment<EffectiveConfigFieldDescriptor>? BuildFieldComponentFragment(string sectionId, string optionName, EventCallback<object?> onValueChanged) => null;
        public EffectiveConfigDescriptorFactory? GetDescriptorFactory(string sectionId, string optionName) => null;
        public RenderFragment<EffectiveConfigMultiDisplayContext>? BuildMultiFieldComponentFragment(string sectionId, string optionName, EventCallback<IReadOnlyList<string>> onValuesChanged) => null;
        public EffectiveConfigMultiDescriptorFactory? GetMultiDescriptorFactory(string sectionId, string optionName) => null;
    }
}
