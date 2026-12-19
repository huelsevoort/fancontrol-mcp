using System.Text.Json.Nodes;
using FanControl.MCP.Engine;
using FanControl.MCP.Mcp;

namespace FanControl.MCP.Wizard;

/// <summary>Applies a plan from <see cref="BaselinePlanner"/>: creates a restore point, then executes actions in order.</summary>
internal static class PlanExecutor
{
    /// <param name="safetyFloor">The plugin's configured minimum manual speed. A planned minimum above 0 but below it is
    /// raised to it, so the fan still gets its curve (before, the whole assignment was refused).</param>
    public static JsonObject Apply(EngineBridge bridge, JsonObject plan, int safetyFloor = 0)
    {
        var restorePoint = bridge.CreateRestorePoint($"before baseline '{plan["goal"]}'", automatic: true);
        var refs = new Dictionary<string, string>(StringComparer.Ordinal);
        var log = new JsonArray();
        var errors = new JsonArray();

        string Resolve(string source) => source.StartsWith('$')
            ? refs.TryGetValue(source[1..], out var id) ? id : throw new ToolException($"Plan references {source} before it was created.")
            : source;

        foreach (var action in (plan["actions"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var type = action["type"]?.ToString();
            try
            {
                switch (type)
                {
                    case "ensure_time_average":
                    {
                        var source = Resolve(action["source"]!.ToString());
                        var seconds = (int)(Num(action["seconds"]) ?? throw new ToolException("ensure_time_average needs 'seconds'."));
                        var existing = bridge.FindTimeAverageSensor(source, seconds);
                        if (existing is not null)
                        {
                            refs[action["key"]!.ToString()] = existing;
                            log.Add($"reuse time average '{existing}' ({seconds}s of {source})");
                        }
                        else
                        {
                            var created = bridge.CreateTimeAverageSensor(UniqueSensorName(bridge, action["name"]!.ToString()), source, seconds);
                            refs[action["key"]!.ToString()] = created["id"]!.ToString();
                            log.Add($"created time average '{created["id"]}' ({seconds}s of {source})");
                        }
                        break;
                    }
                    case "ensure_mix":
                    {
                        var sources = (action["sources"] as JsonArray ?? []).Select(s => Resolve(s!.ToString())).ToList();
                        var fn = action["function"]?.ToString() ?? "Max";
                        var existing = bridge.FindMixSensor(sources, fn);
                        if (existing is not null)
                        {
                            refs[action["key"]!.ToString()] = existing;
                            log.Add($"reuse mix sensor '{existing}'");
                        }
                        else
                        {
                            var created = bridge.CreateMixSensor(UniqueSensorName(bridge, action["name"]!.ToString()), sources, fn);
                            refs[action["key"]!.ToString()] = created["id"]!.ToString();
                            log.Add($"created mix sensor '{created["id"]}' ({fn} of {string.Join(", ", sources)})");
                        }
                        break;
                    }
                    case "upsert_curve":
                    {
                        var name = action["name"]!.ToString();
                        var curveType = action["curveType"]?.ToString() ?? "graph";
                        var change = CurveChange(action, Resolve);
                        var expected = curveType == "flat" ? "FlatFanCurve" : "GraphFanCurve";
                        var existingType = bridge.FanCurveKind(name);
                        if (existingType is null)
                        {
                            bridge.CreateFanCurve(name, curveType, change);
                            log.Add($"created {curveType} curve '{name}'");
                        }
                        else if (existingType == expected)
                        {
                            bridge.UpdateFanCurve(name, change);
                            log.Add($"updated {curveType} curve '{name}'");
                        }
                        else
                        {
                            throw new ToolException($"A curve named '{name}' exists with a different type ({existingType}); rename or delete it first.");
                        }
                        break;
                    }
                    case "assign":
                    {
                        var control = action["controlId"]!.ToString();
                        var tuning = Tuning(action);
                        var min = tuning.MinimumPercent ?? 0;
                        if (min > 0 && min < safetyFloor)
                        {
                            log.Add($"'{action["controlName"]}': minimum {min} % raised to the configured safety floor of {safetyFloor} %");
                            min = safetyFloor;
                            tuning = tuning with { MinimumPercent = safetyFloor };
                        }
                        bridge.SetAutomatic(control, action["curve"]!.ToString());
                        bridge.UpdateControlTuning(control, tuning);
                        log.Add($"'{action["controlName"]}' -> '{action["curve"]}' (min {min} %, offset {tuning.Offset}, step up/down {tuning.StepUp}/{tuning.StepDown})");
                        break;
                    }
                    default:
                        throw new ToolException($"Unknown action type '{type}'.");
                }
            }
            catch (Exception e)
            {
                errors.Add($"{type} {action["name"] ?? action["controlName"]}: {e.Message}");
            }
        }

        // Read every assigned control back: a setting that did not arrive must not go unnoticed (it once left fans at 0 %).
        try
        {
            foreach (var m in Mismatches(plan["actions"] as JsonArray ?? [], bridge.Controls(true))) errors.Add(m);
        }
        catch (Exception e)
        {
            errors.Add($"could not read the controls back to verify the plan: {e.Message}");
        }

        return new JsonObject
        {
            ["applied"] = errors.Count == 0,
            ["restorePoint"] = restorePoint["id"]?.DeepClone(),
            ["log"] = log,
            ["errors"] = errors,
            ["note"] = errors.Count == 0
                ? "Applied in memory only. Validate under real load (start_measurement), then save_config if the user is happy; restore_restore_point undoes everything."
                : "Some actions failed; the rest was applied. restore_restore_point undoes everything.",
        };
    }

    private static string UniqueSensorName(EngineBridge bridge, string name)
    {
        var existing = bridge.Temperatures(true).OfType<JsonObject>().Select(t => t["name"]?.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!existing.Contains(name)) return name;
        for (var i = 2; i < 100; i++)
            if (!existing.Contains($"{name} {i}")) return $"{name} {i}";
        return $"{name} {Guid.NewGuid():N}"[..40];
    }

    /// <summary>Planned control settings that the live controls do not show (compared after applying).</summary>
    internal static List<string> Mismatches(JsonArray actions, JsonArray controls)
    {
        var byId = controls.OfType<JsonObject>().Where(c => c["id"] is not null)
            .GroupBy(c => c["id"]!.ToString(), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var a in actions.OfType<JsonObject>().Where(a => a["type"]?.ToString() == "assign"))
        {
            var id = a["controlId"]?.ToString();
            if (id is null || !byId.TryGetValue(id, out var c)) continue; // a missing control already failed while applying
            var name = a["controlName"]?.ToString() ?? id;
            void Compare(string planKey, string liveKey)
            {
                if (Num(a[planKey]) is not { } want) return;
                var have = Num(c[liveKey]);
                if (have is null || Math.Abs(have.Value - want) > 0.5)
                    result.Add($"'{name}': {planKey} is {(have is null ? "unknown" : have.Value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture))}, planned {want.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)}.");
            }
            Compare("minimum_percent", "minimumPercent");
            Compare("offset", "offset");
            Compare("step_up", "stepUp");
            Compare("step_down", "stepDown");
            Compare("start", "start");
            Compare("stop", "stop");
            if (a["curve"]?.ToString() is { } curve && !string.Equals(c["fanCurve"]?.ToString(), curve, StringComparison.OrdinalIgnoreCase))
                result.Add($"'{name}': fan curve is '{c["fanCurve"]}', planned '{curve}'.");
        }
        return result;
    }

    /// <summary>The curve settings of an upsert_curve action.</summary>
    internal static FanCurveChange CurveChange(JsonObject action, Func<string, string> resolve) => new()
    {
        Points = (action["points"] as JsonArray)?.OfType<JsonArray>().Select(p => new CurvePoint(Num(p[0]) ?? 0, Num(p[1]) ?? 0)).ToList(),
        TemperatureSource = action["source"] is { } s ? resolve(s.ToString()) : null,
        HysteresisUp = Num(action["hysteresis_up"]),
        HysteresisDown = Num(action["hysteresis_down"]),
        ResponseTimeUp = (int?)Num(action["response_time_up"]),
        ResponseTimeDown = (int?)Num(action["response_time_down"]),
        IgnoreHysteresisAtLimits = action["ignore_hysteresis_at_limits"]?.GetValue<bool>(),
        Percent = (float?)Num(action["percent"]),
    };

    /// <summary>The control tuning of an assign action (minimum 0 when the plan has none).</summary>
    internal static ControlTuning Tuning(JsonObject action) => new(
        (int?)Num(action["step_up"]), (int?)Num(action["step_down"]), (int?)Num(action["start"]), (int?)Num(action["stop"]),
        (int)(Num(action["minimum_percent"]) ?? 0), (float?)Num(action["offset"]));

    /// <summary>
    /// Reads a number whatever CLR type backs the node. A plan built in memory holds ints and doubles; a parsed one holds
    /// JsonElements. JsonValue.TryGetValue&lt;double&gt; fails on an int-backed value, which once dropped every integer setting.
    /// </summary>
    internal static double? Num(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<float>(out var f)) return f;
        if (v.TryGetValue<decimal>(out var m)) return (double)m;
        if (v.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d)) return d;
        return null;
    }
}
