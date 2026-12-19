using System.Diagnostics;
using System.Text.Json.Nodes;
using FanControl.Domain;
using FanControl.MCP.Engine;
using FanControl.MCP.Mcp;
using static FanControl.MCP.FanControlTools;

namespace FanControl.MCP.Wizard;

/// <summary>Shared state of the wizard tools (profile file, last plans, measurement recorder).</summary>
internal sealed class WizardContext(SystemProfile profile, MeasurementRecorder recorder)
{
    public SystemProfile Profile { get; } = profile;
    public MeasurementRecorder Recorder { get; } = recorder;
    public Dictionary<string, JsonObject> Plans { get; } = new(StringComparer.Ordinal);
    /// <summary>The running listening test, if any (guarded by <see cref="ListeningGate"/>).</summary>
    public ListeningTest.Session? Listening { get; set; }
    public object ListeningGate { get; } = new();
    /// <summary>FanControl's log (background guards must never throw).</summary>
    public Action<string> Log { get; init; } = _ => { };
}

/// <summary>MCP tools for the guided setup, hardware detection, restore points and load measurements.</summary>
internal static class WizardTools
{
    public const string UiUri = "ui://fancontrol/setup-wizard";
    public const string UiMimeType = "text/html;profile=mcp-app";

    private static readonly Lazy<string> UiHtml = new(() =>
    {
        using var s = typeof(WizardTools).Assembly.GetManifestResourceStream("FanControl.MCP.Ui.wizard.html")
                      ?? throw new InvalidOperationException("Embedded wizard UI missing.");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    });

    /// <summary>MCP Apps view (cards UI) for hosts that render it: Claude Desktop/Web, ChatGPT, VS Code, Cursor, Goose ...</summary>
    public static McpResource UiResource { get; } = new(UiUri, "setup-wizard-view", "FanControl setup wizard",
        "Interactive setup wizard (MCP Apps view).", UiMimeType, () => UiHtml.Value,
        new JsonObject { ["ui"] = new JsonObject { ["prefersBorder"] = true, ["csp"] = new JsonObject { ["connectDomains"] = new JsonArray(), ["resourceDomains"] = new JsonArray() } } });

    private static JsonObject UiMeta() => new()
    {
        ["ui"] = new JsonObject { ["resourceUri"] = UiUri },
        ["ui/resourceUri"] = UiUri,          // deprecated flat key, still read by some hosts
        ["openai/outputTemplate"] = UiUri,   // ChatGPT alias
    };

    public static IEnumerable<McpTool> Create(IEngineProvider engines, PluginSettings settings, WizardContext ctx)
    {
        EngineBridge Engine() => FanControlTools.TryEngine(engines, out var reason) ?? throw new ToolException("FanControl engine not reachable: " + reason);
        void RequireWrite()
        {
            if (!settings.AllowWrite) throw new ToolException($"Write access is disabled (allowWrite=false in {settings.LoadedFrom}).");
        }

        // Language of user-facing texts: explicit argument, else the one remembered in the profile.
        string Lang(JsonObject a)
        {
            if (Arg.OptString(a, "language") is { } l)
            {
                var norm = Loc.Normalize(l);
                if (ctx.Profile.Snapshot()["language"]?.ToString() != norm) ctx.Profile.Merge(new JsonObject { ["language"] = norm });
                return norm;
            }
            return Loc.Normalize(ctx.Profile.Snapshot()["language"]?.ToString());
        }
        (string, JsonObject, bool) LanguageArg() => ("language", new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("en", "de"), ["description"] = "Language of the user-facing texts (questions, options, plan). Pass the user's language; it is remembered." }, false);

        JsonObject Detect(EngineBridge e) => HardwareDetector.Detect(e.Temperatures(false), e.Fans(true), e.Controls(false),
            e.HardwareSensorsJson(BackendSensorType.UsagePercent, BackendSensorType.Frequency, BackendSensorType.Power), ProcessNames());

        yield return new McpTool("setup_wizard", "Guided setup wizard",
            "Start or continue the guided FanControl setup. Returns all wizard steps (goal, usage & room, case, fans & airflow, CPU cooling, GPU, BIOS & software) " +
            "with questions, options, prefilled values from hardware detection, what is already answered, and the next step. Use it to interview the user step by step, " +
            "saving answers with save_system_profile, then propose_baseline_config. Call it again any time to see progress.",
            Schema.Object(LanguageArg()), ReadOnly: true,
            a => SetupWizard.State(ctx.Profile.Snapshot(), Detect(Engine()), Lang(a)), Meta: UiMeta());

        yield return new McpTool("setup_wizard_form", "Setup wizard as forms",
            "Runs the open setup wizard steps as native forms in clients that support MCP elicitation (e.g. Claude Code, VS Code, Cursor): " +
            "one form per step and one per fan output, answers are saved to the profile right away. Prefer this over asking in chat when available. " +
            "Fails with a clear message if the client cannot show forms.",
            Schema.Object(LanguageArg(), ("step", new JsonObject
            {
                ["type"] = "string", ["enum"] = new JsonArray("goal", "usage", "case", "fans", "cpu_cooling", "gpu", "software"),
                ["description"] = "Only this step (also if already answered). Default: all open steps in order.",
            }, false)),
            ReadOnly: false,
            a => WizardForms.Run(ctx, () => Detect(Engine()), Arg.OptString(a, "step"), Lang(a)), Idempotent: false);

        yield return new McpTool("detect_hardware", "Detect hardware",
            "What FanControl can detect automatically: CPU and GPU models with their thermal limits, primary temperature sensors, liquid sensors, every fan output with paired RPM sensor and whether a fan is connected, spinning fans without control, and other running fan/RGB software that may conflict.",
            Schema.Object(), ReadOnly: true,
            _ => Detect(Engine()));

        yield return new McpTool("get_system_profile", "Get system profile",
            "The saved answers of the setup wizard (goal, room, case, fans with position/direction/size/model, coolers, GPU, BIOS/software).",
            Schema.Object(), ReadOnly: true,
            _ => ctx.Profile.Snapshot());

        yield return new McpTool("save_system_profile", "Save system profile",
            "Merges answers into the saved system profile (JSON merge patch; null deletes a key). Keys follow the wizard question ids, e.g. " +
            "{\"goal\":{\"primary\":\"quiet_no_perf_loss\",\"annoyances\":[\"ramping\"]},\"environment\":{\"ambientC\":22}," +
            "\"fans\":[{\"controlId\":\"/lpc/nct6799d/control/2\",\"position\":\"front\",\"direction\":\"intake\",\"sizeMm\":140,\"count\":2,\"model\":\"Arctic P14\"}]}. " +
            "The fans array is merged by controlId. Set reset=true to start over.",
            Schema.Object(
                ("patch", new JsonObject { ["type"] = "object", ["description"] = "Answers to merge into the profile." }, false),
                ("reset", Schema.Boolean("Delete the whole profile first."), false)),
            ReadOnly: false,
            a =>
            {
                if (Arg.Bool(a, "reset")) ctx.Profile.Reset();
                if (a["patch"] is JsonObject patch) return ctx.Profile.Merge(patch);
                if (a["patch"] is not null) throw new ToolException("'patch' must be a JSON object.");
                return ctx.Profile.Snapshot();
            }, Idempotent: false);

        yield return new McpTool("propose_baseline_config", "Propose baseline configuration",
            "Computes a baseline FanControl configuration from the system profile, detected hardware and the goal (quiet_no_perf_loss, balanced, max_performance, silent, constant): " +
            "smoothed sensors, curves per fan group (CPU cooler, GPU, case, radiator, pump), assignments, tuning and pressure offsets, plus warnings about layout and software. " +
            "Nothing is changed. Present it to the user and apply with apply_baseline_config(plan_id) only after they agree.",
            Schema.Object(LanguageArg(), ("goal", new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray(SetupWizard.Goals.Select(g => (JsonNode)g.Id).ToArray()),
                ["description"] = "Optional: override the goal from the profile.",
            }, false)),
            ReadOnly: true,
            a =>
            {
                var plan = BaselinePlanner.Plan(ctx.Profile.Snapshot(), Detect(Engine()), Arg.OptString(a, "goal"), Lang(a));
                var id = $"plan-{DateTime.Now:HHmmss}";
                plan["planId"] = id;
                lock (ctx.Plans) ctx.Plans[id] = plan;
                return plan;
            });

        yield return new McpTool("apply_baseline_config", "Apply baseline configuration",
            "Applies a plan from propose_baseline_config. Creates a restore point first, reuses matching existing sensors, creates/updates the 'MCP ...' curves and assigns controls. " +
            "In memory only until save_config. Requires the user's confirmation.",
            Schema.Object(("plan_id", Schema.String("planId returned by propose_baseline_config."), true)),
            ReadOnly: false,
            a =>
            {
                RequireWrite();
                JsonObject? plan;
                lock (ctx.Plans) ctx.Plans.TryGetValue(Arg.String(a, "plan_id"), out plan);
                if (plan is null) throw new ToolException("Unknown plan_id. Call propose_baseline_config again.");
                return PlanExecutor.Apply(Engine(), plan, settings.MinimumManualPercent);
            }, Destructive: true, Idempotent: false);

        yield return new McpTool("listening_test", "Listening test",
            "Guided listening test for one fan output: steps the control through a few speeds (default 30/45/60/75/90 %, never below the fan's stop value + 5 %, " +
            "the configured minimum manual %, pumps never below 60 %, CPU/GPU/pump/radiator fans never below their current curve while the component is warm; " +
            "the component temperature is watched and the test stops ~10 °C below its no-loss temperature) and asks the user per step whether it is barely audible, " +
            "acceptable or loud (stops at the first 'loud'). Puts the tested control back as it was at the end (also on cancel, error, or after 10 minutes without an answer) and " +
            "saves the thresholds to the profile (fans[].noise); propose_baseline_config then caps the curves' quiet range with them and still reaches 100 % at the limit. " +
            "With forms (MCP elicitation) one call runs the whole test; otherwise start returns a question: ask it in chat and send the answer with action=answer.",
            Schema.Object(LanguageArg(),
                ("action", new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("start", "answer", "cancel"), ["description"] = "start (default), answer (chat mode) or cancel (restores right away)." }, false),
                ("control_id", Schema.String("Control id or name to test (action=start)."), false),
                ("speeds", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 100 }, ["description"] = "Speeds in % to test (default 30, 45, 60, 75, 90); raised to the safe minimum." }, false),
                ("rating", new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(ListeningTest.Barely, ListeningTest.Acceptable, ListeningTest.Loud), ["description"] = "The user's rating of the current step (action=answer)." }, false),
                ("settle_seconds", Schema.Integer("Seconds to let the fan reach the speed before asking (default 5).", 1, 30), false)),
            ReadOnly: false,
            a =>
            {
                RequireWrite();
                var lang = Lang(a);
                var speeds = (a["speeds"] as JsonArray)?.Select(n => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : throw new ToolException("'speeds' must contain integers.")).ToList();
                var e = Engine();
                return ListeningTest.Run(ctx, new BridgeListeningEngine(e), Detect(e), Arg.OptString(a, "action") ?? "start", Arg.OptString(a, "control_id"), speeds,
                    Arg.OptString(a, "rating"), Arg.OptIntOrNull(a, "settle_seconds") ?? 5, lang, settings.MinimumManualPercent);
            }, Idempotent: false);

        yield return new McpTool("create_mix_sensor", "Create mix sensor",
            "Creates a FanControl 'mix' custom sensor combining several temperatures (Max, Min, Average, Sum, Subtract), e.g. Max(CPU avg, GPU avg) as case-fan source " +
            "or Subtract(liquid, ambient) for delta-T. Returns its id for temperature_source. Persisted only by save_config.",
            Schema.Object(
                ("name", Schema.String("Name of the new sensor."), true),
                ("sources", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["minItems"] = 2, ["description"] = "Temperature sensor ids or names." }, true),
                ("function", new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("Max", "Min", "Average", "Sum", "Subtract"), ["description"] = "Default Max." }, false)),
            ReadOnly: false,
            a =>
            {
                RequireWrite();
                var sources = (a["sources"] as JsonArray ?? throw new ToolException("'sources' must be an array.")).Select(s => s?.ToString() ?? "").ToList();
                return Engine().CreateMixSensor(Arg.String(a, "name"), sources, Arg.OptString(a, "function") ?? "Max");
            }, Idempotent: false);

        yield return new McpTool("create_restore_point", "Create restore point",
            "Snapshots all controls, fan curves and custom sensors so later experiments can be undone with restore_restore_point. " +
            "Kept across FanControl restarts (newest 20; automatic ones from measurements and baselines are dropped first).",
            Schema.Object(("label", Schema.String("Short description."), false)),
            ReadOnly: false,
            a => Engine().CreateRestorePoint(Arg.OptString(a, "label") ?? "manual"), Idempotent: false);

        yield return new McpTool("list_restore_points", "List restore points", "Saved restore points, also from before a FanControl restart (newest last). automatic=true: created by a measurement or baseline.",
            Schema.Object(), ReadOnly: true, _ => new JsonObject { ["restorePoints"] = Engine().RestorePoints() });

        yield return new McpTool("restore_restore_point", "Restore",
            "Returns controls, fan curves and custom sensors to a restore point and deletes curves/sensors created after it. The saved config file is not changed.",
            Schema.Object(("id", Schema.String("Restore point id; default: the newest."), false),
                ("force", Schema.Boolean("Restore a restore point saved by another FanControl version (savedByFanControl in list_restore_points); its newer settings get defaults."), false)),
            ReadOnly: false,
            a =>
            {
                RequireWrite();
                return Engine().Restore(Arg.OptString(a, "id"), Arg.OptBool(a, "force") ?? false);
            }, Destructive: true);

        yield return new McpTool("delete_restore_point", "Delete restore point",
            "Deletes one restore point. Fans, curves and sensors are not changed.",
            Schema.Object(("id", Schema.String("Restore point id (list_restore_points)."), true)),
            ReadOnly: false,
            a =>
            {
                RequireWrite();
                return Engine().DeleteRestorePoint(Arg.String(a, "id"));
            }, Destructive: true);

        yield return new McpTool("list_hardware_sensors", "List load/clock/power sensors",
            "Backend sensors FanControl reads but does not show: load (%), clocks (MHz) and power (W) of CPU and GPU. Useful to judge whether temperatures cost performance.",
            Schema.Object(("types", new JsonObject
            {
                ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("UsagePercent", "Frequency", "Power", "Voltage", "Data") },
                ["description"] = "Default: UsagePercent, Frequency, Power.",
            }, false)),
            ReadOnly: true,
            a =>
            {
                var types = (a["types"] as JsonArray)?.Select(t => Enum.TryParse<BackendSensorType>(t?.ToString(), true, out var v) ? v : (BackendSensorType?)null).OfType<BackendSensorType>().ToArray();
                if (types is null || types.Length == 0) types = [BackendSensorType.UsagePercent, BackendSensorType.Frequency, BackendSensorType.Power];
                var e = Engine();
                if (!e.HasHardwareSensors) throw new ToolException("This FanControl version does not expose backend sensors.");
                return new JsonObject { ["sensors"] = e.HardwareSensorsJson(types) };
            });

        yield return new McpTool("list_hwinfo_sensors", "List HWiNFO readings",
            "Readings HWiNFO shares while it runs with 'Shared Memory Support' enabled (free version: 12 h at a time): power, effective clocks, voltages, " +
            "SSD/RAM/VRM temperatures, also for GPUs without nvidia-smi. Pass ids (or labels) to start_measurement's hwinfo_readings to record them. " +
            "Errors clearly when HWiNFO is not running or shared memory is off. Optional; nothing else needs HWiNFO.",
            Schema.Object(
                ("filter", Schema.String("Case-insensitive text that type, sensor, label or unit must contain, e.g. 'power', 'NVMe', 'W'. Labels are in HWiNFO's UI language; type and unit are not."), false),
                ("types", new JsonObject
                {
                    ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(HwInfoSharedMemory.TypeNames.Skip(1).Select(t => (JsonNode)t).ToArray()) },
                    ["description"] = "Only these reading types. Default: all.",
                }, false)),
            ReadOnly: true,
            a =>
            {
                var snap = HwInfoSharedMemory.Read();
                var filter = Arg.OptString(a, "filter");
                var types = (a["types"] as JsonArray)?.Select(t => t?.ToString() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
                var list = snap.Readings.Where(r => (types is not { Count: > 0 } || types.Contains(r.Type))
                    && (string.IsNullOrWhiteSpace(filter) || $"{r.Type} {r.Sensor} {r.Label} {r.Unit}".Contains(filter, StringComparison.OrdinalIgnoreCase))).ToList();
                return new JsonObject
                {
                    ["version"] = $"{snap.Version}.{snap.Revision}",
                    ["polled"] = snap.PollTime?.ToString("HH:mm:ss"),
                    ["total"] = snap.Readings.Count,
                    ["readings"] = new JsonArray(list.Take(400).Select(r => (JsonNode)r.ToJson()).ToArray()),
                    ["truncated"] = list.Count > 400 ? true : null,
                };
            });

        yield return new McpTool("start_measurement", "Start measurement",
            "Starts recording temperatures, fan RPM, control %, CPU/GPU load, clocks and power every few seconds while the user runs a real workload (game, render). " +
            "Label phases with mark_phase when you change settings (A/B test), read results with get_measurement_summary. " +
            "With guard=true (default) a restore point is created and automatically restored if CPU or GPU reach their alarm temperature. " +
            "Every fan (hidden ones included) is recorded, and the temperatures in temperature_sensors (default: every sensor a fan curve reads, such as DIMM or liquid sensors) as 'temp NAME'. " +
            "With HWiNFO running (shared memory on), hwinfo_readings adds its readings as 'hwinfo LABEL [UNIT]'. " +
            "Every sample is also written to a CSV file (one row per sample, one column per metric, a phase column) in FanControl's Plugins\\FanControl.MCP.measurements folder; " +
            "the result's 'file' is its path, the newest 20 files are kept, and get_measurement_summary(file) reads one back after a restart. " +
            "Give each phase at least 10 minutes of the same load: the case needs ~10–15 min to heat-soak, shorter phases read too cool. " +
            "For logging without the plugin (several hours, any time), the plugin repository has tools/fan-logger.ps1.",
            Schema.Object(
                ("phase", Schema.String("Label of the first phase, e.g. 'A baseline'."), false),
                ("interval_seconds", Schema.Integer("Sampling interval (default 5).", 2, 60), false),
                ("max_minutes", Schema.Integer("Stops automatically after this (default 60); the CSV file keeps what was recorded.", 1, 180), false),
                ("guard", Schema.Boolean("Auto-restore when a limit is reached (default true)."), false),
                ("cpu_max", Schema.Number("Guard CPU limit in °C (default: detected alarm temperature)."), false),
                ("gpu_max", Schema.Number("Guard GPU limit in °C (default: detected alarm temperature)."), false),
                ("temperature_sensors", new JsonObject
                {
                    ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" },
                    ["description"] = "Temperature sensor ids to record besides CPU and GPU (see list_temperatures with include_hidden), or [\"*\"] for all of them (for classify_sensors). Default: every sensor a fan curve reads.",
                }, false),
                ("hwinfo_readings", new JsonObject
                {
                    ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" },
                    ["description"] = "Optional HWiNFO readings to record: ids from list_hwinfo_sensors, 'Sensor: Label' or a unique label. Needs HWiNFO with shared memory enabled.",
                }, false)),
            ReadOnly: false,
            a => ctx.Recorder.Start(Arg.OptString(a, "phase") ?? "A baseline", Arg.OptIntOrNull(a, "interval_seconds") ?? 5, Arg.OptIntOrNull(a, "max_minutes") ?? 60,
                Arg.OptFloat(a, "cpu_max"), Arg.OptFloat(a, "gpu_max"), Arg.OptBool(a, "guard") ?? true, SensorList(a, "temperature_sensors"), SensorList(a, "hwinfo_readings")), Idempotent: false);

        yield return new McpTool("mark_phase", "Mark measurement phase",
            "Starts a new labelled phase in the running measurement (call right after changing fan settings).",
            Schema.Object(("phase", Schema.String("Label, e.g. 'B GPU curve +3 °C'."), true)),
            ReadOnly: false, a => ctx.Recorder.MarkPhase(Arg.String(a, "phase")), Idempotent: false);

        yield return new McpTool("stop_measurement", "Stop measurement", "Stops recording (results stay available, in memory and in the CSV file).",
            Schema.Object(), ReadOnly: false, _ => ctx.Recorder.Stop());

        yield return new McpTool("get_measurement_summary", "Measurement results",
            "Per-phase averages/min/max of temperatures, fan RPM, control %, CPU/GPU clocks, load and power, GPU limit reasons (power vs thermal) and guard events. Works while running. " +
            "'hints' flags phases shorter than 10 minutes under load (not heat-soaked yet). " +
            "With 'file' it summarises a saved measurement CSV instead, e.g. after max_minutes ran out or FanControl restarted; without samples in memory the newest saved files are listed.",
            Schema.Object(
                ("skip_seconds", Schema.Integer("Ignore the first seconds of each phase while temperatures settle (default 45).", 0, 600), false),
                ("file", Schema.String("A saved measurement: 'latest' or a file name like 'measurement-20261219-201500.csv' from the measurements folder."), false)),
            ReadOnly: true, a => ctx.Recorder.Summary(Arg.OptIntOrNull(a, "skip_seconds") ?? 45, Arg.OptString(a, "file")));

        yield return new McpTool("classify_sensors", "Classify temperature sensors",
            "Tells what unnamed or unclear temperature sensors are, from a measurement with an idle, a CPU-load and a GPU-load phase. " +
            "Record it first: start_measurement(phase='idle', temperature_sensors=['*'], interval_seconds=3), after 2-3 min mark_phase('cpu load') while the user runs a CPU-only " +
            "stress test (Cinebench, Prime95), after 3-5 min mark_phase('gpu load') with a GPU-only load (FurMark, a game benchmark), 3-5 min later stop_measurement. " +
            "Per sensor: class (follows_cpu, follows_gpu, follows_both = case/ambient-like, unresponsive, noisy, stuck, pseudo_sensor = constant round value such as a limit, invalid), " +
            "rise under each load, noise, flags (constant, impossible_value, coarse_resolution, noisy), a role suggestion, confidence and whether it is usable as a fan curve source. " +
            "Phases are found by name (idle/cpu/gpu, also Leerlauf, Prime, FurMark, game ...) or by recorded load; override with idle_phase/cpu_phase/gpu_phase.",
            Schema.Object(
                ("idle_phase", Schema.String("Label of the idle phase (default: detected)."), false),
                ("cpu_phase", Schema.String("Label of the CPU-only load phase (default: detected)."), false),
                ("gpu_phase", Schema.String("Label of the GPU-only load phase (default: detected)."), false)),
            ReadOnly: true,
            a => ctx.Recorder.Classify(Arg.OptString(a, "idle_phase"), Arg.OptString(a, "cpu_phase"), Arg.OptString(a, "gpu_phase")));

        yield return new McpTool("plan_test_series", "Plan structured test series",
            "Optional wizard step after the baseline: an ordered protocol of fixed scenarios (idle, CPU only, GPU only, CPU+GPU, SSD, RAM) with heat-soak load phases " +
            "(≥10 min), cool-downs, what the user should run in each (tools they already have; nothing is downloaded or started by the plugin) and the exact phase " +
            "labels for start_measurement / mark_phase. Optional fan effect check: raise one fan output at a time to 100 % during the steady load (never lower). " +
            "Nothing is changed. Evaluate with compare_test_series.",
            Schema.Object(LanguageArg(),
                ("scenarios", new JsonObject
                {
                    ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(TestSeries.Scenarios.Select(s => (JsonNode)s).ToArray()) },
                    ["description"] = "Scenarios to include (idle is always first). Default: all.",
                }, false),
                ("intensity", new JsonObject
                {
                    ["type"] = "string", ["enum"] = new JsonArray("realistic", "stress"),
                    ["description"] = "realistic (default): benchmarks and games; stress: worst-case tools such as OCCT, Prime95, FurMark.",
                }, false),
                ("load_minutes", Schema.Integer("Minutes per CPU/GPU/combined load phase (default 10, at least 10 for heat soak).", TestSeries.MinLoadMinutes, 30), false),
                ("cooldown_minutes", Schema.Integer("Minutes per cool-down (default 8; extend while temperatures have not settled).", 5, 20), false),
                ("fan_effect", Schema.Boolean("Add the fan effect check (default false)."), false),
                ("fan_effect_controls", new JsonObject
                {
                    ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" },
                    ["description"] = $"Control ids or names for the fan effect check. Default: the first {TestSeries.MaxFanEffectControls} connected non-pump outputs below 95 %.",
                }, false)),
            ReadOnly: true,
            a =>
            {
                var e = Engine();
                var sensors = TestSeries.SuggestSensors(e.Temperatures(true), MeasurementRecorder.CurveSources(e.FanCurves()));
                return TestSeries.Plan(Detect(e), StringList(a, "scenarios"), Arg.OptString(a, "intensity") ?? "realistic",
                    Arg.OptIntOrNull(a, "load_minutes") ?? TestSeries.MinLoadMinutes, Arg.OptIntOrNull(a, "cooldown_minutes") ?? 8,
                    Arg.OptBool(a, "fan_effect") ?? false, StringList(a, "fan_effect_controls"), sensors, ctx.Profile.Snapshot(), Lang(a));
            });

        yield return new McpTool("compare_test_series", "Compare test series",
            "Evaluates a measurement recorded with the phase labels of plan_test_series: steady-state deltas of every temperature, fan RPM and control % per scenario " +
            "against idle, which scenario heats each sensor and raises each fan most, the effect of each fan output in the fan effect check, and whether cool-downs " +
            "returned to idle. Built on get_measurement_summary; works while running.",
            Schema.Object(LanguageArg(),
                ("skip_seconds", Schema.Integer($"Ignore the first seconds of each load phase (heat soak, default 300); fan effect and recovery phases skip at most {TestSeries.ShortPhaseSkipSeconds}.", 0, 900), false)),
            ReadOnly: true,
            a =>
            {
                var skip = Arg.OptIntOrNull(a, "skip_seconds") ?? 300;
                return TestSeries.Compare(ctx.Recorder.Summary(skip, skipFor: label => TestSeries.SkipFor(label, skip)), Lang(a));
            });
    }

    private static List<string>? StringList(JsonObject a, string name)
    {
        if (a[name] is null) return null;
        if (a[name] is not JsonArray arr) throw new ToolException($"'{name}' must be an array of strings.");
        return arr.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s
            : throw new ToolException($"'{name}' must contain strings.")).ToList();
    }

    private static List<string>? SensorList(JsonObject a, string name)
    {
        if (a[name] is null) return null;
        if (a[name] is not JsonArray arr) throw new ToolException($"'{name}' must be an array of sensor ids.");
        return arr.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s
            : throw new ToolException($"'{name}' must contain sensor id strings.")).ToList();
    }

    private static IEnumerable<string> ProcessNames()
    {
        try { return Process.GetProcesses().Select(p => { try { return p.ProcessName; } catch { return ""; } }).Where(n => n.Length > 0).ToList(); }
        catch { return []; }
    }
}
