using BleHid.Core;
using Xunit;

namespace BleHid.Core.Tests;

public sealed class HostSettingsTests
{
    private const byte Grave = 0x35;
    private const byte IsoKey = 0x64;
    private const string IPadA = "7f:db:87:48:fc:5f";
    private const string IPadB = "5d:a6:e0:28:f7:36";

    [Fact]
    public void Enabled_host_gets_the_two_keys_exchanged_and_nothing_else()
    {
        var hosts = HostSelection.None.With(IPadA, "iPad", true);
        var report = HidReports.Keyboard(KeyModifiers.LeftShift, Grave, 0x04, IsoKey);

        var sent = IsoKeySwap.ReportFor(hosts, IPadA, "iPad", report);

        Assert.Equal(HidReports.Keyboard(KeyModifiers.LeftShift, IsoKey, 0x04, Grave), sent);
        Assert.Equal(HidReports.Keyboard(KeyModifiers.LeftShift, Grave, 0x04, IsoKey), report);
    }

    [Fact]
    public void Two_hosts_with_the_same_name_are_set_separately()
    {
        var hosts = HostSelection.None.With(IPadA, "iPad", true);
        var keyboard = HidReports.Keyboard(KeyModifiers.None, Grave);
        var mouse = HidReports.Mouse(MouseButtons.None, 0, 0, 3);

        Assert.True(hosts.IsEnabledFor(IPadA, "iPad"));
        Assert.Same(keyboard, IsoKeySwap.ReportFor(hosts, IPadB, "iPad", keyboard));
        Assert.Same(mouse, ReverseScroll.ReportFor(hosts, IPadB, "iPad", mouse));
    }

    [Fact]
    public void A_name_written_by_hand_matches_any_host_with_that_name_until_one_is_turned_off()
    {
        var hosts = HostSelection.Parse("""{ "Hosts": ["Ana's iPad"] }""");

        Assert.True(hosts.IsEnabledFor(IPadA, "ana's ipad"));
        Assert.True(hosts.IsEnabledFor(IPadB, "Ana's iPad"));

        var off = hosts.With(IPadA, "Ana's iPad", false);
        Assert.False(off.IsEnabledFor(IPadA, "Ana's iPad"));
        Assert.True(off.IsEmpty);
    }

    [Fact]
    public void A_modifier_byte_equal_to_a_swapped_usage_is_left_alone()
    {
        // 0x64 is RightAlt|RightControl|LeftAlt in the modifier byte.
        var report = HidReports.Keyboard((KeyModifiers)IsoKey);

        Assert.Equal(report, IsoKeySwap.ReportFor(HostSelection.None.With(IPadA, "iPad", true), IPadA, "iPad", report));
        Assert.False(IsoKeySwap.ContainsSwappedKey(report));
    }

    [Theory]
    [InlineData(3, -3)]
    [InlineData(-127, 127)]
    public void Enabled_host_gets_the_wheel_reversed_and_nothing_else(int wheel, int expected)
    {
        var hosts = HostSelection.None.With("79:4F:AD:95:0B:7C", "iPhone", true);
        var report = HidReports.Mouse(MouseButtons.Left, -5, 300, wheel);

        var sent = ReverseScroll.ReportFor(hosts, "79:4f:ad:95:0b:7c", "iPhone", report);

        Assert.Equal(HidReports.Mouse(MouseButtons.Left, -5, 300, expected), sent);
        Assert.Equal(HidReports.Mouse(MouseButtons.Left, -5, 300, wheel), report);
    }

    [Fact]
    public void A_report_without_scrolling_is_sent_as_is()
    {
        var report = HidReports.Mouse(MouseButtons.None, 10, 10, 0);

        Assert.Same(report, ReverseScroll.ReportFor(HostSelection.None.With(IPadA, "iPad", true), IPadA, "iPad", report));
    }

    [Fact]
    public void Saved_hosts_load_back_with_address_and_name_and_can_be_turned_off()
    {
        var path = Path.Combine(Path.GetTempPath(), $"blehid-hosts-{Guid.NewGuid():N}.json");
        try
        {
            Assert.True(HostSelection.Load(path).With(IPadA, "iPad", true).With(IPadB, "iPad", true).TrySave(path, out _));
            Assert.Contains(IPadA, File.ReadAllText(path));
            var loaded = HostSelection.Load(path);
            Assert.True(loaded.IsEnabledFor(IPadA, null));
            Assert.True(loaded.IsEnabledFor(IPadB, "iPad"));

            Assert.True(loaded.With(IPadA, "iPad", false).TrySave(path, out _));
            Assert.False(HostSelection.Load(path).IsEnabledFor(IPadA, "iPad"));
            Assert.True(HostSelection.Load(path).IsEnabledFor(IPadB, "iPad"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_name_written_by_hand_survives_saving_another_host()
    {
        var path = Path.Combine(Path.GetTempPath(), $"blehid-hosts-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """{ "Hosts": ["Abhishek's S24 FE"] }""");

            Assert.True(HostSelection.Load(path).With(IPadA, "iPad", true).TrySave(path, out var error), error);

            var saved = File.ReadAllText(path);
            Assert.Contains("Abhishek's S24 FE", saved);
            var loaded = HostSelection.Load(path);
            Assert.True(loaded.IsEnabledFor("7c:fb:66:f6:6c:1b", "Abhishek's S24 FE"));
            Assert.True(loaded.IsEnabledFor(IPadA, "iPad"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Addresses_in_any_spelling_match_and_unreadable_ones_are_skipped_with_a_warning()
    {
        var hosts = HostSelection.Parse("""
            { "hosts": [ { "address": "7F-DB-87-48-FC-5F" }, { "Address": "not an address", "Name": "iPad" } ] }
            """);

        Assert.True(hosts.IsEnabledFor(IPadA, null));
        Assert.False(hosts.IsEnabledFor(IPadB, "iPad"));
        Assert.NotNull(hosts.Warning);
    }

    [Theory]
    [InlineData("""{ "Hosts": [ { "Address": 123 } ] }""")]
    [InlineData("""{ "Hosts": [ { "Address": "7f:db:87:48:fc:5f", "Name": ["iPad"] } ] }""")]
    [InlineData("""{ "Hosts": [ { "Address": "7f:db:87:48:fc:5f", "address": "5d:a6:e0:28:f7:36" } ] }""")]
    public void A_wrongly_typed_or_repeated_value_is_reported_instead_of_thrown(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), $"blehid-hosts-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, json);
            var loaded = HostSelection.Load(path);

            Assert.True(loaded.IsEmpty);
            Assert.NotNull(loaded.Warning);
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
            var loaded = HostSelection.Load(path);

            Assert.True(loaded.IsEmpty);
            Assert.NotNull(loaded.Warning);
        }
        finally
        {
            File.Delete(path);
        }
    }
}