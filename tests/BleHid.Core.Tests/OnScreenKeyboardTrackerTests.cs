using BleHid.Core;
using Xunit;

namespace BleHid.Core.Tests;

public sealed class OnScreenKeyboardTrackerTests
{
    private const string IPad = "BluetoothLE#BluetoothLE14:4f:8a:10:83:02-5d:a6:e0:28:f7:36";
    private const string IPhone = "BluetoothLE#BluetoothLE14:4f:8a:10:83:02-79:4f:ad:95:0b:7c";
    private const string Phone = "BluetoothLE#BluetoothLE14:4f:8a:10:83:02-7c:fb:66:f6:6c:1b";

    private static bool Apple(string host) => host is IPad or IPhone;

    [Fact]
    public void Leaving_shows_the_keyboard_and_returning_hides_it()
    {
        var tracker = new OnScreenKeyboardTracker();

        Assert.Equal([IPad], tracker.OnTargetChanged(IPad, null, Apple));
        Assert.True(tracker.IsShown(IPad));

        Assert.Equal([IPad], tracker.OnTargetChanged(null, IPad, Apple));
        Assert.False(tracker.IsShown(IPad));
    }

    [Fact]
    public void Switching_between_two_apple_devices_shows_one_and_hides_the_other()
    {
        var tracker = new OnScreenKeyboardTracker();
        tracker.OnTargetChanged(IPhone, IPad, Apple);

        Assert.Equal([IPad, IPhone], tracker.OnTargetChanged(IPad, IPhone, Apple));
        Assert.True(tracker.IsShown(IPad));
        Assert.False(tracker.IsShown(IPhone));
    }

    [Fact]
    public void A_device_without_the_setting_gets_nothing()
    {
        var tracker = new OnScreenKeyboardTracker();

        Assert.Empty(tracker.OnTargetChanged(Phone, null, Apple));
        Assert.Empty(tracker.OnTargetChanged(null, Phone, Apple));
    }

    [Fact]
    public void Staying_on_the_same_host_sends_nothing()
    {
        Assert.Empty(new OnScreenKeyboardTracker().OnTargetChanged(IPad, IPad, Apple));
    }

    [Fact]
    public void Returning_hides_a_keyboard_bleHid_showed_even_after_the_setting_was_turned_off()
    {
        var tracker = new OnScreenKeyboardTracker();
        tracker.OnTargetChanged(IPad, null, Apple);

        Assert.Equal([IPad], tracker.OnTargetChanged(null, IPad, _ => false));
    }

    [Fact]
    public void A_disconnect_forgets_the_host()
    {
        var tracker = new OnScreenKeyboardTracker();
        tracker.OnTargetChanged(IPad, null, Apple);

        tracker.Forget(IPad);

        Assert.False(tracker.IsShown(IPad));
        Assert.Empty(tracker.OnTargetChanged(null, IPad, Apple));
    }
}
