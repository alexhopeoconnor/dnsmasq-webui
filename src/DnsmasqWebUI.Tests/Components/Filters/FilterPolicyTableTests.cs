using Bunit;
using DnsmasqWebUI.Components.Filters;
using DnsmasqWebUI.Models.Filters;

namespace DnsmasqWebUI.Tests.Components.Filters;

public sealed class FilterPolicyTableTests : BunitContext
{
    [Fact]
    public void Renders_rows_from_different_options_with_the_same_occurrence_id()
    {
        var rows = new[]
        {
            Row("server:0", "baseline:0", FilterPolicyKind.Server),
            Row("local:0", "baseline:0", FilterPolicyKind.Local)
        };

        var cut = Render<FilterPolicyTable>(parameters => parameters
            .Add(component => component.Items, rows));

        Assert.Equal(2, cut.FindAll("tbody tr").Count);
    }

    private static FilterPolicyRow Row(string id, string occurrenceId, FilterPolicyKind kind) => new(
        id,
        occurrenceId,
        FilterPolicyCategory.SplitDns,
        kind,
        kind.ToString(),
        "test rule",
        "test-value",
        IsEditable: true,
        IsActive: true,
        Source: null,
        SourcePath: null,
        SourceLabel: null,
        IsDraftOnly: false,
        Facets: new Dictionary<string, string>());
}
