namespace BleHid.Core;

/// <summary>
/// One home for everything the CLI and the app write, so the two never disagree about where
/// a user's logs are.
/// </summary>
public static class AppPaths
{
    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BleHid");

    public static string Logs { get; } = Path.Combine(Root, "logs");

    /// <summary>Returns the full path, having created the directory it lives in.</summary>
    public static string InLogs(string fileName)
    {
        Directory.CreateDirectory(Logs);
        return Path.Combine(Logs, fileName);
    }

    public static string InRoot(string fileName)
    {
        Directory.CreateDirectory(Root);
        return Path.Combine(Root, fileName);
    }

    /// <summary>Path of the pointer switch gesture configuration file.</summary>
    public static string SwitchGestureConfig => InRoot("switch-gesture.json");

    /// <summary>Path of the global shortcuts configuration file.</summary>
    public static string ShortcutsConfig => InRoot("shortcuts.json");

    /// <summary>Hosts that get the Apple ISO key swap.</summary>
    public static string IsoKeySwapConfig => InRoot("iso-key-swap.json");

    /// <summary>Hosts whose vertical scrolling is reversed.</summary>
    public static string ReverseScrollConfig => InRoot("reverse-scroll.json");

    /// <summary>The user's host order, and which hosts the switch hotkeys leave out.</summary>
    public static string DeviceOrderConfig => InRoot("device-order.json");

    /// <summary>Hosts whose on-screen keyboard is shown with Eject while input is elsewhere.</summary>
    public static string OnScreenKeyboardConfig => InRoot("onscreen-keyboard.json");
}
