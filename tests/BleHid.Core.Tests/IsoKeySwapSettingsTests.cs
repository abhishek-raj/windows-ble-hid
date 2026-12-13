using BleHid.Core;
using Xunit;

namespace BleHid.Core.Tests;

public sealed class IsoKeySwapSettingsTests
{
    private const byte Grave = 0x35;
    private const byte IsoKey = 0x64;

    [Fact]
    public void Enabled_host_gets_the_two_keys_exchanged_and_nothing_else()
    {
        var settings = IsoKeySwapSettings.None.With("Ana's iPad", true);
        var report = HidReports.Keyboard(KeyModifiers.LeftShift, Grave, 0x04, IsoKey);

        var sent = settings.ReportFor("ana's ipad", report);

        Assert.Equal(HidReports.Keyboard(KeyModifiers.LeftShift, IsoKey, 0x04, Grave), sent);
        Assert.Equal(HidReports.Keyboard(KeyModifiers.LeftShift, Grave, 0x04, IsoKey), report);
    }

    [Theory]
    [InlineData("Ana's Mac")]
    [InlineData(null)]
    public void Other_hosts_get_the_report_unchanged(string? hostName)
    {
        var settings = IsoKeySwapSettings.None.With("Ana's iPad", true);
        var report = HidReports.Keyboard(KeyModifiers.None, Grave);

        Assert.Same(report, settings.ReportFor(hostName, report));
    }

    [Fact]
    public void A_modifier_byte_equal_to_a_swapped_usage_is_left_alone()
    {
        // 0x64 is RightAlt|RightControl|LeftAlt in the modifier byte.
        var report = HidReports.Keyboard((KeyModifiers)IsoKey);

        Assert.Equal(report, IsoKeySwapSettings.None.With("iPad", true).ReportFor("iPad", report));
        Assert.False(IsoKeySwapSettings.ContainsSwappedKey(report));
    }

    [Fact]
    public void Saved_hosts_load_back_and_can_be_turned_off()
    {
        var path = Path.Combine(Path.GetTempPath(), $"blehid-iso-{Guid.NewGuid():N}.json");
        try
        {
            Assert.True(IsoKeySwapSettings.Load(path).With("Ana's iPad", true).With("iPhone", true).TrySave(path, out _));
            var loaded = IsoKeySwapSettings.Load(path);
            Assert.True(loaded.IsEnabledFor("Ana's iPad"));
            Assert.True(loaded.IsEnabledFor("IPHONE"));

            Assert.True(loaded.With("iphone", false).TrySave(path, out _));
            Assert.False(IsoKeySwapSettings.Load(path).IsEnabledFor("iPhone"));
            Assert.True(IsoKeySwapSettings.Load(path).IsEnabledFor("Ana's iPad"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void An_unreadable_file_swaps_nothing_and_says_why()
    {
        var path = Path.Combine(Path.GetTempPath(), $"blehid-iso-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{ not json");
            var loaded = IsoKeySwapSettings.Load(path);

            Assert.Empty(loaded.Hosts);
            Assert.NotNull(loaded.Warning);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
