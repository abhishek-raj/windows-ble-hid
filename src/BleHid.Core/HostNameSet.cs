using System.Text.Encodings.Web;
using System.Text.Json;

namespace BleHid.Core;

/// <summary>
/// A per-host on/off setting, stored as the names of the hosts it is on for, so the choice
/// survives forgetting and re-pairing. Names match case-insensitively.
/// </summary>
public sealed class HostNameSet
{
    private readonly HashSet<string> _hosts;

    private HostNameSet(IEnumerable<string> hosts, string? warning)
    {
        _hosts = new HashSet<string>(
            hosts.Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name.Trim()),
            StringComparer.OrdinalIgnoreCase);
        Warning = warning;
    }

    public static HostNameSet None { get; } = new([], null);

    public IReadOnlyCollection<string> Hosts => _hosts;

    /// <summary>Set when the file could not be read.</summary>
    public string? Warning { get; }

    public bool IsEnabledFor(string? hostName) => hostName is not null && _hosts.Contains(hostName.Trim());

    public HostNameSet With(string hostName, bool enabled)
    {
        var hosts = new HashSet<string>(_hosts, StringComparer.OrdinalIgnoreCase);
        if (enabled) hosts.Add(hostName.Trim());
        else hosts.Remove(hostName.Trim());
        return new(hosts, null);
    }

    internal bool SameSettingsAs(HostNameSet other) => _hosts.SetEquals(other._hosts);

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

    public static HostNameSet Load(string path)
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

    internal static HostNameSet Parse(string json)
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

/// <summary>Watches a <see cref="HostNameSet"/> file so a change reaches running sessions.</summary>
public sealed class HostNameSetWatcher(string path) : SettingsFileWatcher<HostNameSet>(
    path, HostNameSet.Load, (current, reloaded) => current.SameSettingsAs(reloaded),
    settings => settings.Warning is not null);