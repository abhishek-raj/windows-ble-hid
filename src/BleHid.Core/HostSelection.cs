using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BleHid.Core;

/// <summary>
/// The hosts a per-host on/off setting is on for. The app and CLI save each host's Bluetooth
/// address, which is unique and survives re-pairing; the name is saved alongside only so the
/// file reads well. An entry written by hand may give just a name, which then matches every
/// host with that name.
/// </summary>
public sealed class HostSelection
{
    private readonly IReadOnlyList<Entry> _entries;

    private HostSelection(IEnumerable<Entry> entries, string? warning)
    {
        _entries = entries.Where(entry => entry.Address is not null || entry.Name is not null).ToList();
        Warning = warning;
    }

    public static HostSelection None { get; } = new([], null);

    public IReadOnlyList<Entry> Entries => _entries;

    public bool IsEmpty => _entries.Count == 0;

    /// <summary>Set when the file could not be read.</summary>
    public string? Warning { get; }

    public bool IsEnabledFor(string? address, string? name)
    {
        var key = NormalizeAddress(address);
        var trimmedName = name?.Trim();
        return _entries.Any(entry => entry.Address is not null
            ? entry.Address == key
            : trimmedName is { Length: > 0 } && string.Equals(entry.Name, trimmedName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Turning a host on records its address and name. Turning it off also drops a name-only
    /// entry for that name, because that is what kept it on.
    /// </summary>
    public HostSelection With(string address, string? name, bool enabled)
    {
        var key = NormalizeAddress(address) ?? throw new ArgumentException($"not a Bluetooth address: {address}", nameof(address));
        var trimmedName = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        var entries = _entries.Where(entry => entry.Address != key).ToList();
        if (enabled)
            entries.Add(new Entry(key, trimmedName));
        else if (trimmedName is not null)
            entries.RemoveAll(entry => entry.Address is null && string.Equals(entry.Name, trimmedName, StringComparison.OrdinalIgnoreCase));
        return new(entries, null);
    }

    internal bool SameSettingsAs(HostSelection other) => _entries.ToHashSet().SetEquals(other._entries);

    /// <summary>Lower-case aa:bb:cc:dd:ee:ff, from any common spelling; null when it is not an address.</summary>
    public static string? NormalizeAddress(string? address)
    {
        if (address is null) return null;
        var hex = new string(address.Where(Uri.IsHexDigit).ToArray()).ToLowerInvariant();
        if (hex.Length != 12 || address.Any(c => !Uri.IsHexDigit(c) && c is not (':' or '-' or ' '))) return null;
        return string.Join(':', Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
    }

    public bool TrySave(string path, out string? error)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            // Written directly: JsonNode.ToJsonString with custom options throws in .NET 8 for a
            // plain string added to a JsonArray, because those options have no type resolver.
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
                   {
                       Indented = true,
                       // Host names are edited by hand and may contain apostrophes or accents.
                       Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                   }))
            {
                writer.WriteStartObject();
                writer.WriteStartArray("Hosts");
                foreach (var entry in _entries.OrderBy(entry => entry.Name ?? entry.Address, StringComparer.OrdinalIgnoreCase))
                {
                    if (entry.Address is null)
                    {
                        writer.WriteStringValue(entry.Name);
                        continue;
                    }
                    writer.WriteStartObject();
                    writer.WriteString("Address", entry.Address);
                    if (entry.Name is not null) writer.WriteString("Name", entry.Name);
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

    public static HostSelection Load(string path)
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
    /// Each host is a name string or an object with Address and/or Name. An entry whose address
    /// can't be read is skipped rather than turned into a name match nobody asked for.
    /// </summary>
    internal static HostSelection Parse(string json)
    {
        var root = JsonNode.Parse(json, new JsonNodeOptions { PropertyNameCaseInsensitive = true },
            new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        if (root is not JsonObject obj) throw new JsonException("expected an object with a Hosts list");

        var entries = new List<Entry>();
        var skipped = 0;
        foreach (var item in obj["Hosts"] as JsonArray ?? [])
        {
            switch (item)
            {
                case JsonValue value when value.TryGetValue<string>(out var name) && !string.IsNullOrWhiteSpace(name):
                    entries.Add(new Entry(null, name.Trim()));
                    break;
                case JsonObject host:
                {
                    // Anything but a string (a number, say) counts as unreadable, not as absent.
                    var hasAddress = TryReadString(host["Address"], out var rawAddress);
                    var hasName = TryReadString(host["Name"], out var rawName);
                    var address = NormalizeAddress(rawAddress);
                    var hostName = string.IsNullOrWhiteSpace(rawName) ? null : rawName.Trim();
                    if (!hasAddress || !hasName || (rawAddress is not null && address is null)) skipped++;
                    else if (address is not null || hostName is not null) entries.Add(new Entry(address, hostName));
                    break;
                }
            }
        }

        return new(entries, skipped > 0 ? $"skipped {skipped} host(s) with an unreadable address or name" : null);
    }

    /// <summary>False only for a value that is present but not a string; absent reads as null.</summary>
    internal static bool TryReadString(JsonNode? node, out string? value)
    {
        value = null;
        if (node is null) return true;
        return node is JsonValue json && json.TryGetValue(out value);
    }

    /// <summary>A host by address, or by name alone when the address is null.</summary>
    public sealed record Entry(string? Address, string? Name);
}

/// <summary>Watches a <see cref="HostSelection"/> file so a change reaches running sessions.</summary>
public sealed class HostSelectionWatcher(string path) : SettingsFileWatcher<HostSelection>(
    path, HostSelection.Load, (current, reloaded) => current.SameSettingsAs(reloaded),
    settings => settings.Warning is not null);