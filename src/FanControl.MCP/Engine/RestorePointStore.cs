using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FanControl.Domain;
using FanControl.Serializable;
using FanControl.Serializable.Interfaces;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FanControl.MCP.Engine;

/// <summary>One snapshot entry: the engine object it was taken from (null once loaded from disk), the key it is
/// matched by on restore (control/sensor identifier, curve name), the kind to recreate it with, and its config copy.
/// <paramref name="Config"/> is null when the saved config could not be read; <paramref name="Raw"/> then keeps the
/// saved JSON, so the entry is written back unchanged and its key still counts as part of the snapshot.</summary>
internal sealed record RestoreEntry(object? Target, string? Key, string? Kind, object? Config, JToken? Raw = null);

/// <summary>A restore point. <paramref name="Automatic"/>: created by the plugin itself (measurement guard, baseline
/// apply), evicted before the user's own restore points when the store is full.</summary>
internal sealed record RestorePoint(string Id, string Label, DateTimeOffset Created, bool Automatic,
    List<RestoreEntry> Controls, List<RestoreEntry> Curves, List<RestoreEntry> Sensors, List<RestoreEntry> HardwareSensors,
    string? FanControlVersion)
{
    /// <summary>Saved by another FanControl version (or one not recorded): its configs may lack fields this version has.</summary>
    public bool FromOtherVersion => FanControlVersion != RestorePointStore.CurrentFanControlVersion;

    public int UnreadableCount => Controls.Concat(Curves).Concat(Sensors).Concat(HardwareSensors).Count(e => e.Config is null);

    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["id"] = Id, ["label"] = Label, ["created"] = Created.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            ["automatic"] = Automatic,
            ["controls"] = Controls.Count, ["fanCurves"] = Curves.Count, ["customSensors"] = Sensors.Count, ["hardwareSensors"] = HardwareSensors.Count,
        };
        if (FromOtherVersion) json["savedByFanControl"] = FanControlVersion ?? "unknown";
        if (UnreadableCount > 0) json["unreadableEntries"] = UnreadableCount;
        return json;
    }
}

/// <summary>
/// Keeps restore points in "FanControl.MCP.restore-points.json" next to the plugin, so they survive a restart of
/// FanControl or its service. Configs are written with FanControl's own Newtonsoft settings (the ones its
/// ApplicationState uses for the config file), so each entry reads like the matching item in a FanControl config.
/// </summary>
internal sealed class RestorePointStore
{
    public const string FileName = "FanControl.MCP.restore-points.json";
    public const int MaxCount = 20;
    public const int MaxBytes = 4 * 1024 * 1024;
    private const int FormatVersion = 1;

    /// <summary>Version of the FanControl.Library the plugin runs with (e.g. 289.0.0.0).</summary>
    public static string? CurrentFanControlVersion { get; } = typeof(SerializableFanControlConfig).Assembly.GetName().Version?.ToString();

    private readonly string? _path;
    private readonly JsonSerializer _json;
    private readonly Action<string> _log;

    /// <param name="path">File to use; null keeps restore points in memory only.</param>
    public RestorePointStore(string? path, JsonSerializerSettings settings, Action<string>? log = null)
    {
        _path = path;
        _json = JsonSerializer.Create(settings);
        _log = log ?? (_ => { });
    }

    public string? FilePath => _path;

    /// <summary>FanControl's own serializer settings from its ApplicationState, else <see cref="FallbackSettings"/>.</summary>
    public static JsonSerializerSettings SettingsFrom(object? applicationState)
    {
        for (var t = applicationState?.GetType(); t is not null; t = t.BaseType)
        {
            var f = t.GetField("_jsonSerializerSettings", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly);
            if (f?.GetValue(applicationState) is JsonSerializerSettings { Converters.Count: > 0 } s) return s;
        }
        return FallbackSettings();
    }

    /// <summary>FanControl's converters for every interface-typed property a config holds (as its service registers
    /// them in V289), for when its settings cannot be read (e.g. the offline engine in the tests).</summary>
    public static JsonSerializerSettings FallbackSettings()
    {
        var settings = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            Converters =
            {
                new G17DoubleConverter(), new G9FloatConverter(), new CalibrationPointJsonConverter(),
                new InterfaceDeserializationMap<SerializableFanCurve, IFanCurveId>(),
                new InterfaceDeserializationMap<SerializableSensorId, ISensorId>(),
                new InterfaceDeserializationMap<SerializableHysteresisConfig, IHysteresisConfig>(),
                new InterfaceDeserializationMap<SerializableResponseTimeConfig, IResponseTimeConfig>(),
            },
        };
        // V289 made the paired fan sensor its own type; looked up by name so the plugin also builds against older versions.
        if (MapIfPresent("SerializablePairedFanSensorConfig", "IPairedFanSensorConfig") is { } paired) settings.Converters.Insert(4, paired);
        return settings;
    }

    private static JsonConverter? MapIfPresent(string concrete, string contract)
    {
        var types = typeof(ISensorId).Assembly.GetTypes();
        var c = types.FirstOrDefault(t => t.Name == concrete);
        var i = types.FirstOrDefault(t => t.Name == contract && t.IsInterface);
        return c is null || i is null ? null
            : (JsonConverter?)Activator.CreateInstance(typeof(InterfaceDeserializationMap<,>).MakeGenericType(c, i));
    }

    // ------------------------------------------------------------------ eviction

    /// <summary>Drops restore points beyond <paramref name="max"/>: the oldest automatic one first, else the oldest.</summary>
    public static void Trim(List<RestorePoint> points, int max = MaxCount)
    {
        while (points.Count > Math.Max(1, max)) RemoveOne(points);
    }

    private static void RemoveOne(List<RestorePoint> points)
    {
        var i = points.FindIndex(p => p.Automatic);
        points.RemoveAt(i >= 0 && i < points.Count - 1 ? i : 0); // never evict the newest, it was just created
    }

    // ------------------------------------------------------------------ file

    /// <summary>Reads the file. Missing file: empty. A broken or oversized file is kept as ".broken" and ignored; an
    /// entry whose config cannot be read stays in its restore point without a config (logged).</summary>
    public List<RestorePoint> Load()
    {
        if (_path is null || !File.Exists(_path)) return [];
        try
        {
            var size = new FileInfo(_path).Length;
            if (size > MaxBytes) throw new InvalidDataException($"the file has {size} bytes, more than the {MaxBytes} this plugin writes");
            var root = JObject.Parse(File.ReadAllText(_path));
            var fileVersion = (string?)root["fanControl"];
            var list = new List<RestorePoint>();
            foreach (var p in root["restorePoints"] as JArray ?? [])
                if (p is JObject o && ReadPoint(o, fileVersion) is { } rp) list.Add(rp);
            return list;
        }
        catch (Exception e)
        {
            _log($"Restore points in {_path} could not be read, starting without them: {e.Message}");
            try { File.Copy(_path, _path + ".broken", overwrite: true); } catch { }
            return [];
        }
    }

    /// <summary>Writes all restore points (atomically via a temp file). Evicts as in <see cref="Trim"/> while the
    /// file would exceed <see cref="MaxBytes"/>. Returns an error message instead of throwing.</summary>
    public string? Save(List<RestorePoint> points)
    {
        if (_path is null) return null;
        try
        {
            string text;
            while (true)
            {
                var root = new JObject
                {
                    ["version"] = FormatVersion,
                    ["fanControl"] = CurrentFanControlVersion,
                    ["restorePoints"] = new JArray(points.Select(WritePoint)),
                };
                text = root.ToString(Formatting.Indented);
                if (text.Length <= MaxBytes || points.Count <= 1) break;
                RemoveOne(points);
            }
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, text);
            File.Move(tmp, _path, overwrite: true);
            return null;
        }
        catch (Exception e)
        {
            var message = $"Restore points could not be saved to {_path}: {e.Message}";
            _log(message);
            return message;
        }
    }

    private JObject WritePoint(RestorePoint p) => new()
    {
        ["id"] = p.Id,
        ["label"] = p.Label,
        ["created"] = p.Created.ToString("o", CultureInfo.InvariantCulture),
        ["automatic"] = p.Automatic,
        ["fanControl"] = p.FanControlVersion,
        ["controls"] = WriteEntries(p.Controls),
        ["fanCurves"] = WriteEntries(p.Curves),
        ["customSensors"] = WriteEntries(p.Sensors),
        ["hardwareSensors"] = WriteEntries(p.HardwareSensors),
    };

    private JArray WriteEntries(List<RestoreEntry> entries)
        => new(entries.Select(e => e.Config is null && e.Raw is not null ? e.Raw.DeepClone() : new JObject
        {
            ["key"] = e.Key,
            ["kind"] = e.Kind,
            ["type"] = e.Config?.GetType().FullName,
            ["config"] = e.Config is null ? null : JToken.FromObject(e.Config, _json),
        }));

    private RestorePoint? ReadPoint(JObject o, string? fileVersion)
    {
        var id = (string?)o["id"];
        if (string.IsNullOrEmpty(id)) return null;
        var created = DateTimeOffset.TryParse((string?)o["created"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var c) ? c : DateTimeOffset.MinValue;
        return new RestorePoint(id, (string?)o["label"] ?? "restore point", created, (bool?)o["automatic"] ?? false,
            ReadEntries(id, o["controls"]), ReadEntries(id, o["fanCurves"]), ReadEntries(id, o["customSensors"]), ReadEntries(id, o["hardwareSensors"]),
            (string?)o["fanControl"] ?? fileVersion);
    }

    private List<RestoreEntry> ReadEntries(string id, JToken? token)
    {
        var list = new List<RestoreEntry>();
        foreach (var e in token as JArray ?? [])
        {
            var key = (string?)e["key"];
            try
            {
                var type = ConfigType((string?)e["type"]) ?? throw new JsonException($"unknown config type '{e["type"]}'");
                var config = e["config"]?.ToObject(type, _json) ?? throw new JsonException("no config");
                list.Add(new RestoreEntry(null, key, (string?)e["kind"], config));
            }
            catch (Exception ex)
            {
                // Kept without a config: restoring skips it with a warning but must not treat the item as
                // created after the snapshot and delete it.
                _log($"Restore point {id}: the config of '{key}' could not be read, it will be skipped on restore: {ex.Message}");
                list.Add(new RestoreEntry(null, key, (string?)e["kind"], null, e.DeepClone()));
            }
        }
        return list;
    }

    private static readonly Regex SerializableName = new(@"^FanControl\.Serializable\.Serializable\w+$", RegexOptions.CultureInvariant);

    /// <summary>Only FanControl's own Serializable* config classes, never a type named by the file at will.</summary>
    internal static Type? ConfigType(string? name)
        => name is not null && SerializableName.IsMatch(name) ? typeof(SerializableSensorConfig).Assembly.GetType(name, throwOnError: false) : null;

    // ------------------------------------------------------------------ ids

    private static readonly Regex IdNumber = new(@"^rp(\d+)-", RegexOptions.CultureInvariant);

    /// <summary>The next free restore point number, so ids stay unique across restarts.</summary>
    public static int NextNumber(IEnumerable<RestorePoint> points)
        => points.Select(p => IdNumber.Match(p.Id)).Where(m => m.Success).Select(m => int.TryParse(m.Groups[1].Value, out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
}
