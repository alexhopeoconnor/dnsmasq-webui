using DnsmasqWebUI.Infrastructure.Serialization.Parsers.DnsmasqConfig;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;
using DnsmasqWebUI.Models.Hosts;

namespace DnsmasqWebUI.Tests.Services.EffectiveConfig;

public class ManagedHostsDocumentComparerTests
{
    [Fact]
    public void SaveConflictDetector_UsesCanonicalComparisonOnFreshDiskRead()
    {
        var path = Path.Combine(Path.GetTempPath(), $"managed-hosts-document-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(path, "192.0.2.1    one\n");
            var old = new HostEntry
            {
                Id = "original-id",
                LineNumber = 1,
                Address = "192.0.2.1",
                Names = ["one"],
                RawLine = "192.0.2.1 one"
            };
            var pending = new PendingManagedHostsChange([old], [old], path);

            Assert.True(EffectiveConfigSaveConflictDetector.CheckManagedHosts(pending).IsCurrent);

            File.WriteAllText(path, "192.0.2.1 one # external note\n");
            Assert.False(EffectiveConfigSaveConflictDetector.CheckManagedHosts(pending).IsCurrent);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SaveConflictDetector_DetectsAliasOnlyExternalEditOnFreshDiskRead()
    {
        var path = Path.Combine(Path.GetTempPath(), $"managed-hosts-alias-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(path, "192.0.2.1 canonical.example alias-one\n");
            var baseline = HostsFileLineParser.ParseLine("192.0.2.1 canonical.example alias-one", 1)!;
            Assert.Equal(["canonical.example", "alias-one"], baseline.Names);
            var pending = new PendingManagedHostsChange([baseline], [baseline], path);

            Assert.True(EffectiveConfigSaveConflictDetector.CheckManagedHosts(pending).IsCurrent);

            File.WriteAllText(path, "192.0.2.1 canonical.example alias-two\n");
            Assert.False(EffectiveConfigSaveConflictDetector.CheckManagedHosts(pending).IsCurrent);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void DocumentsEqual_IgnoresIdsAndLineNumbers_AndCanonicalWhitespace()
    {
        var left = new HostEntry
        {
            Id = "192.0.2.1|one",
            LineNumber = 1,
            Address = "192.0.2.1",
            Names = ["one", "alias"],
            RawLine = "192.0.2.1    one alias"
        };
        var right = new HostEntry
        {
            Id = "different-id",
            LineNumber = 9,
            Address = "192.0.2.1",
            Names = ["one", "alias"],
            RawLine = "192.0.2.1 one alias"
        };

        Assert.True(ManagedHostsDocumentComparer.DocumentsEqual([left], [right]));
        Assert.True(ManagedHostsDocumentComparer.DocumentsEqual([], []));
    }

    [Fact]
    public void DocumentsEqual_DetectsCountAndOrderChanges()
    {
        var first = Host("one");
        var second = Host("two");

        Assert.False(ManagedHostsDocumentComparer.DocumentsEqual([first], [first, second]));
        Assert.False(ManagedHostsDocumentComparer.DocumentsEqual([first, second], [second, first]));
    }

    [Fact]
    public void DocumentsEqual_DetectsAliasInlineCommentAndFullLineCommentChanges()
    {
        var aliasesA = Host("one", "alias-a");
        var aliasesB = Host("one", "alias-b");
        var inlineA = Host("one");
        inlineA.InlineComment = "first note";
        var inlineB = Host("one");
        inlineB.InlineComment = "second note";
        var commentA = HostsFileLineParser.ParseLine("# first comment", 1)!;
        var commentB = HostsFileLineParser.ParseLine("# second comment", 1)!;

        Assert.False(ManagedHostsDocumentComparer.DocumentsEqual([aliasesA], [aliasesB]));
        Assert.False(ManagedHostsDocumentComparer.DocumentsEqual([inlineA], [inlineB]));
        Assert.False(ManagedHostsDocumentComparer.DocumentsEqual([commentA], [commentB]));
        Assert.True(ManagedHostsDocumentComparer.DocumentsEqual([commentA], [HostsFileLineParser.ParseLine("# first comment", 7)!]));
    }

    [Fact]
    public void DocumentsEqual_DetectsPassthroughRawLineChanges()
    {
        var left = HostsFileLineParser.ParseLine("garbage-with-no-space", 1)!;
        var right = HostsFileLineParser.ParseLine("other-garbage-with-no-space", 1)!;

        Assert.True(left.IsPassthrough);
        Assert.True(right.IsPassthrough);
        Assert.False(ManagedHostsDocumentComparer.DocumentsEqual([left], [right]));
        Assert.True(ManagedHostsDocumentComparer.DocumentsEqual([left], [HostsFileLineParser.ParseLine("garbage-with-no-space", 4)!]));
    }

    private static HostEntry Host(string name, params string[] aliases) => new()
    {
        Id = $"192.0.2.1|{name}",
        LineNumber = 1,
        Address = "192.0.2.1",
        Names = [name, .. aliases]
    };
}
