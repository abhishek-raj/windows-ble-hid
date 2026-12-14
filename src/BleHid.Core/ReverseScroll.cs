namespace BleHid.Core;

/// <summary>
/// Flips the vertical wheel for hosts that scroll the other way round. iPhone has no setting
/// for it, and each host decides its own direction, so this is a per-host choice too.
/// </summary>
public static class ReverseScroll
{
    private const int WheelIndex = 5;

    /// <summary>The mouse report this host should receive: a copy with the wheel negated, or the original.</summary>
    public static byte[] ReportFor(HostSelection hosts, string? address, string? hostName, byte[] report) =>
        hosts.IsEnabledFor(address, hostName) && HasWheel(report) ? Reverse(report) : report;

    internal static bool HasWheel(byte[] report) => report.Length > WheelIndex && report[WheelIndex] != 0;

    internal static byte[] Reverse(byte[] report)
    {
        var reversed = (byte[])report.Clone();
        // HidReports clamps the wheel to -127..127, so negating it can't overflow.
        reversed[WheelIndex] = unchecked((byte)(sbyte)-(sbyte)report[WheelIndex]);
        return reversed;
    }
}