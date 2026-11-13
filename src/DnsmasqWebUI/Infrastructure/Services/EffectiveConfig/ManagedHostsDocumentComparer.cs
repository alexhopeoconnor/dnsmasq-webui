using DnsmasqWebUI.Infrastructure.Serialization.Parsers.DnsmasqConfig;
using DnsmasqWebUI.Models.Hosts;

namespace DnsmasqWebUI.Infrastructure.Services.EffectiveConfig;

/// <summary>
/// Compares managed Hosts documents using the exact canonical line form used for writes. Entry IDs
/// and line numbers are presentation metadata and are ignored; entry count, order, addresses,
/// aliases, inline comments, full-line comments and passthrough text remain significant.
/// </summary>
internal static class ManagedHostsDocumentComparer
{
    public static bool DocumentsEqual(
        IReadOnlyList<HostEntry> left,
        IReadOnlyList<HostEntry> right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left.Count != right.Count)
            return false;

        for (var index = 0; index < left.Count; index++)
        {
            if (!string.Equals(
                    HostsFileLineParser.ToLine(left[index]),
                    HostsFileLineParser.ToLine(right[index]),
                    StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
