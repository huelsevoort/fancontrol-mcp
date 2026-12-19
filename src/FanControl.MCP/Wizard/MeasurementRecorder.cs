using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using FanControl.Domain;
using FanControl.MCP.Engine;
using FanControl.MCP.Mcp;
using FanControl.Serializable.Interfaces;

namespace FanControl.MCP.Wizard;

/// <summary>
/// Records temperatures, fan speeds, control outputs and load/clock/power while the user runs a real workload,
/// split into labelled phases (A/B testing of fan settings). An optional guard restores a restore point when a
/// temperature limit is crossed. Runs on its own timer, independent of the MCP client.
/// </summary>
internal sealed class MeasurementRecorder : IDisposable
{
    private const int MaxSamples = 4000;

    private readonly Func<EngineBridge?> _bridge;
    private readonly Action<string> _log;
    private readonly object _lock = new();
    private readonly List<Sample> _samples = [];
    private readonly List<JsonObject> _events = [];
    private Timer? _timer;
    private DateTime _started;
    private DateTime _endsAt;
    private string _phase = "";
    private Guard? _guard;
    private Keys? _keys;
    private int _sampling;
    private readonly string? _nvidiaSmi;
    private bool _hwinfoFailing;

    private readonly string? _directoryOverride;
    private string? _directory;
    private MeasurementFile? _file;
    private string? _fileError;

    /// <summary>Phases shorter than this under load are flagged: a case needs ~10–15 min to heat-soak.</summary>
    internal const int HeatSoakSeconds = 600;

    internal sealed record Sample(DateTime Time, string Phase, Dictionary<string, double> Values, string? GpuThrottle);
    private sealed record Guard(double CpuMax, double GpuMax, string RestorePointId);
    private sealed record Keys(string? CpuTemp, string? GpuTemp, IReadOnlyList<(string Id, string Name)> Fans, IReadOnlyList<string> CpuClocks, string? CpuEffective,
        string? CpuLoad, string? GpuLoad, string? GpuClock, string? GpuPower, string? CpuPower)
    {
        /// <summary>Further temperatures recorded as "temp NAME": the caller's list, or every sensor a fan curve reads.</summary>
        public IReadOnlyList<(string Id, string Name)> Temps { get; init; } = [];

        /// <summary>HWiNFO shared-memory readings recorded as "hwinfo LABEL [UNIT]" (only when the caller asked for them).</summary>
        public IReadOnlyList<(string Id, string Name)> HwInfo { get; init; } = [];
    }

    public MeasurementRecorder(Func<EngineBridge?> bridge, Action<string> log, string? directory = null)
    {
        _bridge = bridge;
        _log = log;
        _directoryOverride = directory;
        var smi = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
        _nvidiaSmi = File.Exists(smi) ? smi : null;
    }

    public bool Running { get { lock (_lock) return _timer is not null; } }

    /// <summary>Folder of the measurement CSV files (resolved on first use).</summary>
    public string? MeasurementDirectory => _directory ??= MeasurementFile.ResolveDirectory(_directoryOverride);

    public JsonObject Start(string phase, int intervalSeconds, int maxMinutes, double? cpuMax, double? gpuMax, bool guard,
        IReadOnlyList<string>? temperatureSensors = null, IReadOnlyList<string>? hwinfoReadings = null)
    {
        var bridge = _bridge() ?? throw new ToolException("FanControl engine not reachable.");
        intervalSeconds = Math.Clamp(intervalSeconds, 2, 60);
        maxMinutes = Math.Clamp(maxMinutes, 1, 180);

        var temps = bridge.Temperatures(false);
        var detection = HardwareDetector.Detect(temps, bridge.Fans(false), bridge.Controls(false),
            bridge.HardwareSensorsJson(BackendSensorType.UsagePercent, BackendSensorType.Frequency, BackendSensorType.Power), []);
        var keys = BuildKeys(detection, bridge);
        var allTemps = bridge.Temperatures(true).OfType<JsonObject>()
            .Select(t => (Id: t["id"]?.ToString() ?? "", Name: t["name"]?.ToString() ?? t["id"]?.ToString() ?? "")).Where(t => t.Id.Length > 0).ToList();
        var wanted = temperatureSensors is not null && temperatureSensors.Contains("*")
            ? allTemps.Select(t => t.Id).ToList()   // "*": every temperature sensor, hidden ones included (classify_sensors)
            : temperatureSensors ?? CurveSources(bridge.FanCurves());
        var unknown = wanted.Where(id => allTemps.All(t => !string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase))).ToList();
        if (temperatureSensors is not null && unknown.Count > 0)
            throw new ToolException($"Unknown temperature sensor(s): {string.Join(", ", unknown)}. See list_temperatures (include_hidden).");
        keys = keys with
        {
            Temps = Named(wanted.Where(id => !string.Equals(id, keys.CpuTemp, StringComparison.OrdinalIgnoreCase)
                                             && !string.Equals(id, keys.GpuTemp, StringComparison.OrdinalIgnoreCase)
                                             && unknown.All(u => u != id))
                .Select(id => allTemps.First(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase))).ToList()),
        };
        if (hwinfoReadings is { Count: > 0 })
        {
            // Fails here, before anything is recorded, when HWiNFO is not running or shared memory is off.
            var hwinfo = HwInfoSharedMemory.Resolve(HwInfoSharedMemory.Read(), hwinfoReadings);
            keys = keys with { HwInfo = Named(hwinfo.Select(r => (r.Id, HwInfoSharedMemory.MetricName(r)))) };
        }

        Guard? g = null;
        if (guard)
        {
            var cpuLimit = cpuMax ?? Num(detection["cpu"]?["limits"]?["alarm"]) ?? 92;
            var dgpu = (detection["gpus"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(x => x["integrated"]?.GetValue<bool>() != true);
            var gpuLimit = gpuMax ?? Num(dgpu?["limits"]?["alarm"]) ?? 86;
            var rp = bridge.CreateRestorePoint($"before measurement '{phase}'", automatic: true);
            g = new Guard(cpuLimit, gpuLimit, rp["id"]!.ToString());
        }

        var started = DateTime.Now;
        MeasurementFile? file = null;
        string? fileError = null;
        try { file = MeasurementFile.Create(MeasurementDirectory ?? throw new IOException("no writable measurement folder"), Columns(keys, bridge), started); }
        catch (Exception e) { fileError = e.Message; _log($"Could not create measurement file in {MeasurementDirectory}: {e.Message}"); }

        lock (_lock)
        {
            _timer?.Dispose();
            _file?.Dispose();
            _file = file;
            _fileError = fileError;
            _samples.Clear();
            _events.Clear();
            _keys = keys;
            _hwinfoFailing = false;
            _guard = g;
            _phase = string.IsNullOrWhiteSpace(phase) ? "A" : Label(phase);
            _started = started;
            _endsAt = _started.AddMinutes(maxMinutes);
            _timer = new Timer(_ => Tick(), null, TimeSpan.Zero, TimeSpan.FromSeconds(intervalSeconds));
        }
        AddEvent("start", $"phase '{_phase}'");
        return Status();
    }

    public JsonObject MarkPhase(string phase)
    {
        if (!Running) throw new ToolException("No measurement is running. Call start_measurement first.");
        lock (_lock) _phase = string.IsNullOrWhiteSpace(phase) ? $"phase {DateTime.Now:HHmmss}" : Label(phase);
        AddEvent("phase", _phase);
        return Status();
    }

    public JsonObject Stop()
    {
        lock (_lock) { _timer?.Dispose(); _timer = null; _file?.Dispose(); }
        AddEvent("stop", "");
        return Status();
    }

    /// <summary>The CSV columns after time/phase/gpu_limit_reason: every metric <see cref="Tick"/> can produce with these keys.</summary>
    private List<string> Columns(Keys keys, EngineBridge bridge)
    {
        var cols = new List<string>();
        if (keys.CpuTemp is not null) cols.Add("cpu_temp_c");
        if (keys.GpuTemp is not null) cols.Add("gpu_temp_c");
        if (keys.CpuClocks.Count > 0) cols.AddRange(["cpu_clock_mhz", "cpu_clock_max_mhz"]);
        if (keys.CpuEffective is not null) cols.Add("cpu_effective_clock_mhz");
        if (keys.CpuLoad is not null) cols.Add("cpu_load_pct");
        if (keys.CpuPower is not null) cols.Add("cpu_power_w");
        if (keys.GpuClock is not null || _nvidiaSmi is not null) cols.Add("gpu_clock_mhz");
        if (keys.GpuLoad is not null || _nvidiaSmi is not null) cols.Add("gpu_load_pct");
        if (keys.GpuPower is not null || _nvidiaSmi is not null) cols.Add("gpu_power_w");
        cols.AddRange(keys.Temps.Select(t => $"temp {t.Name}"));
        cols.AddRange(keys.Fans.Select(f => $"rpm {f.Name}"));
        cols.AddRange(keys.HwInfo.Select(h => HwInfoKey(h.Name)).Where(n => !cols.Contains(n)));
        foreach (var c in bridge.Controls(true).OfType<JsonObject>())
            if (c["name"]?.ToString() is { } n && !cols.Contains($"pct {n}")) cols.Add($"pct {n}");
        return cols;
    }

    public JsonObject Status()
    {
        lock (_lock)
        {
            return new JsonObject
            {
                ["running"] = _timer is not null,
                ["phase"] = _phase,
                ["started"] = _started == default ? null : _started.ToString("HH:mm:ss"),
                ["endsAt"] = _timer is null ? null : _endsAt.ToString("HH:mm:ss"),
                ["samples"] = _samples.Count,
                ["file"] = _file?.Path,
                ["fileError"] = _fileError,
                ["guard"] = _guard is null ? null : new JsonObject { ["cpuMax"] = _guard.CpuMax, ["gpuMax"] = _guard.GpuMax, ["restorePoint"] = _guard.RestorePointId },
                ["sources"] = _keys is null ? null : new JsonObject
                {
                    ["cpuTemperature"] = _keys.CpuTemp, ["gpuTemperature"] = _keys.GpuTemp,
                    ["temperatures"] = new JsonArray(_keys.Temps.Select(t => (JsonNode)JsonValue.Create(t.Id)!).ToArray()),
                    ["fans"] = _keys.Fans.Count,
                    ["hwinfo"] = _keys.HwInfo.Count == 0 ? null : new JsonArray(_keys.HwInfo.Select(h => (JsonNode)JsonValue.Create(h.Id)!).ToArray()),
                    ["cpuClocks"] = _keys.CpuClocks.Count, ["gpu"] = _nvidiaSmi is not null ? "nvidia-smi" : _keys.GpuClock is not null ? "FanControl sensors" : "temperature only",
                },
                ["events"] = new JsonArray(_events.Select(e => (JsonNode)e.DeepClone()).ToArray()),
            };
        }
    }

    /// <summary>
    /// Per-phase averages/maxima of the measurement in memory, or of a saved CSV (<paramref name="file"/>: "latest", a file
    /// name from the measurement folder). The first <paramref name="skipSeconds"/> of every phase are ignored (settling), or what
    /// <paramref name="skipFor"/> returns for a phase label.
    /// </summary>
    public JsonObject Summary(int skipSeconds, string? file = null, Func<string, int>? skipFor = null)
    {
        if (!string.IsNullOrWhiteSpace(file))
        {
            var path = MeasurementFile.Find(MeasurementDirectory, file);
            var rows = MeasurementFile.Read(path).Select(r => new Sample(r.Time, r.Phase, r.Values, r.GpuThrottle)).ToList();
            var fromFile = Summarize(rows, skipSeconds, null, skipFor);
            fromFile["file"] = path;
            return fromFile;
        }
        List<Sample> samples;
        string? running;
        lock (_lock) { samples = [.. _samples]; running = _timer is not null ? _phase : null; }
        var result = Summarize(samples, skipSeconds, running, skipFor);
        var status = Status();
        result["file"] = status["file"]?.DeepClone();
        if (samples.Count == 0)
            result["savedFiles"] = new JsonArray(MeasurementFile.List(MeasurementDirectory).Take(5).Select(f => (JsonNode)JsonValue.Create(f.Name)!).ToArray());
        result["status"] = status;
        return result;
    }

    /// <summary>The per-phase summary of <paramref name="samples"/>; <paramref name="runningPhase"/> is the phase still being recorded, if any.</summary>
    internal static JsonObject Summarize(List<Sample> samples, int skipSeconds, string? runningPhase, Func<string, int>? skipFor = null)
    {
        // Recorded time per phase: gaps between consecutive samples of the same phase (a re-run phase adds up, pauses do not).
        var durations = new Dictionary<string, double>();
        for (var i = 1; i < samples.Count; i++)
        {
            var gap = (samples[i].Time - samples[i - 1].Time).TotalSeconds;
            if (samples[i].Phase == samples[i - 1].Phase && gap is > 0 and < 300)
                durations[samples[i].Phase] = durations.GetValueOrDefault(samples[i].Phase) + gap;
        }

        var phases = new JsonArray();
        var hints = new JsonArray();
        foreach (var group in samples.GroupBy(s => s.Phase))
        {
            var list = group.ToList();
            var start = list[0].Time;
            var skip = skipFor?.Invoke(group.Key) ?? skipSeconds;
            var settled = list.Where(s => (s.Time - start).TotalSeconds >= skip).ToList();
            if (settled.Count == 0) settled = list;
            var keys = settled.SelectMany(s => s.Values.Keys).Distinct().OrderBy(k => Order(k)).ThenBy(k => k);
            var metrics = new JsonObject();
            foreach (var k in keys)
            {
                var vals = settled.Where(s => s.Values.ContainsKey(k)).Select(s => s.Values[k]).ToList();
                if (vals.Count == 0) continue;
                metrics[k] = new JsonObject { ["avg"] = Math.Round(vals.Average(), 1), ["max"] = Math.Round(vals.Max(), 1), ["min"] = Math.Round(vals.Min(), 1) };
            }
            var throttled = settled.Where(s => s.GpuThrottle is not null and not "none" and not "idle").GroupBy(s => s.GpuThrottle!).ToList();
            var seconds = durations.GetValueOrDefault(group.Key);
            var load = new[] { "cpu_load_pct", "gpu_load_pct" }.Select(k => (metrics[k]?["avg"] as JsonValue)?.GetValue<double>() ?? 0).Max();
            string? hint = null;
            if (seconds < HeatSoakSeconds && load >= 30)
            {
                var min = (seconds / 60).ToString("0.#", CultureInfo.InvariantCulture);
                hint = group.Key == runningPhase
                    ? $"Phase '{group.Key}' has run {min} min under load so far: keep the same load for at least {HeatSoakSeconds / 60} min before comparing (heat soak)."
                    : $"Phase '{group.Key}' ran only {min} min under load: the case needs ~10–15 min to heat-soak, so its temperatures are probably too low. Repeat it for at least {HeatSoakSeconds / 60} min before drawing conclusions.";
                hints.Add(hint);
            }
            phases.Add(new JsonObject
            {
                ["phase"] = group.Key,
                ["from"] = start.ToString("HH:mm:ss"),
                ["to"] = list[^1].Time.ToString("HH:mm:ss"),
                ["minutes"] = Math.Round(seconds / 60, 1),
                ["samplesUsed"] = settled.Count,
                ["skippedSeconds"] = skip,
                ["metrics"] = metrics,
                ["gpuLimitReasons"] = new JsonObject(throttled.Select(t => KeyValuePair.Create(t.Key, (JsonNode?)JsonValue.Create(t.Count())))),
                ["hint"] = hint,
            });
        }
        return new JsonObject
        {
            ["phases"] = phases,
            ["hints"] = hints,
            ["note"] = "Compare phases under the same workload. Temperature-driven clock loss shows as lower cpu_clock_mhz/gpu_clock_mhz at similar load; " +
                       "gpuLimitReasons 'power' means the GPU is power-limited (fans cannot help), 'thermal' means it is too hot.",
        };
    }

    /// <summary>Sensor roles from the recorded idle / CPU-load / GPU-load phases (see <see cref="SensorClassifier"/>).</summary>
    public JsonObject Classify(string? idle, string? cpu, string? gpu)
    {
        List<SensorClassifier.Point> series;
        lock (_lock) series = _samples.Select(s => new SensorClassifier.Point(s.Phase, s.Values)).ToList();
        var result = SensorClassifier.Classify(series, idle, cpu, gpu);
        result["status"] = Status();
        return result;
    }

    public void Dispose()
    {
        lock (_lock) { _timer?.Dispose(); _timer = null; _file?.Dispose(); }
    }

    // ------------------------------------------------------------------ sampling

    private void Tick()
    {
        if (Interlocked.Exchange(ref _sampling, 1) == 1) return; // previous tick still running
        try
        {
            if (DateTime.Now > _endsAt) { Stop(); AddEvent("auto-stop", "maximum duration reached"); return; }
            var bridge = _bridge();
            var keys = _keys;
            if (bridge is null || keys is null) return;

            var values = new Dictionary<string, double>();
            var temps = bridge.Temperatures(true).OfType<JsonObject>().ToDictionary(t => t["id"]!.ToString(), t => Num(t["value"]), StringComparer.OrdinalIgnoreCase);
            if (keys.CpuTemp is not null && temps.GetValueOrDefault(keys.CpuTemp) is { } ct) values["cpu_temp_c"] = ct;
            if (keys.GpuTemp is not null && temps.GetValueOrDefault(keys.GpuTemp) is { } gt) values["gpu_temp_c"] = gt;
            foreach (var (id, name) in keys.Temps)
                if (temps.GetValueOrDefault(id) is { } tv) values[$"temp {name}"] = tv;
            // The guard only needs CPU/GPU temperature: check it before the optional sources, so a failing one can never skip it.
            CheckGuard(bridge, values);

            var fans = bridge.Fans(true).OfType<JsonObject>().ToDictionary(f => f["id"]!.ToString(), f => Num(f["value"]), StringComparer.OrdinalIgnoreCase);
            foreach (var (id, name) in keys.Fans)
                if (fans.GetValueOrDefault(id) is { } rpm) values[$"rpm {name}"] = rpm;
            foreach (var c in bridge.Controls(true).OfType<JsonObject>())
                if (Num(c["currentPercent"]) is { } pct) values[$"pct {c["name"]}"] = pct;

            var hw = bridge.HardwareSensors(BackendSensorType.UsagePercent, BackendSensorType.Frequency, BackendSensorType.Power)
                .ToDictionary(s => s.Identifier, s => s.Value, StringComparer.OrdinalIgnoreCase);
            var clocks = keys.CpuClocks.Select(k => hw.GetValueOrDefault(k)).Where(v => v is > 0).Select(v => (double)v!.Value).ToList();
            if (clocks.Count > 0) { values["cpu_clock_mhz"] = clocks.Average(); values["cpu_clock_max_mhz"] = clocks.Max(); }
            if (keys.CpuEffective is not null && hw.GetValueOrDefault(keys.CpuEffective) is { } ce) values["cpu_effective_clock_mhz"] = ce;
            if (keys.CpuLoad is not null && hw.GetValueOrDefault(keys.CpuLoad) is { } cl) values["cpu_load_pct"] = cl;
            if (keys.CpuPower is not null && hw.GetValueOrDefault(keys.CpuPower) is { } cp) values["cpu_power_w"] = cp;
            if (keys.GpuLoad is not null && hw.GetValueOrDefault(keys.GpuLoad) is { } gl) values["gpu_load_pct"] = gl;
            if (keys.GpuClock is not null && hw.GetValueOrDefault(keys.GpuClock) is { } gc) values["gpu_clock_mhz"] = gc;
            if (keys.GpuPower is not null && hw.GetValueOrDefault(keys.GpuPower) is { } gp) values["gpu_power_w"] = gp;

            if (keys.HwInfo.Count > 0) ReadHwInfo(keys, values);

            string? throttle = null;
            if (_nvidiaSmi is not null && QueryNvidia() is { } nv)
            {
                values["gpu_load_pct"] = nv.Util;
                values["gpu_clock_mhz"] = nv.Clock;
                values["gpu_power_w"] = nv.Power;
                throttle = nv.Throttle;
            }

            string phase;
            MeasurementFile? file;
            var now = DateTime.Now;
            lock (_lock)
            {
                phase = _phase;
                file = _file;
                _samples.Add(new Sample(now, phase, values, throttle));
                if (_samples.Count > MaxSamples) _samples.RemoveAt(0);
            }
            try { file?.Append(now, phase, values, throttle); }
            catch (Exception e) { _log($"Measurement file write failed: {e.Message}"); }
        }
        catch (Exception e)
        {
            _log($"Measurement sample failed: {e.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _sampling, 0);
        }
    }

    private void CheckGuard(EngineBridge bridge, Dictionary<string, double> values)
    {
        Guard? g;
        lock (_lock) g = _guard;
        if (g is null) return;
        var cpu = values.GetValueOrDefault("cpu_temp_c");
        var gpu = values.GetValueOrDefault("gpu_temp_c");
        if (cpu < g.CpuMax && gpu < g.GpuMax) return;

        lock (_lock) { _guard = null; _phase = "SAFETY restore"; }
        try
        {
            bridge.Restore(g.RestorePointId);
            AddEvent("guard", $"CPU {cpu:0.#} °C / GPU {gpu:0.#} °C reached the limit ({g.CpuMax:0}/{g.GpuMax:0} °C): settings restored from {g.RestorePointId}.");
        }
        catch (Exception e)
        {
            AddEvent("guard-error", $"Limit reached but restore failed: {e.Message}");
        }
    }

    private void ReadHwInfo(Keys keys, Dictionary<string, double> values)
    {
        var error = CollectHwInfo(HwInfoSharedMemory.Read, keys.HwInfo, values);
        // HWiNFO closed or its free 12-hour shared memory window ended: keep measuring everything else, say so once.
        if (error is not null && !_hwinfoFailing) { _hwinfoFailing = true; AddEvent("hwinfo", error); }
        else if (error is null && _hwinfoFailing) { _hwinfoFailing = false; AddEvent("hwinfo", "HWiNFO readings available again."); }
    }

    /// <summary>Adds the selected HWiNFO readings to <paramref name="values"/>; never throws, returns the error text instead.</summary>
    /// <summary>Metric key of a HWiNFO reading, the same in samples, summaries and CSV columns.</summary>
    internal static string HwInfoKey(string name) => $"hwinfo {name}";

    internal static string? CollectHwInfo(Func<HwInfoSharedMemory.Snapshot> read, IReadOnlyList<(string Id, string Name)> wanted, Dictionary<string, double> values)
    {
        try
        {
            var byId = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in read().Readings) byId.TryAdd(r.Id, r.Value); // first wins if HWiNFO ever repeats an id
            foreach (var (id, name) in wanted)
                if (byId.TryGetValue(id, out var v) && double.IsFinite(v)) values[HwInfoKey(name)] = v;
            return null;
        }
        catch (Exception e)
        {
            return e is ToolException ? e.Message : $"HWiNFO readings failed: {e.Message}";
        }
    }

    private sealed record Nvidia(double Util, double Clock, double Power, string Throttle);

    private Nvidia? QueryNvidia()
    {
        try
        {
            var psi = new ProcessStartInfo(_nvidiaSmi!, "--query-gpu=utilization.gpu,clocks.gr,power.draw,clocks_throttle_reasons.active --format=csv,noheader,nounits")
            {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var line = p.StandardOutput.ReadLine();
            if (!p.WaitForExit(3000)) { try { p.Kill(); } catch { } return null; }
            var parts = line?.Split(',').Select(x => x.Trim()).ToArray();
            if (parts is not { Length: >= 4 }) return null;
            var inv = CultureInfo.InvariantCulture;
            if (!double.TryParse(parts[0], NumberStyles.Float, inv, out var util) || !double.TryParse(parts[1], NumberStyles.Float, inv, out var clock)) return null;
            double.TryParse(parts[2], NumberStyles.Float, inv, out var power);
            var reasons = Convert.ToUInt64(parts[3].Replace("0x", ""), 16);
            // NVML clock event reasons: 0x1 idle, 0x4 SW power cap, 0x8 HW slowdown, 0x20 SW thermal, 0x40 HW thermal, 0x80 power brake.
            var throttle = reasons switch
            {
                0 => "none",
                1 => "idle",
                _ when (reasons & 0x60) != 0 => "thermal",
                _ when (reasons & 0x8C) != 0 => "power",
                _ => $"0x{reasons:x}",
            };
            return new Nvidia(util, clock, power, throttle);
        }
        catch
        {
            return null;
        }
    }

    private static Keys BuildKeys(JsonObject detection, EngineBridge bridge)
    {
        var cpu = detection["cpu"];
        var dgpu = (detection["gpus"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(x => x["integrated"]?.GetValue<bool>() != true);
        var fans = (detection["controls"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(c => c["rpmSensorId"] is not null && c["connected"]?.GetValue<bool?>() != false)
            .Select(c => (c["rpmSensorId"]!.ToString(), c["name"]?.ToString() ?? c["rpmSensorId"]!.ToString())).ToList();
        // Also every other fan sensor, hidden ones included: GPU fans not paired with a control, and fans on headers whose
        // control is hidden in FanControl's UI (a pump header driving a case fan, say), which detection never sees.
        fans = Named(AddMissingFans(fans, bridge.Fans(true)));

        var hw = bridge.HardwareSensors(BackendSensorType.UsagePercent, BackendSensorType.Frequency, BackendSensorType.Power);
        bool IsCpu(ISensorSource s) => s.Identifier.Contains("cpu", StringComparison.OrdinalIgnoreCase);
        bool IsDGpu(ISensorSource s) => dgpu is not null && (s.Origin == dgpu["name"]?.ToString() || s.Identifier.Contains("gpu-nvidia", StringComparison.OrdinalIgnoreCase));
        return new Keys(
            cpu?["primaryTemperatureId"]?.ToString(),
            dgpu?["temperatureId"]?.ToString(),
            fans,
            hw.Where(s => IsCpu(s) && s.Type == BackendSensorType.Frequency && System.Text.RegularExpressions.Regex.IsMatch(s.Name, @"^(P-)?Core #\d+$")).Select(s => s.Identifier).ToList(),
            hw.FirstOrDefault(s => IsCpu(s) && s.Type == BackendSensorType.Frequency && s.Name.Contains("Average Effective", StringComparison.OrdinalIgnoreCase))?.Identifier,
            hw.FirstOrDefault(s => IsCpu(s) && s.Type == BackendSensorType.UsagePercent && s.Name.Contains("Total", StringComparison.OrdinalIgnoreCase))?.Identifier,
            hw.FirstOrDefault(s => IsDGpu(s) && s.Type == BackendSensorType.UsagePercent && s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))?.Identifier,
            hw.FirstOrDefault(s => IsDGpu(s) && s.Type == BackendSensorType.Frequency && s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))?.Identifier,
            hw.FirstOrDefault(s => IsDGpu(s) && s.Type == BackendSensorType.Power)?.Identifier,
            hw.FirstOrDefault(s => IsCpu(s) && s.Type == BackendSensorType.Power && s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))?.Identifier);
    }

    /// <summary>The temperature sensors fan curves read (selectedTempSource), in curve order, without duplicates.</summary>
    internal static List<string> CurveSources(JsonArray curves)
    {
        var ids = new List<string>();
        foreach (var c in curves.OfType<JsonObject>())
        {
            var src = c["config"]?["selectedTempSource"];
            var id = src switch
            {
                JsonValue v when v.TryGetValue<string>(out var s) => s,
                JsonObject o => (o["identifier"] ?? o["Identifier"])?.ToString(),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(id) && !ids.Contains(id, StringComparer.OrdinalIgnoreCase)) ids.Add(id);
        }
        return ids;
    }

    /// <summary>The detected fans plus every fan sensor in <paramref name="allFans"/> they do not already cover.</summary>
    internal static List<(string Id, string Name)> AddMissingFans(IEnumerable<(string Id, string Name)> detected, JsonArray allFans)
    {
        var fans = detected.ToList();
        foreach (var f in allFans.OfType<JsonObject>())
        {
            var id = f["id"]?.ToString();
            if (id is not null && fans.All(x => !string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)))
                fans.Add((id, f["name"]?.ToString() ?? id));
        }
        return fans;
    }

    /// <summary>Keeps metric keys unique: a name already taken gets its sensor id appended.</summary>
    internal static List<(string Id, string Name)> Named(IEnumerable<(string Id, string Name)> items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var outList = new List<(string Id, string Name)>();
        foreach (var (id, name) in items)
            outList.Add((id, seen.Add(name) ? name : $"{name} ({id})"));
        return outList;
    }

    private void AddEvent(string type, string text)
    {
        lock (_lock)
        {
            _events.Add(new JsonObject { ["time"] = DateTime.Now.ToString("HH:mm:ss"), ["type"] = type, ["text"] = text });
            if (_events.Count > 100) _events.RemoveAt(0);
        }
    }

    private static int Order(string key) => key switch
    {
        "cpu_temp_c" => 0, "gpu_temp_c" => 1, "cpu_clock_mhz" => 2, "cpu_clock_max_mhz" => 3, "cpu_effective_clock_mhz" => 3, "cpu_load_pct" => 4, "cpu_power_w" => 5,
        "gpu_clock_mhz" => 6, "gpu_load_pct" => 7, "gpu_power_w" => 8,
        _ => key.StartsWith("temp ", StringComparison.Ordinal) ? 9 : key.StartsWith("rpm", StringComparison.Ordinal) ? 10
            : key.StartsWith("hwinfo ", StringComparison.Ordinal) ? 11 : 20,
    };

    /// <summary>A phase label on one line (it is also a CSV cell).</summary>
    private static string Label(string phase) => new string(phase.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();

    private static double? Num(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
}
