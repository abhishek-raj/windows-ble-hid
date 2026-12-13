using System.Text.Encodings.Web;
using System.Text.Json;

namespace BleHid.Core;

/// <summary>
/// Hosts that get the ISO key swap, by name so the choice survives forgetting and re-pairing.
/// Apple devices map the key below Esc and the key beside left Shift the way Apple's own ISO
/// keyboards send them, which is the reverse of PC keyboards: on German, ^ and &lt; trade places.
/// It depends on the host's layout, not just its maker, so it stays a per-host choice.
/// </summary>
public sealed class IsoKeySwapSettings
{
    /// <summary>The key below Esc on PC keyboards: ` on US, ^ on German.</summary>
    public const byte GraveUsage = 0x35;

    /// <summary>The ISO key beside left Shift: &lt; on German, \ on UK.</summary>
    public const byte NonUsBackslashUsage = 0x64;

    private readonly HashSet<string> _hosts;

    private IsoKeySwapSettings(IEnumerable<string> hosts, string? warning)
    {
        _hosts = new HashSet<string>(
            hosts.Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name.Trim()),
            StringComparer.OrdinalIgnoreCase);
        Warning = warning;
    }

    public static IsoKeySwapSettings None { get; } = new([], null);

    public IReadOnlyCollection<string> Hosts => _hosts;

    /// <summary>Set when the file could not be read.</summary>
    public string? Warning { get; }

    public bool IsEnabledFor(string? hostName) => hostName is not null && _hosts.Contains(hostName.Trim());

    public IsoKeySwapSettings With(string hostName, bool enabled)
    {
        var hosts = new HashSet<string>(_hosts, StringComparer.OrdinalIgnoreCase);
        if (enabled) hosts.Add(hostName.Trim());
        else hosts.Remove(hostName.Trim());
        return new(hosts, null);
    }

    /// <summary>The report this host should receive: a copy with the two keys exchanged, or the original.</summary>
    public byte[] ReportFor(string? hostName, byte[] report) =>
        IsEnabledFor(hostName) ? Swap(report) : report;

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

    internal bool SameSettingsAs(IsoKeySwapSettings other) => _hosts.SetEquals(other._hosts);

    public bool TrySave(string path, out string? error)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(path, JsonSerializer.Serialize(
                new FileModel { Hosts = _hosts.Order(StringComparer.OrdinalIgnoreCase).ToList() },
                new JsonSerializerOptions
                {
                    WriteIndented = true,
                    // Host names are edited by hand and may contain apostrophes or accents.
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                }));
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }
    }

    public static IsoKeySwapSettings Load(string path)
    {
        if (!File.Exists(path)) return None;

        try
        {
            return Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new([], $"could not read {path}: {ex.Message}");
        }
    }

    internal static IsoKeySwapSettings Parse(string json)
    {
        var model = JsonSerializer.Deserialize<FileModel>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? new FileModel();
        return new(model.Hosts ?? [], null);
    }

    private sealed class FileModel
    {
        public List<string>? Hosts { get; init; }
    }
}

/// <summary>Watches <see cref="AppPaths.IsoKeySwapConfig"/> so a change reaches running sessions.</summary>
public sealed class IsoKeySwapWatcher(string path) : SettingsFileWatcher<IsoKeySwapSettings>(
    path, IsoKeySwapSettings.Load, (current, reloaded) => current.SameSettingsAs(reloaded),
    settings => settings.Warning is not null);
