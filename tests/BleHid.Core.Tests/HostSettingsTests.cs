using BleHid.Core;
using Xunit;

namespace BleHid.Core.Tests;

public sealed class HostSettingsTests
{
    private const byte Grave = 0x35;
    private const byte IsoKey = 0x64;

    [Fact]
    public void Enabled_host_gets_the_two_keys_exchanged_and_nothing_else()
    {
        var hosts = HostNameSet.None.With("Ana's iPad", true);
        var report = HidReports.Keyboard(KeyModifiers.LeftShift, Grave, 0x04, IsoKey);

        var sent = IsoKeySwap.ReportFor(hosts, "ana's ipad", report);

        Assert.Equal(HidReports.Keyboard(KeyModifiers.LeftShift, IsoKey, 0x04, Grave), sent);
        Assert.Equal(HidReports.Keyboard(KeyModifiers.LeftShift, Grave, 0x04, IsoKey), report);
    }

    [Theory]
    [InlineData("Ana's Mac")]
    [InlineData(null)]
    public void Other_hosts_get_the_report_unchanged(string? hostName)
    {
        var hosts = HostNameSet.None.With("Ana's iPad", true);
        var keyboard = HidReports.Keyboard(KeyModifiers.None, Grave);
        var mouse = HidReports.Mouse(MouseButtons.None, 0, 0, 3);

        Assert.Same(keyboard, IsoKeySwap.ReportFor(hosts, hostName, keyboard));
        Assert.Same(mouse, ReverseScroll.ReportFor(hosts, hostName, mouse));
    }

    [Fact]
    public void A_modifier_byte_equal_to_a_swapped_usage_is_left_alone()
    {
        // 0x64 is RightAlt|RightControl|LeftAlt in the modifier byte.
        var report = HidReports.Keyboard((KeyModifiers)IsoKey);

        Assert.Equal(report, IsoKeySwap.ReportFor(HostNameSet.None.With("iPad", true), "iPad", report));
        Assert.False(IsoKeySwap.ContainsSwappedKey(report));
    }

    [Theory]
    [InlineData(3, -3)]
    [InlineData(-127, 127)]
    public void Enabled_host_gets_the_wheel_reversed_and_nothing_else(int wheel, int expected)
    {
        var hosts = HostNameSet.None.With("iPhone", true);
        var report = HidReports.Mouse(MouseButtons.Left, -5, 300, wheel);

        var sent = ReverseScroll.ReportFor(hosts, "IPHONE", report);

        Assert.Equal(HidReports.Mouse(MouseButtons.Left, -5, 300, expected), sent);
        Assert.Equal(HidReports.Mouse(MouseButtons.Left, -5, 300, wheel), report);
    }

    [Fact]
    public void A_report_without_scrolling_is_sent_as_is()
    {
        var report = HidReports.Mouse(MouseButtons.None, 10, 10, 0);

        Assert.Same(report, ReverseScroll.ReportFor(HostNameSet.None.With("iPhone", true), "iPhone", report));
    }

    [Fact]
    public void Saved_hosts_load_back_and_can_be_turned_off()
    {
        var path = Path.Combine(Path.GetTempPath(), $"blehid-hosts-{Guid.NewGuid():N}.json");
        try
        {
            Assert.True(HostNameSet.Load(path).With("Ana's iPad", true).With("iPhone", true).TrySave(path, out _));
            var loaded = HostNameSet.Load(path);
            Assert.True(loaded.IsEnabledFor("Ana's iPad"));
            Assert.True(loaded.IsEnabledFor("IPHONE"));

            Assert.True(loaded.With("iphone", false).TrySave(path, out _));
            Assert.False(HostNameSet.Load(path).IsEnabledFor("iPhone"));
            Assert.True(HostNameSet.Load(path).IsEnabledFor("Ana's iPad"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void An_unreadable_file_enables_nothing_and_says_why()
    {
        var path = Path.Combine(Path.GetTempPath(), $"blehid-hosts-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{ not json");
            var loaded = HostNameSet.Load(path);

            Assert.Empty(loaded.Hosts);
            Assert.NotNull(loaded.Warning);
        }
        finally
        {
            File.Delete(path);
        }
    }
}