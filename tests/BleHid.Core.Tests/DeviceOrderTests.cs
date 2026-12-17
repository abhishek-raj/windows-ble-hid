using BleHid.Core;
using Xunit;

namespace BleHid.Core.Tests;

public sealed class DeviceOrderTests
{
    private static readonly HostTarget IPhone = Host("79:4f:ad:95:0b:7c", "iPhone");
    private static readonly HostTarget IPadA = Host("5d:a6:e0:28:f7:36", "iPad");
    private static readonly HostTarget IPadB = Host("7f:db:87:48:fc:5f", "iPad");
    private static readonly HostTarget Phone = Host("7c:fb:66:f6:6c:1b", "Abhishek's S24 FE");

    private static HostTarget Host(string address, string? name) =>
        new($"BluetoothLE#BluetoothLE14:4f:8a:10:83:02-{address}", address, name);

    private static string[] Names(IEnumerable<HostTarget> hosts) => hosts.Select(host => host.Address).ToArray();

    [Fact]
    public void Listed_hosts_follow_the_file_and_the_rest_keep_address_order_at_the_end()
    {
        var order = DeviceOrder.Parse("""
            { "Devices": [ { "Address": "7c:fb:66:f6:6c:1b" }, "iPhone" ] }
            """);

        var sorted = order.Sort([IPadA, Phone, IPhone, IPadB]);

        Assert.Equal(Names([Phone, IPhone, IPadA, IPadB]), Names(sorted));
    }

    [Fact]
    public void An_address_entry_wins_over_a_name_entry_for_the_same_host()
    {
        var order = DeviceOrder.Parse("""
            { "Devices": [ "iPad", { "Address": "79:4f:ad:95:0b:7c" }, { "Address": "7f:db:87:48:fc:5f", "Name": "iPad" } ] }
            """);

        Assert.Equal(Names([IPadA, IPhone, IPadB]), Names(order.Sort([IPadA, IPadB, IPhone])));
    }

    [Fact]
    public void Moving_a_host_keeps_a_disconnected_host_in_its_place()
    {
        // The iPad between them isn't connected; moving the phone up passes only the iPhone.
        var order = DeviceOrder.Parse("""
            { "Devices": [ { "Address": "79:4f:ad:95:0b:7c" }, { "Address": "5d:a6:e0:28:f7:36" }, { "Address": "7c:fb:66:f6:6c:1b" } ] }
            """);
        IReadOnlyList<HostTarget> shown = order.Sort([IPhone, Phone]);

        var moved = order.Move(shown, Phone, HostMove.Up);

        Assert.Equal(Names([Phone, IPhone]), Names(moved.Sort([IPhone, Phone])));
        Assert.Equal(["7c:fb:66:f6:6c:1b", "79:4f:ad:95:0b:7c", "5d:a6:e0:28:f7:36"], moved.Entries.Select(e => e.Address));
    }

    [Fact]
    public void The_first_move_writes_the_whole_shown_order_so_nothing_else_jumps()
    {
        IReadOnlyList<HostTarget> shown = DeviceOrder.None.Sort([IPadA, Phone, IPhone]);

        var moved = DeviceOrder.None.Move(shown, IPhone, HostMove.First);

        Assert.Equal(Names([IPhone, IPadA, Phone]), Names(moved.Sort([IPadA, Phone, IPhone])));
        Assert.Equal(3, moved.Entries.Count);
        Assert.Equal("iPhone", moved.Entries[0].Name);
    }

    [Fact]
    public void Hosts_matched_by_a_name_get_their_own_place_and_the_name_stays_for_others()
    {
        var order = DeviceOrder.Parse("""{ "Devices": [ "iPad" ] }""");
        IReadOnlyList<HostTarget> shown = order.Sort([IPadA, IPadB, Phone]);

        var moved = order.Move(shown, Phone, HostMove.Up);

        Assert.Equal(Names([IPadA, Phone, IPadB]), Names(moved.Sort([IPadA, IPadB, Phone])));
        Assert.Contains(moved.Entries, entry => entry is { Address: null, Name: "iPad" });
    }

    [Theory]
    [InlineData(HostMove.Up)]
    [InlineData(HostMove.First)]
    public void Moving_the_top_host_up_changes_nothing(HostMove move)
    {
        IReadOnlyList<HostTarget> shown = DeviceOrder.None.Sort([IPadA, Phone]);

        Assert.Same(DeviceOrder.None, DeviceOrder.None.Move(shown, IPadA, move));
    }

    [Fact]
    public void Leaving_a_host_out_of_switching_round_trips_through_the_file()
    {
        var path = Path.Combine(Path.GetTempPath(), $"blehid-order-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """{ "Devices": [ "Abhishek's S24 FE" ] }""");
            var loaded = DeviceOrder.Load(path);
            IReadOnlyList<HostTarget> shown = loaded.Sort([IPhone, Phone]);

            Assert.True(loaded.WithSwitching(shown, IPhone, false).TrySave(path, out var error), error);

            var saved = File.ReadAllText(path);
            Assert.Contains("\"Switching\": false", saved);
            Assert.Contains("\"Abhishek's S24 FE\"", saved);
            var reloaded = DeviceOrder.Load(path);
            Assert.False(reloaded.IsIncludedInSwitching(IPhone));
            Assert.True(reloaded.IsIncludedInSwitching(Phone));
            Assert.True(reloaded.IsIncludedInSwitching(IPadA));
            Assert.Equal(Names([Phone, IPhone]), Names(reloaded.Sort([IPhone, Phone])));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_name_entry_can_leave_out_every_host_with_that_name()
    {
        var order = DeviceOrder.Parse("""{ "Devices": [ { "Name": "iPad", "Switching": false } ] }""");

        Assert.False(order.IsIncludedInSwitching(IPadA));
        Assert.False(order.IsIncludedInSwitching(IPadB));
        Assert.True(order.IsIncludedInSwitching(IPhone));
    }

    [Theory]
    [InlineData(null, 1)]        // from this PC: the first included host
    [InlineData("iPhone", 1)]    // a left-out host selected directly moves on to the next included one
    [InlineData("S24", 3)]       // the next included host, passing the left-out iPad
    [InlineData("iPadB", -1)]    // after the last one, back to this PC
    [InlineData("gone", 1)]      // a selected host that disconnected starts the cycle over
    public void The_cycle_skips_hosts_left_out_of_switching(string? selected, int expected)
    {
        HostTarget[] hosts = [IPhone, Phone, IPadA, IPadB];
        var leftOut = new[] { IPhone, IPadA };
        var selectedId = selected switch
        {
            "iPhone" => IPhone.DeviceId,
            "S24" => Phone.DeviceId,
            "iPadB" => IPadB.DeviceId,
            "gone" => "BluetoothLE#gone",
            _ => null
        };

        Assert.Equal(expected, DeviceOrder.NextInCycle(hosts, selectedId, host => !leftOut.Contains(host)));
    }

    [Fact]
    public void When_every_host_is_left_out_the_cycle_stays_on_this_pc()
    {
        Assert.Equal(-1, DeviceOrder.NextInCycle([IPhone, Phone], null, _ => false));
    }

    [Theory]
    [InlineData("""{ "Devices": [ { "Address": "79:4f:ad:95:0b:7c", "Switching": "no" } ] }""")]
    [InlineData("""{ "Devices": [ { "Address": 42 } ] }""")]
    [InlineData("{ not json")]
    public void An_unreadable_entry_or_file_is_reported(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), $"blehid-order-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, json);
            var loaded = DeviceOrder.Load(path);

            Assert.Empty(loaded.Entries);
            Assert.NotNull(loaded.Warning);
            Assert.True(loaded.IsIncludedInSwitching(IPhone));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_repeated_address_keeps_its_first_place()
    {
        var order = DeviceOrder.Parse("""
            { "Devices": [ { "Address": "79:4f:ad:95:0b:7c" }, { "Address": "7c:fb:66:f6:6c:1b" }, { "Address": "79-4F-AD-95-0B-7C", "Switching": false } ] }
            """);

        Assert.Equal(2, order.Entries.Count);
        Assert.True(order.IsIncludedInSwitching(IPhone));
        Assert.Equal(Names([IPhone, Phone]), Names(order.Sort([Phone, IPhone])));
    }
}
