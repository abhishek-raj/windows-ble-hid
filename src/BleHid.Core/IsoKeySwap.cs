namespace BleHid.Core;

/// <summary>
/// Apple devices map the key below Esc and the key beside left Shift the way Apple's own ISO
/// keyboards send them, which is the reverse of PC keyboards: on German, ^ and &lt; trade places.
/// It depends on the host's layout, not just its maker, so it is a per-host choice.
/// </summary>
public static class IsoKeySwap
{
    /// <summary>The key below Esc on PC keyboards: ` on US, ^ on German.</summary>
    public const byte GraveUsage = 0x35;

    /// <summary>The ISO key beside left Shift: &lt; on German, \ on UK.</summary>
    public const byte NonUsBackslashUsage = 0x64;

    /// <summary>The keyboard report this host should receive: a copy with the two keys exchanged, or the original.</summary>
    public static byte[] ReportFor(HostSelection hosts, string? address, string? hostName, byte[] report) =>
        hosts.IsEnabledFor(address, hostName) ? Swap(report) : report;

    /// <summary>Exchanges the two key usages in a keyboard report; modifiers are untouched.</summary>
    internal static byte[] Swap(byte[] report)
    {
        var swapped = (byte[])report.Clone();
        for (var i = 2; i < swapped.Length; i++)
        {
            swapped[i] = swapped[i] switch
            {
                GraveUsage => NonUsBackslashUsage,
                NonUsBackslashUsage => GraveUsage,
                var usage => usage
            };
        }
        return swapped;
    }

    internal static bool ContainsSwappedKey(byte[] report)
    {
        for (var i = 2; i < report.Length; i++)
            if (report[i] is GraveUsage or NonUsBackslashUsage) return true;
        return false;
    }
}
