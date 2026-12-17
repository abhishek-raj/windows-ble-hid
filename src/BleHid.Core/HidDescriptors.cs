namespace BleHid.Core;

/// <summary>Bluetooth SIG UUIDs and the composite HID report descriptor.</summary>
public static class HidDescriptors
{
    public static Guid Uuid16(ushort id) => new($"0000{id:x4}-0000-1000-8000-00805f9b34fb");

    public static readonly Guid HidService        = Uuid16(0x1812);
    public static readonly Guid HidInformation    = Uuid16(0x2A4A);
    public static readonly Guid ReportMap         = Uuid16(0x2A4B);
    public static readonly Guid HidControlPoint   = Uuid16(0x2A4C);
    public static readonly Guid Report            = Uuid16(0x2A4D);
    public static readonly Guid ProtocolMode      = Uuid16(0x2A4E);
    public static readonly Guid ReportReference   = Uuid16(0x2908);
    public static readonly Guid BatteryService    = Uuid16(0x180F);
    public static readonly Guid BatteryLevel      = Uuid16(0x2A19);

    public const byte KeyboardReportId = 1;
    public const byte MouseReportId    = 2;
    public const byte ConsumerReportId = 3;

    public const byte ReportTypeInput  = 1;
    public const byte ReportTypeOutput = 2;

    /// <summary>Caps Lock is bit 1 of the LED output report (Num Lock is bit 0).</summary>
    public const byte LedCapsLock = 0x02;

    /// <summary>Mask of the LED bits this app tracks, so unknown lamps are ignored.</summary>
    public const byte LedTrackedMask = 0x03;

    /// <summary>bcdHID 1.11, country code 0, flags = RemoteWake | NormallyConnectable.</summary>
    public static readonly byte[] HidInformationValue = [0x11, 0x01, 0x00, 0x03];

    /// <summary>Composite descriptor: keyboard on report ID 1, mouse on 2, consumer control on 3.</summary>
    public static readonly byte[] ReportMapValue =
    [
        // ---- Keyboard (Report ID 1) ----
        0x05, 0x01,       // Usage Page (Generic Desktop)
        0x09, 0x06,       // Usage (Keyboard)
        0xA1, 0x01,       // Collection (Application)
        0x85, KeyboardReportId,
        0x05, 0x07,       //   Usage Page (Keyboard/Keypad)
        0x19, 0xE0,       //   Usage Minimum (LeftControl)
        0x29, 0xE7,       //   Usage Maximum (RightGUI)
        0x15, 0x00,       //   Logical Minimum (0)
        0x25, 0x01,       //   Logical Maximum (1)
        0x75, 0x01,       //   Report Size (1)
        0x95, 0x08,       //   Report Count (8)
        0x81, 0x02,       //   Input (Data,Var,Abs)  - modifier byte
        0x95, 0x01,       //   Report Count (1)
        0x75, 0x08,       //   Report Size (8)
        0x81, 0x01,       //   Input (Const)         - reserved byte
        // LED output report. The host writes this to drive the lock lamps, which makes it the
        // only channel on a standard HID keyboard that carries information back to us.
        // Position matters: the boot-keyboard descriptor every host is written against puts the
        // LED block here, between the reserved byte and the key array. Declaring it after the
        // key array is legal but unusual, and the Android reference phone then wrote alternating
        // lock states roughly twice a second.
        0x15, 0x00,       //   Logical Minimum (0)
        0x25, 0x01,       //   Logical Maximum (1)
        0x95, 0x05,       //   Report Count (5)
        0x75, 0x01,       //   Report Size (1)
        0x05, 0x08,       //   Usage Page (LEDs)
        0x19, 0x01,       //   Usage Minimum (Num Lock)
        0x29, 0x05,       //   Usage Maximum (Kana)
        0x91, 0x02,       //   Output (Data,Var,Abs) - 5 LED bits
        0x95, 0x01,       //   Report Count (1)
        0x75, 0x03,       //   Report Size (3)
        0x91, 0x01,       //   Output (Const)        - pad to a whole byte
        0x95, 0x06,       //   Report Count (6)
        0x75, 0x08,       //   Report Size (8)
        0x15, 0x00,       //   Logical Minimum (0)
        0x25, 0x65,       //   Logical Maximum (101)
        0x05, 0x07,       //   Usage Page (Keyboard/Keypad)
        0x19, 0x00,       //   Usage Minimum (0)
        0x29, 0x65,       //   Usage Maximum (101)
        0x81, 0x00,       //   Input (Data,Array)    - 6 key slots
        0xC0,             // End Collection

        // ---- Mouse (Report ID 2) ----
        0x05, 0x01,       // Usage Page (Generic Desktop)
        0x09, 0x02,       // Usage (Mouse)
        0xA1, 0x01,       // Collection (Application)
        0x85, MouseReportId,
        0x09, 0x01,       //   Usage (Pointer)
        0xA1, 0x00,       //   Collection (Physical)
        0x05, 0x09,       //     Usage Page (Button)
        0x19, 0x01,       //     Usage Minimum (1)
        0x29, 0x03,       //     Usage Maximum (3)
        0x15, 0x00,       //     Logical Minimum (0)
        0x25, 0x01,       //     Logical Maximum (1)
        0x95, 0x03,       //     Report Count (3)
        0x75, 0x01,       //     Report Size (1)
        0x81, 0x02,       //     Input (Data,Var,Abs) - buttons
        0x95, 0x01,       //     Report Count (1)
        0x75, 0x05,       //     Report Size (5)
        0x81, 0x01,       //     Input (Const)        - padding
        0x05, 0x01,       //     Usage Page (Generic Desktop)
        0x09, 0x30,       //     Usage (X)
        0x09, 0x31,       //     Usage (Y)
        0x16, 0x01, 0x80, //     Logical Minimum (-32767)
        0x26, 0xFF, 0x7F, //     Logical Maximum (32767)
        0x75, 0x10,       //     Report Size (16)
        0x95, 0x02,       //     Report Count (2)
        0x81, 0x06,       //     Input (Data,Var,Rel) - dx, dy
        0x09, 0x38,       //     Usage (Wheel)
        0x15, 0x81,       //     Logical Minimum (-127)
        0x25, 0x7F,       //     Logical Maximum (127)
        0x75, 0x08,       //     Report Size (8)
        0x95, 0x01,       //     Report Count (1)
        0x81, 0x06,       //     Input (Data,Var,Rel) - wheel
        0xC0,             //   End Collection
        0xC0,             // End Collection

        // ---- Consumer control (Report ID 3) ----
        // One 16-bit usage at a time, which covers Eject (it toggles the iOS on-screen keyboard)
        // and leaves room for media keys. Adding it changes the report map, so hosts that cached
        // the old one see it only after forgetting and pairing again.
        0x05, 0x0C,       // Usage Page (Consumer)
        0x09, 0x01,       // Usage (Consumer Control)
        0xA1, 0x01,       // Collection (Application)
        0x85, ConsumerReportId,
        0x15, 0x00,       //   Logical Minimum (0)
        0x26, 0xFF, 0x03, //   Logical Maximum (1023)
        0x19, 0x00,       //   Usage Minimum (0)
        0x2A, 0xFF, 0x03, //   Usage Maximum (1023)
        0x75, 0x10,       //   Report Size (16)
        0x95, 0x01,       //   Report Count (1)
        0x81, 0x00,       //   Input (Data,Array,Abs)
        0xC0              // End Collection
    ];
}
