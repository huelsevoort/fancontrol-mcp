using System.Text.Json.Nodes;

namespace FanControl.MCP.Wizard;

/// <summary>
/// Post-processing of the baseline plan from the user's style answers (curve style, run-on) and the per-fan noise
/// thresholds of the listening test (<see cref="ListeningTest"/>). Runs over the finished plan actions, so the
/// curve shapes in <see cref="BaselinePlanner"/> stay the single source of the thermal end points.
///
/// - Stepped: each curve becomes plateaus (hold a speed, then jump at the midpoint to the next one) with small
///   hysteresis up (≤ 2 °C) and large hysteresis down (5-8 °C, from the run-on), as measured in issue #4.
/// - Run-on: response time down (short = goal default, medium ≥ 15 s, long ≥ 30 s).
/// - Noise caps: below the component's no-loss temperature a curve never exceeds what the user called "acceptable",
///   in the idle/light range not what they called "barely audible". The last point (100 % at the limit) is never capped.
/// </summary>
internal static class CurveStyle
{
    public const string Smooth = "smooth";
    public const string Stepped = "stepped";

    /// <summary>Response time down in seconds for the run-on answer.</summary>
    public static int ResponseDown(string? runOn, int goalDefault) => runOn switch
    {
        "long" => Math.Max(goalDefault, 30),
        "medium" => Math.Max(goalDefault, 15),
        _ => goalDefault,
    };

    /// <summary>Hysteresis down (°C) of stepped curves for the run-on answer.</summary>
    public static double SteppedHysteresisDown(string? runOn) => runOn switch { "long" => 8, "medium" => 6, _ => 5 };

    /// <summary>
    /// Turns a curve into plateaus: each point's speed is held until halfway to the next point, then the curve
    /// jumps to the next speed. End points stay where they were, so 100 % is still reached by the limit.
    /// </summary>
    public static List<(double T, double P)> Steps(IReadOnlyList<(double T, double P)> points)
    {
        var result = new List<(double T, double P)>();
        for (var i = 0; i < points.Count; i++)
        {
            var (t, p) = points[i];
            // A point already on the plateau before it adds nothing (except the end point).
            var onPlateau = result.Count > 0 && result[^1].P == p && i < points.Count - 1;
            if ((result.Count == 0 || result[^1].T < t) && !onPlateau) result.Add((t, p));
            if (i == points.Count - 1) break;
            var (nt, np) = points[i + 1];
            var gap = nt - t;
            if (np <= p || gap < 2) continue;
            var hold = t + Math.Floor(gap / 2);
            if (hold > t) result.Add((hold, p));
            if (hold + 1 < nt) result.Add((hold + 1, np));
        }
        return result;
    }

    /// <summary>
    /// Caps the quiet range of a curve: points up to <paramref name="quietUntil"/> at <paramref name="acceptable"/> %,
    /// points 15 °C or more below it at <paramref name="barely"/> %. Never below <paramref name="floor"/>; the last point is kept.
    /// </summary>
    public static List<(double T, double P)> CapQuiet(IReadOnlyList<(double T, double P)> points, double quietUntil, double? barely, double? acceptable, double floor)
    {
        var result = new List<(double T, double P)>();
        for (var i = 0; i < points.Count; i++)
        {
            var (t, p) = points[i];
            if (i < points.Count - 1 && t <= quietUntil)
            {
                double? cap = t <= quietUntil - 15 ? Min(barely, acceptable) : acceptable;
                if (cap is { } c) p = Math.Min(p, Math.Max(c, floor));
            }
            if (result.Count > 0) p = Math.Max(p, result[^1].P);
            result.Add((t, p));
        }
        return result;
    }

    private static double? Min(double? a, double? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);

    /// <summary>Applies style, run-on and noise caps to the plan's graph curves in place.</summary>
    /// <param name="quietUntil">Per curve name: temperature below which the component loses no performance.</param>
    public static void Apply(JsonArray actions, JsonObject profile, IReadOnlyDictionary<string, double> quietUntil, string lang, List<string> summary, List<string> warnings)
    {
        string S(string en, string de) => Loc.Say(lang, en, de);
        var style = SetupWizard.Get(profile, "goal.curveStyle")?.ToString() == Stepped ? Stepped : Smooth;
        var runOn = SetupWizard.Get(profile, "goal.runOn")?.ToString();
        var noise = NoiseByControl(profile);
        var capped = new List<string>();

        foreach (var curve in actions.OfType<JsonObject>().Where(a => a["type"]?.ToString() == "upsert_curve" && a["curveType"]?.ToString() == "graph"))
        {
            var name = curve["name"]!.ToString();
            var points = (curve["points"] as JsonArray ?? []).OfType<JsonArray>().Select(p => (T: p[0]!.GetValue<double>(), P: p[1]!.GetValue<double>())).ToList();
            if (points.Count < 2) continue;
            var zeroRpm = points[0].P == 0;
            var liquid = name == "MCP Radiator" && curve["source"]?.ToString()?.StartsWith('$') != true;

            // Noise caps: the quietest limit of all controls on this curve.
            var assigned = actions.OfType<JsonObject>().Where(a => a["type"]?.ToString() == "assign" && a["curve"]?.ToString() == name)
                .Select(a => noise.GetValueOrDefault(a["controlId"]?.ToString() ?? "")).OfType<Noise>().ToList();
            if (assigned.Count > 0 && quietUntil.TryGetValue(name, out var qu))
            {
                var barely = assigned.Select(n => n.Barely).Where(x => x is not null).DefaultIfEmpty(null).Min();
                var acceptable = assigned.Select(n => n.Acceptable).Where(x => x is not null).DefaultIfEmpty(null).Min();
                var floor = points.Where(p => p.P > 0).Select(p => p.P).DefaultIfEmpty(0).Min();
                var before = points;
                points = CapQuiet(points, qu, barely, acceptable, floor);
                if (!points.SequenceEqual(before))
                    capped.Add(S($"{name} ≤ {acceptable ?? barely:0} % below {qu:0} °C", $"{name} ≤ {acceptable ?? barely:0} % unter {qu:0} °C"));
                if ((acceptable ?? barely) is { } lim && lim < floor)
                    warnings.Add(S($"{name}: the fan was already louder than 'acceptable' at its lowest safe speed ({floor:0} %). The cap stops there; a quieter fan or better placement helps more than the curve.",
                                   $"{name}: Der Lüfter war schon bei seiner niedrigsten sicheren Drehzahl ({floor:0} %) lauter als „akzeptabel“. Die Kappung endet dort; ein leiserer Lüfter oder eine andere Position hilft hier mehr als die Kurve."));
            }

            var rtDown = curve["response_time_down"]?.GetValue<int>() ?? 0;
            if (style == Stepped)
            {
                points = Steps(points);
                if (!liquid)
                {
                    var up = curve["hysteresis_up"]?.GetValue<double>() ?? 2;
                    if (!zeroRpm) curve["hysteresis_up"] = Math.Min(up, 2);
                    curve["hysteresis_down"] = Math.Max(curve["hysteresis_down"]?.GetValue<double>() ?? 0, SteppedHysteresisDown(runOn));
                    curve["response_time_up"] = Math.Min(curve["response_time_up"]?.GetValue<int>() ?? 3, zeroRpm ? 15 : 3);
                }
            }
            curve["response_time_down"] = ResponseDown(runOn, rtDown);
            curve["points"] = new JsonArray(points.Select(p => (JsonNode)new JsonArray(p.T, p.P)).ToArray());
        }

        if (style == Stepped)
            summary.Add(S($"Stepped curves: fans hold plateaus, react within ~2 °C upward and only slow down after the temperature fell {SteppedHysteresisDown(runOn):0} °C.",
                          $"Stufenkurven: Die Lüfter halten Plateaus, reagieren nach oben schon bei ~2 °C und werden erst langsamer, wenn die Temperatur um {SteppedHysteresisDown(runOn):0} °C gefallen ist."));
        if (runOn is "medium" or "long")
            summary.Add(S($"Run-on: fans keep their speed for at least {ResponseDown(runOn, 0)} s after the load drops.",
                          $"Nachlauf: Die Lüfter halten ihre Drehzahl nach Lastende mindestens {ResponseDown(runOn, 0)} s."));
        if (capped.Count > 0)
            summary.Add(S($"Noise limits from the listening test: {string.Join("; ", capped)}; 100 % is still reached at the thermal limit. Validate with start_measurement.",
                          $"Lautstärkegrenzen aus dem Hörtest: {string.Join("; ", capped)}; 100 % wird an der thermischen Grenze weiterhin erreicht. Mit start_measurement prüfen."));
    }

    internal sealed record Noise(double? Barely, double? Acceptable, double? Loud);

    /// <summary>Listening test results from the profile: fans[].noise {barelyAudible, acceptable, loud}.</summary>
    internal static Dictionary<string, Noise> NoiseByControl(JsonObject profile)
    {
        var d = new Dictionary<string, Noise>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in (profile["fans"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (f["controlId"]?.ToString() is not { } id || f["noise"] is not JsonObject n) continue;
            d[id] = new Noise(Dbl(n["barelyAudible"]), Dbl(n["acceptable"]), Dbl(n["loud"]));
        }
        return d;
    }

    private static double? Dbl(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : n is JsonValue i && i.TryGetValue<int>(out var x) ? x : null;
}
