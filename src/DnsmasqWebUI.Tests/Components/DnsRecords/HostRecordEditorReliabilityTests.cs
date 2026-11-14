using Bunit;
using DnsmasqWebUI.Components.DnsRecords.Editors;
using DnsmasqWebUI.Models.DnsRecords;
using Microsoft.AspNetCore.Components;

namespace DnsmasqWebUI.Tests.Components.DnsRecords.Reliability;

public sealed class HostRecordEditorReliabilityTests
{
    [Fact]
    public void EveryHostRecordInputHasAnAssociatedLabel()
    {
        using var context = new BunitContext();
        var editor = context.Render<HostRecordEditor>();

        var inputs = editor.FindAll("input");
        Assert.Equal(4, inputs.Count);
        foreach (var input in inputs)
        {
            var id = input.GetAttribute("id");
            Assert.False(string.IsNullOrWhiteSpace(id), $"Input has no id: {input.OuterHtml}");
            var label = editor.FindAll("label")
                .SingleOrDefault(candidate => candidate.GetAttribute("for") == id);
            Assert.NotNull(label);
            Assert.False(string.IsNullOrWhiteSpace(label!.TextContent));
        }
    }

    [Theory]
    [InlineData(0, "", "owner")]
    [InlineData(1, "999.3.2.1", "IPv4")]
    [InlineData(1, "127.1", "IPv4")]
    [InlineData(1, "2001:db8::1", "IPv4")]
    [InlineData(2, "192.0.2.1", "IPv6")]
    [InlineData(3, "0", "TTL")]
    public void InvalidHostRecordInputDoesNotSaveAndAssociatesTheError(
        int fieldIndex,
        string value,
        string errorKeyword)
    {
        using var context = new BunitContext();
        var saved = new List<DnsRecordEditorResult>();
        var editor = context.Render<HostRecordEditor>(parameters => parameters
            .Add(component => component.OnSave,
                EventCallback.Factory.Create<DnsRecordEditorResult>(this, saved.Add)));

        if (fieldIndex != 0)
            editor.FindAll("input")[0].Input("host.example");
        editor.FindAll("input")[fieldIndex].Input(value);
        Button(editor, "Save").Click();

        Assert.Empty(saved);
        var invalidField = editor.FindAll("input")[fieldIndex];
        Assert.Equal("true", invalidField.GetAttribute("aria-invalid"));
        var describedBy = invalidField.GetAttribute("aria-describedby");
        Assert.False(string.IsNullOrWhiteSpace(describedBy));

        var alert = editor.Find($"[id='{describedBy}']");
        Assert.Equal("alert", alert.GetAttribute("role"));
        Assert.Contains(errorKeyword, alert.TextContent, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EmptyAddressesAreOptionalAndSave()
    {
        using var context = new BunitContext();
        var saved = new List<DnsRecordEditorResult>();
        var editor = context.Render<HostRecordEditor>(parameters => parameters
            .Add(component => component.OnSave,
                EventCallback.Factory.Create<DnsRecordEditorResult>(this, saved.Add)));

        editor.FindAll("input")[0].Input("host.example");
        Button(editor, "Save").Click();

        var result = Assert.Single(saved);
        var payload = Assert.IsType<HostRecordPayload>(result.Row.Payload);
        Assert.Equal(["host.example"], payload.Owners);
        Assert.Null(payload.IPv4);
        Assert.Null(payload.IPv6);
        Assert.Null(payload.Ttl);
    }

    [Fact]
    public void ValidIpv4AndIpv6RemainInTheirOwnFields()
    {
        using var context = new BunitContext();
        var saved = new List<DnsRecordEditorResult>();
        var editor = context.Render<HostRecordEditor>(parameters => parameters
            .Add(component => component.OnSave,
                EventCallback.Factory.Create<DnsRecordEditorResult>(this, saved.Add)));

        editor.FindAll("input")[0].Input("host.example");
        editor.FindAll("input")[1].Input("192.0.2.53");
        editor.FindAll("input")[2].Input("2001:db8::53");
        editor.FindAll("input")[3].Input("300");
        Button(editor, "Save").Click();

        var result = Assert.Single(saved);
        var payload = Assert.IsType<HostRecordPayload>(result.Row.Payload);
        Assert.Equal("192.0.2.53", payload.IPv4);
        Assert.Equal("2001:db8::53", payload.IPv6);
        Assert.Equal(300, payload.Ttl);
    }

    private static AngleSharp.Dom.IElement Button<T>(IRenderedComponent<T> editor, string text)
        where T : IComponent =>
        editor.FindAll("button").Single(button => button.TextContent.Trim() == text);
}
