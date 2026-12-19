using System.Text.Json.Nodes;

namespace FanControl.MCP.Wizard;

/// <summary>
/// Classifies the temperature sensors of a finished measurement with an idle, a CPU-load and a GPU-load phase:
/// which ones are constant, impossible, noisy, and which follow the CPU, the GPU or both (case/ambient-like).
/// Heuristics, deliberately simple (all thresholds below are documented constants):
/// <list type="bullet">
/// <item>Phase level = mean of the last <see cref="TailFraction"/> of a phase (heat soak: case sensors rise slowly).</item>
/// <item>Rise = level(load phase) − level(idle phase). A sensor "follows" a load when the rise is at least
///   max(<see cref="MinRise"/>, 2 × its noise).</item>
/// <item>Noise = mean absolute change between consecutive samples inside a phase.</item>
/// <item>Constant = every sample within <see cref="ConstantRange"/>; a constant round value (multiple of 5, 0, 127, 255 …) is
///   most likely a limit/threshold or placeholder, not a measurement.</item>
/// <item>Impossible = any value below <see cref="MinPlausible"/> or above <see cref="MaxPlausible"/> °C.</item>
/// </list>
/// </summary>
internal static class SensorClassifier
{
    public const double ConstantRange = 0.15;   // °C: max − min below this over the whole measurement = constant
    public const double MinRise = 2.0;          // °C: smallest rise that counts as "follows the load"
    public const double NoisyDelta = 1.5;       // °C: mean |Δ| between consecutive samples above this = noisy/jumping
    public const double MinPlausible = -10;     // °C
    public const double MaxPlausible = 125;     // °C
    public const double TailFraction = 0.3;     // share of a phase used as its settled level
    public const int FullPhaseSamples = 10;     // samples per phase for full confidence; fewer scale it down (min. 30 %)
    private static readonly double[] Placeholders = [0, -1, 127, 128, 255, -127, -128];

    public sealed record Point(string Phase, IReadOnlyDictionary<string, double> Values);

    /// <param name="series">Samples in time order.</param>
    /// <param name="idle">Idle phase label; null = detect (name or lowest CPU+GPU load).</param>
    /// <param name="cpu">CPU-load phase label; null = detect (name or highest CPU-minus-GPU load).</param>
    /// <param name="gpu">GPU-load phase label; null = detect (name or highest GPU-minus-CPU load).</param>
    public static JsonObject Classify(IReadOnlyList<Point> series, string? idle = null, string? cpu = null, string? gpu = null)
    {
        if (series.Count == 0) throw new Mcp.ToolException("No samples recorded. Run start_measurement with temperature_sensors [\"*\"] first.");
        var phases = series.Select(p => p.Phase).Distinct().ToList();
        string? Check(string? label, string what) => label is null || phases.Contains(label) ? label
            : throw new Mcp.ToolException($"Unknown {what} phase '{label}'. Phases: {string.Join(", ", phases)}.");
        idle = Check(idle, "idle") ?? DetectPhase(series, phases, "idle");
        cpu = Check(cpu, "cpu") ?? DetectPhase(series, phases, "cpu");
        gpu = Check(gpu, "gpu") ?? DetectPhase(series, phases, "gpu");
        if (cpu == idle) cpu = null;
        if (gpu == idle || gpu == cpu) gpu = null;

        var keys = series.SelectMany(p => p.Values.Keys).Where(IsTemperature).Distinct().OrderBy(k => k == "cpu_temp_c" ? 0 : k == "gpu_temp_c" ? 1 : 2).ThenBy(k => k).ToList();
        double? RefRise(string key, string? phase) => Rise(series, key, idle, phase);
        var refCpu = RefRise("cpu_temp_c", cpu);
        var refGpu = RefRise("gpu_temp_c", gpu);

        var sensors = new JsonArray();
        foreach (var key in keys) sensors.Add(ClassifyOne(series, key, idle, cpu, gpu, refCpu, refGpu));

        var missing = new List<string>();
        if (idle is null) missing.Add("idle");
        if (cpu is null) missing.Add("CPU load");
        if (gpu is null) missing.Add("GPU load");
        return new JsonObject
        {
            ["phases"] = new JsonObject { ["idle"] = idle, ["cpuLoad"] = cpu, ["gpuLoad"] = gpu },
            ["reference"] = new JsonObject { ["cpuTempRise"] = Round(refCpu), ["gpuTempRise"] = Round(refGpu) },
            ["sensors"] = sensors,
            ["note"] = (missing.Count > 0 ? $"No {string.Join("/", missing)} phase found, so load response is only partly known. " : "") +
                       "Heuristics: rise = settled level (last 30 % of a phase) minus idle level; 'follows' needs ≥ 2 °C and twice the sensor's noise. " +
                       "Constant round values are usually limits or placeholders; don't use constant, impossible or noisy sensors as fan curve sources " +
                       "(a noisy one needs a time-average sensor first).",
        };
    }

    private static JsonObject ClassifyOne(IReadOnlyList<Point> series, string key, string? idle, string? cpu, string? gpu, double? refCpu, double? refGpu)
    {
        var vals = series.Where(p => p.Values.ContainsKey(key)).Select(p => p.Values[key]).ToList();
        var flags = new JsonArray();
        var min = vals.Min();
        var max = vals.Max();
        var noise = Noise(series, key);
        var name = key.StartsWith("temp ", StringComparison.Ordinal) ? key[5..] : key;
        var o = new JsonObject
        {
            ["sensor"] = name,
            ["samples"] = vals.Count,
            ["min"] = Round(min), ["max"] = Round(max), ["noise"] = Round(noise),
        };

        string cls, role;
        double conf;
        var impossible = vals.Any(v => v < MinPlausible || v > MaxPlausible || double.IsNaN(v));
        if (impossible) flags.Add("impossible_value");
        if (vals.Count >= 3 && vals.All(v => Math.Abs(v - Math.Round(v)) < 1e-6) && Steps(vals) is >= 2) flags.Add("coarse_resolution");

        var isRef = key is "cpu_temp_c" or "gpu_temp_c";
        // A constant only means "stuck/pseudo" if the loads demonstrably heated the system (a reference rose);
        // without that, a real sensor may simply have had nothing to react to.
        var loadMoved = refCpu >= MinRise || refGpu >= MinRise;
        var constant = !isRef && max - min < ConstantRange && vals.Count >= 3;
        if (constant && !loadMoved) flags.Add("constant");

        if (constant && loadMoved)
        {
            var round = Math.Abs(min - Math.Round(min / 5) * 5) < 0.05 || Placeholders.Any(p => Math.Abs(min - p) < 0.05);
            flags.Add(round ? "constant_round_value" : "constant");
            cls = round ? "pseudo_sensor" : "stuck";
            role = round ? "Probably a limit/threshold or placeholder, not a measurement (constant round value)."
                         : "Not updating (stuck) or a disconnected probe.";
            conf = 0.9;
        }
        else if (impossible)
        {
            cls = "invalid";
            role = "Reports impossible values: disconnected probe, wrong scaling or not a temperature.";
            conf = 0.8;
        }
        else
        {
            var threshold = Math.Max(MinRise, 2 * noise);
            var dCpu = Rise(series, key, idle, cpu);
            var dGpu = Rise(series, key, idle, gpu);
            o["riseCpuLoad"] = Round(dCpu);
            o["riseGpuLoad"] = Round(dGpu);
            var fCpu = dCpu >= threshold;
            var fGpu = dGpu >= threshold;
            var noisy = noise >= NoisyDelta;
            if (noisy) flags.Add("noisy");

            if (isRef)
            {
                var own = key == "cpu_temp_c" ? dCpu : dGpu;
                cls = key == "cpu_temp_c" ? "follows_cpu" : "follows_gpu";
                role = (key == "cpu_temp_c" ? "CPU" : "GPU") + " temperature (reference)." + (own >= threshold ? ""
                    : own is null ? $" No {(key == "cpu_temp_c" ? "CPU" : "GPU")} load phase to confirm it." : " It did not rise under its own load: check the load phase.");
                conf = own >= threshold ? 0.95 : own is null ? 0.5 : 0.35;
            }
            else if (fCpu && fGpu)
            {
                cls = "follows_both";
                role = "Case/ambient-like (motherboard, chipset or air near the GPU): good source for case fans.";
                conf = 0.7;
            }
            else if (fCpu)
            {
                cls = "follows_cpu";
                var ratio = refCpu is > 0 ? dCpu!.Value / refCpu.Value : 0;
                role = ratio >= 0.7 ? "Tracks the CPU closely: CPU die/package or socket sensor."
                                    : "Warms with CPU load, but slower/less than the CPU: VRM, socket area or CPU-side motherboard sensor.";
                conf = 0.75;
            }
            else if (fGpu)
            {
                cls = "follows_gpu";
                var ratio = refGpu is > 0 ? dGpu!.Value / refGpu.Value : 0;
                role = ratio >= 0.7 ? "Tracks the GPU closely: a GPU sensor (core, hotspot or memory)."
                                    : "Warms with GPU load only: PCIe slot area, chipset under the GPU or GPU exhaust air.";
                conf = 0.75;
            }
            else if (noisy)
            {
                cls = "noisy";
                role = "Jumps around without following load: unreliable, avoid as a fan curve source (or smooth it with a time-average sensor).";
                conf = 0.7;
            }
            else
            {
                cls = dCpu is null && dGpu is null ? "unknown" : "unresponsive";
                role = cls == "unknown" ? "No load phases to compare against."
                                        : "Hardly reacts to CPU or GPU load: room/intake ambient, storage or a sensor far from heat sources.";
                if (constant) role += " Constant during the whole measurement, but the loads did not heat the system enough to call it stuck.";
                conf = constant ? 0.3 : 0.5;
            }

            // Confidence: needs both load phases, clear margins, enough samples; noise lowers it.
            if (cls is "follows_both" or "follows_cpu" or "follows_gpu" or "unresponsive" && !isRef)
            {
                if (dCpu is null || dGpu is null) conf -= 0.25;
                else if (Math.Min(Math.Abs(dCpu.Value - threshold), Math.Abs(dGpu.Value - threshold)) >= threshold) conf += 0.15;
                if (noisy) conf -= 0.2;
            }
        }

        // Few samples per phase make every verdict shaky.
        var perPhase = SamplesPerPhase(series, key, [idle, cpu, gpu]);
        o["samplesPerPhase"] = perPhase;
        if (perPhase < FullPhaseSamples) conf *= Math.Max(0.3, (double)perPhase / FullPhaseSamples);

        o["class"] = cls;
        o["role"] = role;
        o["confidence"] = Math.Round(Math.Clamp(conf, 0.1, 1), 2);
        o["flags"] = flags;
        o["usableAsCurveSource"] = cls is not ("pseudo_sensor" or "stuck" or "invalid" or "noisy") && !flags.Any(f => f!.ToString() == "noisy");
        return o;
    }

    /// <summary>Fewest samples of <paramref name="key"/> in any of the used phases (all phases if none was identified).</summary>
    private static int SamplesPerPhase(IReadOnlyList<Point> series, string key, string?[] phases)
    {
        var used = phases.OfType<string>().ToList();
        var counts = series.Where(p => p.Values.ContainsKey(key) && (used.Count == 0 || used.Contains(p.Phase)))
            .GroupBy(p => p.Phase).Select(g => g.Count()).ToList();
        return counts.Count == 0 ? 0 : counts.Min();
    }

    private static bool IsTemperature(string key) => key is "cpu_temp_c" or "gpu_temp_c" || key.StartsWith("temp ", StringComparison.Ordinal);

    /// <summary>Settled level of a phase minus settled idle level; null without both phases or samples.</summary>
    internal static double? Rise(IReadOnlyList<Point> series, string key, string? idle, string? load)
    {
        if (idle is null || load is null) return null;
        var a = Level(series, key, idle);
        var b = Level(series, key, load);
        return a is null || b is null ? null : b - a;
    }

    private static double? Level(IReadOnlyList<Point> series, string key, string phase)
    {
        var vals = series.Where(p => p.Phase == phase && p.Values.ContainsKey(key)).Select(p => p.Values[key]).ToList();
        if (vals.Count == 0) return null;
        var take = Math.Max(1, (int)Math.Ceiling(vals.Count * TailFraction));
        return vals.Skip(vals.Count - take).Average();
    }

    /// <summary>Mean absolute change between consecutive samples of the same phase.</summary>
    private static double Noise(IReadOnlyList<Point> series, string key)
    {
        var deltas = new List<double>();
        for (var i = 1; i < series.Count; i++)
            if (series[i].Phase == series[i - 1].Phase && series[i].Values.TryGetValue(key, out var b) && series[i - 1].Values.TryGetValue(key, out var a))
                deltas.Add(Math.Abs(b - a));
        return deltas.Count == 0 ? 0 : deltas.Average();
    }

    /// <summary>Smallest non-zero step between distinct values (resolution).</summary>
    private static double? Steps(List<double> vals)
    {
        var d = vals.Distinct().OrderBy(v => v).ToList();
        return d.Count < 2 ? null : d.Zip(d.Skip(1)).Select(z => z.Second - z.First).Min();
    }

    /// <summary>Phase by name first (idle/leerlauf, cpu/prime/cinebench, gpu/furmark/game), else by recorded load.</summary>
    internal static string? DetectPhase(IReadOnlyList<Point> series, List<string> phases, string kind)
    {
        string[] words = kind switch
        {
            "idle" => ["idle", "leerlauf", "ruhe", "desktop"],
            "cpu" => ["cpu", "prime", "cinebench", "y-cruncher", "occt cpu"],
            _ => ["gpu", "furmark", "3dmark", "game", "spiel", "timespy", "time spy", "superposition"],
        };
        var byName = phases.Where(p => words.Any(w => p.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
        // "CPU+GPU" style labels name both: prefer a label that names only this kind.
        string[] others = kind == "cpu" ? ["gpu"] : kind == "gpu" ? ["cpu"] : ["cpu", "gpu", "load", "last"];
        var exclusive = byName.Where(p => !others.Any(w => p.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
        if (exclusive.Count > 0) return exclusive[0];
        if (byName.Count > 0 && kind == "idle") return byName[0];

        double? Avg(string phase, string metric)
        {
            var v = series.Where(p => p.Phase == phase && p.Values.ContainsKey(metric)).Select(p => p.Values[metric]).ToList();
            return v.Count == 0 ? null : v.Average();
        }
        var loads = phases.Select(p => (Phase: p, Cpu: Avg(p, "cpu_load_pct"), Gpu: Avg(p, "gpu_load_pct")))
            .Where(x => x.Cpu is not null || x.Gpu is not null)
            .Select(x => (x.Phase, Cpu: x.Cpu ?? 0, Gpu: x.Gpu ?? 0)).ToList();
        if (loads.Count < 2) return null;
        return kind switch
        {
            "idle" => loads.MinBy(x => x.Cpu + x.Gpu).Phase,
            "cpu" => loads.Where(x => x.Cpu >= 40 && x.Cpu - x.Gpu >= 20).OrderByDescending(x => x.Cpu - x.Gpu).Select(x => x.Phase).FirstOrDefault(),
            _ => loads.Where(x => x.Gpu >= 40 && x.Gpu - x.Cpu >= 20).OrderByDescending(x => x.Gpu - x.Cpu).Select(x => x.Phase).FirstOrDefault(),
        };
    }

    private static double? Round(double? v) => v is null ? null : Math.Round(v.Value, 1);
}
