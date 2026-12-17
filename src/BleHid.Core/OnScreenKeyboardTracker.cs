namespace BleHid.Core;

/// <summary>
/// Remembers which hosts BleHid has shown the on-screen keyboard on with Eject. Eject toggles
/// the iOS and iPadOS on-screen keyboard, and typing on the hardware keyboard doesn't hide it
/// again, so every Eject sent has to be undone by another one. Ejects sent by hand aren't
/// recorded: they fix the device to match this, not the other way round. Thread-safe: target
/// changes come from the capture loop, the UI and the CLI.
/// </summary>
public sealed class OnScreenKeyboardTracker
{
    private readonly HashSet<string> _shown = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public bool IsShown(string hostId)
    {
        lock (_gate) return _shown.Contains(hostId);
    }

    /// <summary>
    /// The hosts to send Eject to when input moves from one host to another; null means this PC
    /// or all hosts. Leaving a host shows its keyboard when <paramref name="showWhenAway"/> allows
    /// it; returning hides a keyboard BleHid showed, whatever the setting is now.
    /// </summary>
    public IReadOnlyList<string> OnTargetChanged(string? previousHostId, string? nextHostId, Func<string, bool> showWhenAway)
    {
        if (string.Equals(previousHostId, nextHostId, StringComparison.OrdinalIgnoreCase)) return [];

        var eject = new List<string>();
        lock (_gate)
        {
            if (previousHostId is not null && !_shown.Contains(previousHostId) && showWhenAway(previousHostId))
            {
                _shown.Add(previousHostId);
                eject.Add(previousHostId);
            }

            if (nextHostId is not null && _shown.Remove(nextHostId)) eject.Add(nextHostId);
        }
        return eject;
    }

    /// <summary>A disconnected host shows its on-screen keyboard anyway and starts fresh when it returns.</summary>
    public void Forget(string hostId)
    {
        lock (_gate) _shown.Remove(hostId);
    }
}
