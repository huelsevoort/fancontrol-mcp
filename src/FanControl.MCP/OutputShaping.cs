using System.Text.Json.Nodes;

namespace FanControl.MCP;

/// <summary>
/// Optional filtering and a compact form for the read tools (get_snapshot, list_*): large setups otherwise return
/// very large payloads. Works on the JSON produced by EngineBridge, so the default (full) output stays unchanged.
/// </summary>
internal static class OutputShaping
{
    public const string Full = "full";
    public const string Short = "short";

    /// <summary>Keeps the items whose id equals <paramref name="filter"/> or whose name contains it (both case-insensitive).
    /// A null or blank filter keeps everything.</summary>
    public static JsonArray Filter(JsonArray items, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return items;
        var f = filter.Trim();
        var result = new JsonArray();
        foreach (var item in items.ToList())
        {
            if (item is not JsonObject o) continue;
            if (Matches(o, f))
            {
                items.Remove(item);
                result.Add(item);
            }
        }
        return result;
    }

    private static bool Matches(JsonObject o, string f) =>
        string.Equals(Str(o, "id"), f, StringComparison.OrdinalIgnoreCase)
        || Contains(Str(o, "name"), f)
        || Contains(Str(o, "originalName"), f);

    private static bool Contains(string? s, string f) => s?.Contains(f, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>LibreHardwareMonitor exposes the thresholds of DIMM thermal sensors (SPD hub) as temperature sensors named
    /// "Thermal Sensor Low Limit", "... High Limit", "... Critical High Limit" etc. They are constants, not measurements.
    /// Only hardware sensors whose original name ends in "Limit" count; custom sensors never do.</summary>
    public static bool IsLimitSensor(JsonObject sensor) =>
        Str(sensor, "customSensorType") is null
        && Str(sensor, "originalName") is { } name
        && name.TrimEnd().EndsWith(" Limit", StringComparison.OrdinalIgnoreCase);

    /// <summary>Short form of temperatures or fans: id, name, value, unit, plus original name (when renamed), custom sensor type and hidden flag.
    /// Limit pseudo-sensors are dropped when <paramref name="omitLimits"/> is set; the count dropped is returned.</summary>
    public static JsonArray ShortSensors(JsonArray sensors, bool omitLimits, out int omitted)
    {
        omitted = 0;
        var arr = new JsonArray();
        foreach (var s in sensors.OfType<JsonObject>())
        {
            if (omitLimits && IsLimitSensor(s)) { omitted++; continue; }
            var o = Pick(s, "id", "name", "value", "unit");
            CopyOriginalName(s, o);
            CopyIfSet(s, o, "customSensorType", "type");
            CopyIfSet(s, o, "hidden");
            arr.Add(o);
        }
        return arr;
    }

    /// <summary>Short form of controls: id, name, current %, enabled, mode, manual % (manual mode only), fan curve.</summary>
    public static JsonArray ShortControls(JsonArray controls)
    {
        var arr = new JsonArray();
        foreach (var c in controls.OfType<JsonObject>())
        {
            var o = Pick(c, "id", "name", "currentPercent", "enabled");
            CopyOriginalName(c, o);
            var manual = c["manualControl"]?.GetValue<bool>() == true;
            o["mode"] = c["manualControl"] is null ? null : manual ? "manual" : "automatic";
            if (manual) CopyIfSet(c, o, "manualPercent");
            CopyIfSet(c, o, "fanCurve");
            CopyIfSet(c, o, "hidden");
            arr.Add(o);
        }
        return arr;
    }

    /// <summary>What each curve type depends on (FanControl V285-V289 config property, short-form key):
    /// graph/linear/trigger/auto read a temperature source, mix combines curves with a function, sync follows a control.
    /// A dependency that is not set stays in as null, so a missing source remains visible.</summary>
    private static readonly (string Config, string Key)[] CurveDependencies =
    [
        ("selectedTempSource", "source"),
        ("selectedFanCurves", "curves"),
        ("selectedMixFunction", "mixFunction"),
        ("selectedControl", "control"),
    ];

    /// <summary>Short form of fan curves: name, type, current output and what the curve depends on
    /// (temperature source; mixed curves and mix function; synced control).</summary>
    public static JsonArray ShortCurves(JsonArray curves)
    {
        var arr = new JsonArray();
        foreach (var c in curves.OfType<JsonObject>())
        {
            var o = Pick(c, "name", "type", "currentOutput");
            var cfg = c["config"] as JsonObject;
            foreach (var (config, key) in CurveDependencies)
                if (cfg is not null && cfg.ContainsKey(config)) o[key] = cfg[config]?.DeepClone();
            if (cfg?["isHidden"]?.GetValueKind() == System.Text.Json.JsonValueKind.True) o["hidden"] = true;
            arr.Add(o);
        }
        return arr;
    }

    /// <summary>Reads the 'detail' argument: "full" (default) or "short".</summary>
    public static bool IsShort(string? d)
    {
        if (d is null || string.Equals(d, Full, StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(d, Short, StringComparison.OrdinalIgnoreCase)) return true;
        throw new Mcp.ToolException($"'detail' must be \"{Full}\" or \"{Short}\".");
    }

    private static JsonObject Pick(JsonObject src, params string[] keys)
    {
        var o = new JsonObject();
        foreach (var k in keys) o[k] = src[k]?.DeepClone();
        return o;
    }

    /// <summary>The original (hardware) name, only when the item was renamed: shows why a filter matched.</summary>
    private static void CopyOriginalName(JsonObject src, JsonObject dst)
    {
        var original = Str(src, "originalName");
        if (original is not null && !string.Equals(original, Str(src, "name"), StringComparison.Ordinal)) dst["originalName"] = original;
    }

    private static void CopyIfSet(JsonObject src, JsonObject dst, string key, string? as_ = null)
    {
        if (src[key] is { } v) dst[as_ ?? key] = v.DeepClone();
    }

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
