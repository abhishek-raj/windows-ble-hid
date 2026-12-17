using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BleHid.Core;

public enum HostMove { Up, Down, First, Last }

/// <summary>
/// The user's order for hosts, and which ones the switch hotkeys and shake leave out. Saved
/// like the other per-host settings: the app and CLI write each host's address, a hand edit
/// may give just a name. Hosts the file doesn't mention come after the ones it does, in
/// address order, so a newly paired host appears at the end. Entries for hosts that aren't
/// connected keep their place, so a host returns to it when it reconnects.
/// </summary>
public sealed class DeviceOrder
{
    private readonly IReadOnlyList<Entry> _entries;

    private DeviceOrder(IEnumerable<Entry> entries, string? warning)
    {
        _entries = entries.Where(entry => entry.Address is not null || entry.Name is not null).ToList();
        Warning = warning;
    }

    public static DeviceOrder None { get; } = new([], null);

    public IReadOnlyList<Entry> Entries => _entries;

    /// <summary>Set when the file could not be read.</summary>
    public string? Warning { get; }

    public bool IsIncludedInSwitching(HostTarget host)
    {
        var index = IndexOf(_entries, host);
        return index < 0 || _entries[index].Switching;
    }

    /// <summary>Puts hosts in the user's order. Hosts must arrive in address order, which breaks ties.</summary>
    public IReadOnlyList<HostTarget> Sort(IEnumerable<HostTarget> hosts) =>
        hosts.Select((host, position) => (host, position, rank: IndexOf(_entries, host)))
             .OrderBy(item => item.rank < 0 ? int.MaxValue : item.rank)
             .ThenBy(item => item.position)
             .Select(item => item.host)
             .ToList();

    /// <summary>
    /// Moves a host past its connected neighbour, so entries for hosts that aren't connected
    /// stay where they are. <paramref name="shown"/> is the current list, already sorted.
    /// </summary>
    public DeviceOrder Move(IReadOnlyList<HostTarget> shown, HostTarget host, HostMove move)
    {
        var position = IndexOfShown(shown, host);
        if (position < 0) return this;
        if (move is HostMove.Up or HostMove.First && position == 0) return this;
        if (move is HostMove.Down or HostMove.Last && position == shown.Count - 1) return this;

        var entries = Materialize(shown);
        var from = IndexOf(entries, host);
        var entry = entries[from];
        entries.RemoveAt(from);
        switch (move)
        {
            case HostMove.Up:
                entries.Insert(IndexOf(entries, shown[position - 1]), entry);
                break;
            case HostMove.Down:
                entries.Insert(IndexOf(entries, shown[position + 1]) + 1, entry);
                break;
            case HostMove.First:
                entries.Insert(0, entry);
                break;
            default:
                entries.Add(entry);
                break;
        }
        return new(entries, null);
    }

    public DeviceOrder WithSwitching(IReadOnlyList<HostTarget> shown, HostTarget host, bool included)
    {
        var entries = Materialize(shown);
        var index = IndexOf(entries, host);
        if (index < 0)
        {
            entries.Add(EntryFor(host, true));
            index = entries.Count - 1;
        }
        entries[index] = entries[index] with { Switching = included };
        return new(entries, null);
    }

    /// <summary>
    /// Gives every shown host its own address entry at the place it is shown, so moving or
    /// skipping one host changes nothing else. A name-only entry stays, for other hosts with
    /// that name, and each host it matched gets an entry just before it.
    /// </summary>
    private List<Entry> Materialize(IReadOnlyList<HostTarget> shown)
    {
        var entries = _entries.ToList();
        foreach (var host in shown)
        {
            var key = HostSelection.NormalizeAddress(host.Address);
            if (key is null) continue;

            var existing = entries.FindIndex(entry => entry.Address == key);
            if (existing >= 0)
            {
                // Keeps the readable name current, e.g. once a host's name has resolved.
                if (host.Name is { Length: > 0 } name && entries[existing].Name != name.Trim())
                    entries[existing] = entries[existing] with { Name = name.Trim() };
                continue;
            }

            var byName = IndexOfName(entries, host.Name);
            if (byName >= 0) entries.Insert(byName, EntryFor(host, entries[byName].Switching));
            else entries.Add(EntryFor(host, true));
        }
        return entries;
    }

    private static Entry EntryFor(HostTarget host, bool switching) => new(
        HostSelection.NormalizeAddress(host.Address),
        string.IsNullOrWhiteSpace(host.Name) ? null : host.Name.Trim(),
        switching);

    /// <summary>An address entry wins over a name entry, so one host can be told apart from others with its name.</summary>
    private static int IndexOf(IReadOnlyList<Entry> entries, HostTarget host)
    {
        var key = HostSelection.NormalizeAddress(host.Address);
        if (key is not null)
            for (var i = 0; i < entries.Count; i++)
                if (entries[i].Address == key) return i;
        return IndexOfName(entries, host.Name);
    }

    private static int IndexOfName(IReadOnlyList<Entry> entries, string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return -1;
        for (var i = 0; i < entries.Count; i++)
            if (entries[i].Address is null && string.Equals(entries[i].Name, trimmed, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    private static int IndexOfShown(IReadOnlyList<HostTarget> shown, HostTarget host)
    {
        for (var i = 0; i < shown.Count; i++)
            if (string.Equals(shown[i].DeviceId, host.DeviceId, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>
    /// The host the switch hotkeys go to next: the first included host after the selected one,
    /// or the first included host when starting from this PC. -1 means back to this PC.
    /// </summary>
    internal static int NextInCycle(IReadOnlyList<HostTarget> hosts, string? selectedHostId, Func<HostTarget, bool> included)
    {
        var start = 0;
        if (selectedHostId is not null)
            for (var i = 0; i < hosts.Count; i++)
                if (string.Equals(hosts[i].DeviceId, selectedHostId, StringComparison.OrdinalIgnoreCase)) { start = i + 1; break; }

        for (var i = start; i < hosts.Count; i++)
            if (included(hosts[i])) return i;
        return -1;
    }

    internal bool SameSettingsAs(DeviceOrder other) => _entries.SequenceEqual(other._entries);

    public bool TrySave(string path, out string? error)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            // Utf8JsonWriter rather than JsonNode, for the reason given in HostSelection.TrySave.
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
                   {
                       Indented = true,
                       Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                   }))
            {
                writer.WriteStartObject();
                writer.WriteStartArray("Devices");
                foreach (var entry in _entries)
                {
                    if (entry.Address is null && entry.Switching)
                    {
                        writer.WriteStringValue(entry.Name);
                        continue;
                    }
                    writer.WriteStartObject();
                    if (entry.Address is not null) writer.WriteString("Address", entry.Address);
                    if (entry.Name is not null) writer.WriteString("Name", entry.Name);
                    if (!entry.Switching) writer.WriteBoolean("Switching", false);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            File.WriteAllBytes(path, buffer.ToArray());
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }
    }

    public static DeviceOrder Load(string path)
    {
        if (!File.Exists(path)) return None;

        try
        {
            return Parse(File.ReadAllText(path));
        }
        // JsonNode reports a key given twice (it ignores case here) as ArgumentException.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or FormatException or InvalidOperationException or ArgumentException)
        {
            return new([], $"could not read {path}: {ex.Message}");
        }
    }

    /// <summary>
    /// Each device is a name string or an object with Address and/or Name and an optional
    /// Switching flag. Unreadable entries are skipped; a repeated address keeps its first place.
    /// </summary>
    internal static DeviceOrder Parse(string json)
    {
        var root = JsonNode.Parse(json, new JsonNodeOptions { PropertyNameCaseInsensitive = true },
            new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        if (root is not JsonObject obj) throw new JsonException("expected an object with a Devices list");

        var entries = new List<Entry>();
        var seen = new HashSet<string>();
        var skipped = 0;
        foreach (var item in obj["Devices"] as JsonArray ?? [])
        {
            switch (item)
            {
                case JsonValue value when value.TryGetValue<string>(out var name) && !string.IsNullOrWhiteSpace(name):
                    entries.Add(new Entry(null, name.Trim()));
                    break;
                case JsonObject device:
                {
                    var hasAddress = HostSelection.TryReadString(device["Address"], out var rawAddress);
                    var hasName = HostSelection.TryReadString(device["Name"], out var rawName);
                    var switching = true;
                    var hasSwitching = device["Switching"] is not { } flag
                                       || (flag is JsonValue switchingValue && switchingValue.TryGetValue(out switching));
                    var address = HostSelection.NormalizeAddress(rawAddress);
                    var deviceName = string.IsNullOrWhiteSpace(rawName) ? null : rawName.Trim();
                    if (!hasAddress || !hasName || !hasSwitching || (rawAddress is not null && address is null))
                        skipped++;
                    else if (address is not null && !seen.Add(address))
                        continue;
                    else if (address is not null || deviceName is not null)
                        entries.Add(new Entry(address, deviceName, switching));
                    break;
                }
            }
        }

        return new(entries, skipped > 0 ? $"skipped {skipped} device(s) with an unreadable address, name or Switching value" : null);
    }

    /// <summary>A host by address, or by name alone when the address is null.</summary>
    public sealed record Entry(string? Address, string? Name, bool Switching = true);
}

/// <summary>Watches <see cref="AppPaths.DeviceOrderConfig"/> so a change reaches running sessions.</summary>
public sealed class DeviceOrderWatcher(string path) : SettingsFileWatcher<DeviceOrder>(
    path, DeviceOrder.Load, (current, reloaded) => current.SameSettingsAs(reloaded),
    order => order.Warning is not null);
