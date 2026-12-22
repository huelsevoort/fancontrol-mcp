using System.Reflection;
using System.Text.Json.Nodes;
using FanControl.Domain;
using FanControl.MCP.Mcp;
using FanControl.Domain.Engine;
using FanControl.Domain.Interfaces;
using FanControl.Serializable;
using FanControl.Serializable.Interfaces;

namespace FanControl.MCP.Engine;

/// <summary>
/// Read/write access to FanControl's engine (sensors, controls, fan curves, configurations).
/// Compiled against FanControl.Library; every call is guarded so that an incompatible FanControl
/// version degrades to an error message instead of crashing FanControl.
/// </summary>
internal sealed class EngineBridge
{
    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private readonly IFanControlEngine _engine;
    private readonly IApplicationState? _state;
    private readonly object? _engineLock;
    private readonly ISensorProvider? _sensorProvider;

    /// <param name="restorePointFile">Where restore points are kept across restarts; null keeps them in memory only.</param>
    public EngineBridge(IFanControlEngine engine, string? restorePointFile = null, Action<string>? log = null)
    {
        _engine = engine;
        _state = GetField<IApplicationState>(engine, "_state");
        _engineLock = GetField<object>(engine, "_lock");
        // The computer access layer knows every backend sensor, including load, clock and power sensors
        // that FanControl does not show in its UI.
        _sensorProvider = GetField<ISensorProvider>(engine, "_computerAccessLayer");
        _restorePointStore = new RestorePointStore(restorePointFile, RestorePointStore.SettingsFrom(_state), log);
    }

    public bool CanManageConfigs => _state is not null;

    public bool HasHardwareSensors => _sensorProvider is not null;

    /// <summary>
    /// All backend sensors of the given types (e.g. UsagePercent, Frequency, Power), not only temperatures/fans.
    /// Never call this under the engine lock (<see cref="Read{T}"/>): from V286 on, AllSensors takes the computer access layer's
    /// lock, which FanControl holds while it starts or refreshes and then waits for the engine lock. The other order deadlocks
    /// FanControl, fan control included. Without the engine lock this only waits until FanControl has opened the hardware.
    /// </summary>
    public IReadOnlyList<ISensorSource> HardwareSensors(params BackendSensorType[] types)
    {
        if (_sensorProvider is null) return [];
        try
        {
            return _sensorProvider.AllSensors.Where(s => types.Length == 0 || types.Contains(s.Type)).ToList();
        }
        catch (InvalidOperationException)
        {
            return []; // collection changed during a refresh (before V286, AllSensors takes no lock)
        }
    }

    public JsonArray HardwareSensorsJson(params BackendSensorType[] types)
    {
        var arr = new JsonArray();
        foreach (var s in HardwareSensors(types))
            arr.Add(new JsonObject { ["id"] = s.Identifier, ["name"] = s.Name, ["origin"] = s.Origin, ["type"] = s.Type.ToString(), ["value"] = Round(s.Value), ["unit"] = Unit(s.Type) });
        return arr;
    }

    // ------------------------------------------------------------------ reading

    public JsonObject Status()
    {
        return new JsonObject
        {
            ["engineAttached"] = true,
            ["currentConfig"] = _state?.CurrentConfigFileName,
            ["configFolder"] = ConfigFolder(_state),
            ["temperatureCount"] = Read(() => _engine.Temperatures.Count),
            ["customSensorCount"] = Read(() => _engine.CustomSensors.Count),
            ["fanSensorCount"] = Read(() => _engine.SpeedSensors.Count),
            ["controlCount"] = Read(() => _engine.Controls.Count),
            ["fanCurveCount"] = Read(() => _engine.FanCurves.Count),
        };
    }

    public JsonArray Temperatures(bool includeHidden)
        => Read(() => SensorsToJson(_engine.Temperatures.Cast<object>().Concat(_engine.CustomSensors), includeHidden));

    public JsonArray Fans(bool includeHidden)
        => Read(() => SensorsToJson(_engine.SpeedSensors.Cast<object>(), includeHidden));

    public JsonArray Controls(bool includeHidden)
        => Read(() =>
        {
            var arr = new JsonArray();
            foreach (var c in _engine.Controls.Cast<object>())
            {
                var json = ControlToJson(c);
                if (json is null) continue;
                if (!includeHidden && json["hidden"]?.GetValue<bool>() == true) continue;
                arr.Add(json);
            }
            return arr;
        });

    public JsonArray FanCurves()
        => Read(() =>
        {
            var arr = new JsonArray();
            foreach (var curve in _engine.FanCurves.Cast<object>())
            {
                var o = new JsonObject
                {
                    ["name"] = (curve as IFanCurveId)?.Name,
                    ["type"] = curve.GetType().Name,
                };
                if (curve is ICommandMode mode) o["commandMode"] = mode.CommandMode.ToString();
                if (curve is IFanCurveCommand cmd) o["currentOutput"] = Round(cmd.GetCommand());
                var config = (curve as IConfigured<IFanCurveConfig>)?.Config ?? GetProperty(curve, "Config");
                if (config is not null) o["config"] = ConfigToJson(config);
                arr.Add(o);
            }
            return arr;
        });

    public JsonArray Configs()
    {
        var state = _state ?? throw new InvalidOperationException("Configuration management is not available in this FanControl version.");
        var arr = new JsonArray();
        foreach (var name in state.GetAvailableConfigs())
            arr.Add(new JsonObject { ["name"] = name, ["current"] = string.Equals(name, state.CurrentConfigFileName, StringComparison.OrdinalIgnoreCase) });
        return arr;
    }

    // ------------------------------------------------------------------ writing

    public JsonObject SetManual(string controlRef, int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        return UpdateControl(controlRef, cfg =>
        {
            cfg.Enable = true;
            cfg.ManualControl = true;
            cfg.ManualControlValue = percent;
        });
    }

    /// <summary>Hands the control to its fan curve; <paramref name="manualPercent"/> also sets the stored (inactive) manual value.</summary>
    public JsonObject SetAutomatic(string controlRef, string? fanCurve, int? manualPercent = null)
    {
        IFanCurveId? curveId = null;
        if (!string.IsNullOrWhiteSpace(fanCurve))
        {
            var match = Read(() => _engine.FanCurves.Cast<object>().OfType<IFanCurveId>()
                .FirstOrDefault(c => string.Equals(c.Name, fanCurve, StringComparison.OrdinalIgnoreCase)));
            if (match is null)
                throw new ToolException($"Fan curve '{fanCurve}' not found. Available: {string.Join(", ", Read(() => _engine.FanCurves.Cast<object>().OfType<IFanCurveId>().Select(c => c.Name)))}");
            curveId = new SerializableFanCurve(match);
        }

        return UpdateControl(controlRef, cfg =>
        {
            cfg.Enable = true;
            cfg.ManualControl = false;
            if (manualPercent is { } p) cfg.ManualControlValue = Math.Clamp(p, 0, 100);
            if (curveId is not null) cfg.SelectedFanCurve = curveId;
        });
    }

    public JsonObject SetEnabled(string controlRef, bool enabled)
        => UpdateControl(controlRef, cfg => cfg.Enable = enabled);

    public JsonObject LoadConfig(string name)
    {
        var state = _state ?? throw new InvalidOperationException("Configuration management is not available in this FanControl version.");
        var available = state.GetAvailableConfigs();
        var match = available.FirstOrDefault(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase))
                    ?? available.FirstOrDefault(c => string.Equals(Path.GetFileNameWithoutExtension(c), Path.GetFileNameWithoutExtension(name), StringComparison.OrdinalIgnoreCase))
                    ?? throw new ToolException($"Configuration '{name}' not found. Available: {string.Join(", ", available)}");
        var ok = OnFanControlThread(() => state.Load(match));
        if (!ok) throw new ToolException($"FanControl refused to load '{match}'.");
        return new JsonObject { ["loaded"] = match };
    }

    public JsonObject SaveConfig(string? name = null, bool overwrite = false)
    {
        var state = _state ?? throw new InvalidOperationException("Configuration management is not available in this FanControl version.");
        if (string.IsNullOrWhiteSpace(name))
        {
            var file = state.CurrentConfigFileName;
            var ok = OnFanControlThread(() => SaveEngineSection(state));
            if (!ok) throw new ToolException($"FanControl could not save '{file}'.");
            return new JsonObject { ["saved"] = file };
        }

        var previous = state.CurrentConfigFileName;
        var saved = OnFanControlThread(() => SaveEngineSectionAs(state, name, overwrite));
        return new JsonObject { ["saved"] = saved, ["active"] = state.CurrentConfigFileName, ["previous"] = previous };
    }

    /// <summary>
    /// Writes the engine's section ("FanControl": controls, fan curves, custom sensors, sensor names) into the current
    /// config file and keeps every other section as the file has it. SaveAllConfig writes only the sections registered
    /// in this process and replaces the whole file; in service mode the service registers only the engine's section, as
    /// "Sensors" (which hardware libraries FanControl loads) and "MainWindow" belong to the desktop app, so it deleted
    /// both. No file name: FanControl's SavePartialConfig(key, fileName) passes the name on as the section's value.
    /// FanControl's desktop app saves the engine the same way (AskForSaveFanControlEngine in FanControl.dll, V288).
    /// If the file does not exist yet, FanControl writes every registered section instead, as SaveAllConfig did.
    /// </summary>
    internal static bool SaveEngineSection(IApplicationState state) => state.SavePartialConfig("FanControl");

    /// <summary>
    /// "Save as": writes the engine's section into a new config file in the config folder and makes that file the active
    /// configuration, as FanControl's own save-as does. OverrideAndSavePartialConfig copies the other sections (Sensors,
    /// MainWindow, __VERSION__) from the active file, puts the given value under the key and switches the current file to
    /// the new name (checked against FanControl V289 in the SmokeTest). The value is what the engine registered for its
    /// section, read from ApplicationState's registrations: IApplicationState has no getter for it. Saving under the
    /// active file's own name is a plain save_config. Returns the file name written.
    /// </summary>
    internal static string SaveEngineSectionAs(IApplicationState state, string name, bool overwrite)
    {
        var file = ConfigFileName(name);
        if (string.Equals(file, state.CurrentConfigFileName, StringComparison.OrdinalIgnoreCase))
            return SaveEngineSection(state) ? state.CurrentConfigFileName : throw new ToolException($"FanControl could not save '{file}'.");

        var existing = state.GetAvailableConfigs().FirstOrDefault(c => string.Equals(c, file, StringComparison.OrdinalIgnoreCase))
                       ?? (ConfigFolder(state) is { } folder && File.Exists(Path.Combine(folder, file)) ? file : null);
        if (existing is not null && !overwrite)
            throw new ToolException($"Configuration '{existing}' already exists. Pass overwrite: true to replace it, or choose another name.");
        if (existing is not null) file = existing;

        var registrations = GetField<IDictionary<string, Func<object>>>(state, "_saveRegistrations");
        if (registrations is null || !registrations.TryGetValue("FanControl", out var section))
            throw new ToolException("Saving under a new name is not supported by this FanControl version; save_config without a name still works.");
        if (!state.OverrideAndSavePartialConfig("FanControl", section(), file))
            throw new ToolException($"FanControl could not save '{file}'.");
        return file;
    }

    /// <summary>A plain file name in the config folder: no folders, '.json' appended when missing.</summary>
    internal static string ConfigFileName(string name)
    {
        var file = name.Trim();
        if (file.Length == 0 || file.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, ':']) >= 0
            || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || file.Trim('.').Length == 0)
            throw new ToolException($"'{name}' is not a valid configuration name: use a plain file name such as 'Silent' or 'Silent.json', without folders.");
        return file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? file : file + ".json";
    }

    // ------------------------------------------------------------------ curve & tuning editing

    public JsonObject UpdateControlTuning(string controlRef, ControlTuning t)
    {
        static int Pct(int? v, string name) => v is null or (>= 0 and <= 100) ? v ?? 0 : throw new ToolException($"{name} must be 0-100.");
        Pct(t.StepUp, "step_up"); Pct(t.StepDown, "step_down"); Pct(t.Start, "start"); Pct(t.Stop, "stop"); Pct(t.MinimumPercent, "minimum_percent");
        if (t.StepUp is 0 || t.StepDown is 0) throw new ToolException("step_up/step_down must be at least 1 %/s.");
        if (t.Offset is < -100 or > 100) throw new ToolException("offset must be between -100 and 100.");

        return UpdateControl(controlRef, cfg =>
        {
            if (t.StepUp is { } up) cfg.SelectedCommandStepUp = up;
            if (t.StepDown is { } down) cfg.SelectedCommandStepDown = down;
            if (t.Start is { } start) cfg.SelectedStart = start;
            if (t.Stop is { } stop) cfg.SelectedStop = stop;
            if (t.MinimumPercent is { } min) cfg.MinimumPercent = min;
            if (t.Offset is { } offset) cfg.SelectedOffset = offset;
        });
    }

    public JsonObject UpdateFanCurve(string curveName, FanCurveChange change)
    {
        var curve = FindCurve(curveName);
        var name = ((IFanCurveId)curve).Name;
        change.Validate();
        change.CheckFieldsFor(CurveKind(curve) ?? throw new ToolException($"Editing curves of type {curve.GetType().Name} is not supported (graph, linear, flat, mix and trigger are). Edit it in the FanControl UI."));
        var source = change.TemperatureSource is null ? null : new SerializableSensorId { Identifier = ResolveTemperatureId(change.TemperatureSource) };
        var mixInputs = change.Curves is null ? null : ResolveMixInputs(name, change.Curves);

        OnFanControlThread(() =>
        {
            switch (curve)
            {
                case IConfigurable<IGraphFanCurveConfig> graph:
                {
                    var c = new SerializableGraphFanCurve(graph.Config);
                    if (change.Points is { } pts) c.Points = pts.Select(p => new System.Windows.Point(p.Temperature, p.Percent)).ToList();
                    if (source is not null) c.SelectedTempSource = source;
                    c.HysteresisConfig = change.ApplyTo(c.HysteresisConfig);
                    graph.UpdateConfig(c);
                    break;
                }
                case IConfigurable<ILinearFanCurveConfig> linear:
                {
                    var c = new SerializableLinearFanCurve(linear.Config);
                    if (change.MinTemperature is { } tmin) c.MinimumTemperature = tmin;
                    if (change.MaxTemperature is { } tmax) c.MaximumTemperature = tmax;
                    if (change.MinSpeed is { } smin) c.MinimumFanSpeed = smin;
                    if (change.MaxSpeed is { } smax) c.MaximumFanSpeed = smax;
                    if (c.MinimumTemperature >= c.MaximumTemperature) throw new ToolException("min_temperature must be below max_temperature.");
                    if (c.MinimumFanSpeed > c.MaximumFanSpeed) throw new ToolException("min_speed must not exceed max_speed.");
                    if (source is not null) c.SelectedTempSource = source;
                    c.HysteresisConfig = change.ApplyTo(c.HysteresisConfig);
                    linear.UpdateConfig(c);
                    break;
                }
                case IConfigurable<IFlatFanCurveConfig> flat:
                {
                    var c = new SerializableFlatFanCurve
                    {
                        Name = flat.Config.Name,
                        Percent = change.Percent ?? flat.Config.Percent,
                        CommandMode = flat.Config.CommandMode,
                        IsHidden = flat.Config.IsHidden,
                    };
                    flat.UpdateConfig(c);
                    break;
                }
                case IConfigurable<IMixFanCurveConfig> mix:
                {
                    var c = new SerializableMixFanCurve(mix.Config);
                    if (change.Function is { } fn) c.SelectedMixFunction = FanCurveChange.ParseMixFunction(fn);
                    if (mixInputs is not null) c.SelectedFanCurves = mixInputs.Select(n => (IFanCurveId)new SerializableFanCurve { Name = n }).ToList();
                    mix.UpdateConfig(c);
                    break;
                }
                case IConfigurable<ITriggerFanCurveConfig> trigger:
                {
                    var c = new SerializableTriggerFanCurve(trigger.Config);
                    if (change.IdleTemperature is { } idleT) c.IdleTemperature = idleT;
                    if (change.LoadTemperature is { } loadT) c.LoadTemperature = loadT;
                    if (change.IdleSpeed is { } idleS) c.IdleFanSpeed = idleS;
                    if (change.LoadSpeed is { } loadS) c.LoadFanSpeed = loadS;
                    if (c.IdleTemperature >= c.LoadTemperature) throw new ToolException("idle_temperature must be below load_temperature (the curve switches to load_speed at load_temperature and back to idle_speed below idle_temperature).");
                    if (c.IdleFanSpeed > c.LoadFanSpeed) throw new ToolException("idle_speed must not exceed load_speed.");
                    if (source is not null) c.SelectedTempSource = source;
                    if (change.ResponseTimeUp is not null || change.ResponseTimeDown is not null)
                        c.ResponseTimeConfig = new SerializableResponseTimeConfig(
                            change.ResponseTimeUp ?? c.ResponseTimeConfig?.ResponseTimeUp ?? 3,
                            change.ResponseTimeDown ?? c.ResponseTimeConfig?.ResponseTimeDown ?? 5);
                    trigger.UpdateConfig(c);
                    break;
                }
                default:
                    throw new ToolException($"Editing curves of type {curve.GetType().Name} is not supported (graph, linear, flat, mix and trigger are). Edit it in the FanControl UI.");
            }
            return true;
        });

        return FanCurves().OfType<JsonObject>().First(c => string.Equals(c["name"]?.GetValue<string>(), name, StringComparison.Ordinal)).DeepClone().AsObject();
    }

    /// <summary>The kind the curve tools call this curve (graph, linear, flat, mix, trigger), or null if they cannot edit it.</summary>
    private static string? CurveKind(object curve) => curve switch
    {
        IConfigurable<IGraphFanCurveConfig> => "graph",
        IConfigurable<ILinearFanCurveConfig> => "linear",
        IConfigurable<IFlatFanCurveConfig> => "flat",
        IConfigurable<IMixFanCurveConfig> => "mix",
        IConfigurable<ITriggerFanCurveConfig> => "trigger",
        _ => null,
    };

    /// <summary>
    /// The exact names of the curves a mix curve called <paramref name="mixName"/> is to combine. Each must exist, and
    /// none may be the mix curve itself or a mix curve that (directly or through other mix curves) reads it: FanControl
    /// computes a mix curve from its inputs, so a cycle would never settle.
    /// </summary>
    private List<string> ResolveMixInputs(string mixName, IReadOnlyList<string> refs)
    {
        var (names, inputs) = Read(() =>
        {
            var all = _engine.FanCurves.Cast<object>().ToList();
            return (all.OfType<IFanCurveId>().Select(c => c.Name).ToList(),
                    // Curves whose names differ only in case (possible in FanControl's UI) share one entry with
                    // the inputs of both, so the cycle check stays on the safe side.
                    all.Where(c => c is IConfigured<IMixFanCurveConfig>)
                       .GroupBy(c => ((IFanCurveId)c).Name, StringComparer.OrdinalIgnoreCase)
                       .ToDictionary(g => g.Key, g => g.SelectMany(c => ((IConfigured<IMixFanCurveConfig>)c).Config.SelectedFanCurves?.Select(m => m.Name) ?? []).ToList(), StringComparer.OrdinalIgnoreCase));
        });
        var resolved = refs.Select(r => ResolveCurveName(names, r)).ToList();
        if (resolved.Any(n => string.Equals(n, mixName, StringComparison.OrdinalIgnoreCase)))
            throw new ToolException($"A mix curve cannot include itself ('{mixName}').");
        inputs[mixName] = resolved;
        if (FindMixCycle(mixName, inputs) is { } cycle)
            throw new ToolException($"This would create a cycle of mix curves: {string.Join(" -> ", cycle)}.");
        return resolved;
    }

    /// <summary>The exact name of an existing curve: an exact match first, else the only one that matches ignoring case.</summary>
    internal static string ResolveCurveName(IReadOnlyList<string> names, string reference)
    {
        if (names.FirstOrDefault(n => string.Equals(n, reference, StringComparison.Ordinal)) is { } exact) return exact;
        var matches = names.Where(n => string.Equals(n, reference, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new ToolException($"Fan curve '{reference}' not found. Available: {string.Join(", ", names)}"),
            _ => throw new ToolException($"'{reference}' matches several fan curves that differ only in case ({string.Join(", ", matches.Select(m => $"'{m}'"))}); give the exact name or rename one in FanControl."),
        };
    }

    /// <summary>A path start -> ... -> start through mix curve inputs, or null if there is none.</summary>
    internal static List<string>? FindMixCycle(string start, IReadOnlyDictionary<string, List<string>> inputs)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<string>? Walk(string node, List<string> path)
        {
            if (!inputs.TryGetValue(node, out var next)) return null;
            foreach (var n in next)
            {
                if (string.Equals(n, start, StringComparison.OrdinalIgnoreCase)) return [.. path, n];
                if (visited.Add(n) && Walk(n, [.. path, n]) is { } found) return found;
            }
            return null;
        }
        return Walk(start, [start]);
    }

    public JsonObject CreateFanCurve(string name, string type, FanCurveChange initial)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ToolException("A name is required.");
        if (Read(() => _engine.FanCurves.Cast<object>().OfType<IFanCurveId>().Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))))
            throw new ToolException($"A fan curve named '{name}' already exists.");
        var kind = type.ToLowerInvariant();
        var curveType = kind switch
        {
            "graph" => FanCurveType.Graph,
            "linear" => FanCurveType.Linear,
            "flat" => FanCurveType.Flat,
            "mix" => FanCurveType.Mix,
            "trigger" => FanCurveType.Trigger,
            _ => throw new ToolException("type must be graph, linear, flat, mix or trigger. Auto and sync curves can be created in the FanControl UI."),
        };
        // Validate everything before creating, so a refused request leaves no half-made curve behind.
        initial.Validate();
        initial.CheckFieldsFor(kind);
        if (initial.TemperatureSource is not null) ResolveTemperatureId(initial.TemperatureSource);
        if (curveType == FanCurveType.Mix)
        {
            if (initial.Curves is null) throw new ToolException("A mix curve needs 'curves': the names of the curves to combine.");
            ResolveMixInputs(name, initial.Curves);
        }

        var created = OnFanControlThread(() => _engine.AddFanCurve(curveType, name));
        try
        {
            return UpdateFanCurve(name, initial);
        }
        catch
        {
            // e.g. a trigger curve whose given idle temperature is above FanControl's default load temperature.
            OnFanControlThread(() => { _engine.RemoveFanCurve((IFanCurveId)created); return true; });
            throw;
        }
    }

    public JsonObject CreateTimeAverageSensor(string name, string sourceRef, int seconds)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ToolException("A name is required.");
        if (seconds is < 1 or > 600) throw new ToolException("seconds must be 1-600.");
        var sourceId = ResolveTemperatureId(sourceRef);
        if (Read(() => _engine.CustomSensors.Cast<object>().Any(s => string.Equals(DisplayName(s), name, StringComparison.OrdinalIgnoreCase))))
            throw new ToolException($"A custom sensor named '{name}' already exists.");

        var created = OnFanControlThread(() =>
        {
            var sensor = _engine.AddCustomSensor(CustomSensorType.TimeAverage, name);
            if (sensor is not IConfigurable<ITimeAverageSensorConfig> avg)
                throw new ToolException("This FanControl version does not allow configuring the time-average sensor; finish it in the UI.");
            var c = new SerializableTimeAverageSensor(avg.Config)
            {
                SelectedTime = seconds,
                SelectedTempSource = new SerializableSensorId { Identifier = sourceId },
            };
            avg.UpdateConfig(c);
            return (object)sensor;
        });

        return new JsonObject
        {
            ["id"] = (created as ISensorId)?.Identifier,
            ["name"] = DisplayName(created),
            ["source"] = sourceId,
            ["seconds"] = seconds,
            ["note"] = "Use this id as temperature_source in update_fan_curve.",
        };
    }

    public JsonObject DeleteFanCurve(string name)
    {
        var curve = FindCurve(name);
        var curveName = ((IFanCurveId)curve).Name;
        var users = Read(() => _engine.Controls.Cast<object>()
            .Where(c => string.Equals((c as IConfigured<IControlConfig>)?.Config.SelectedFanCurve?.Name, curveName, StringComparison.OrdinalIgnoreCase))
            .Select(c => DisplayName(c)).ToList());
        var mixUsers = Read(() => _engine.FanCurves.Cast<object>()
            .Where(c => (c as IConfigured<IFanCurveConfig>)?.Config is IMixFanCurveConfig mix && mix.SelectedFanCurves?.Any(m => string.Equals(m.Name, curveName, StringComparison.OrdinalIgnoreCase)) == true)
            .Select(c => ((IFanCurveId)c).Name).ToList());
        if (users.Count > 0 || mixUsers.Count > 0)
            throw new ToolException($"'{curveName}' is still used by: {string.Join(", ", users.Concat(mixUsers))}. Assign another curve first.");
        OnFanControlThread(() => { _engine.RemoveFanCurve((IFanCurveId)curve); return true; });
        return new JsonObject { ["deleted"] = curveName };
    }

    public JsonObject CreateMixSensor(string name, IReadOnlyList<string> sourceRefs, string function)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ToolException("A name is required.");
        if (sourceRefs.Count < 2) throw new ToolException("A mix sensor needs at least 2 sources.");
        if (!Enum.TryParse<SensorMixFunction>(function, ignoreCase: true, out var fn))
            throw new ToolException($"function must be one of: {string.Join(", ", Enum.GetNames<SensorMixFunction>())}.");
        var ids = sourceRefs.Select(ResolveTemperatureId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (Read(() => _engine.CustomSensors.Cast<object>().Any(s => string.Equals(DisplayName(s), name, StringComparison.OrdinalIgnoreCase))))
            throw new ToolException($"A custom sensor named '{name}' already exists.");

        var created = OnFanControlThread(() =>
        {
            var sensor = _engine.AddCustomSensor(CustomSensorType.Mix, name);
            if (sensor is not IConfigurable<IMixSensorConfig> mix)
                throw new ToolException("This FanControl version does not allow configuring the mix sensor; finish it in the UI.");
            mix.UpdateConfig(new SerializableMixSensor(mix.Config)
            {
                SelectedMixFunction = fn,
                SelectedSensors = ids.Select(i => (ISensorId)new SerializableSensorId { Identifier = i }).ToList(),
                AllowMissingSensor = false,
            });
            return (object)sensor;
        });
        return new JsonObject
        {
            ["id"] = (created as ISensorId)?.Identifier,
            ["name"] = DisplayName(created),
            ["function"] = fn.ToString(),
            ["sources"] = new JsonArray(ids.Select(i => (JsonNode)i).ToArray()),
        };
    }

    /// <summary>Finds a custom sensor that already does what we need (same type, same source, same window) so plans can reuse it.</summary>
    public string? FindTimeAverageSensor(string sourceId, int seconds)
        => Read(() => _engine.CustomSensors.Cast<object>()
            .Where(s => GetProperty(s, "Config") is ITimeAverageSensorConfig c && c.SelectedTime == seconds
                        && string.Equals(c.SelectedTempSource?.Identifier, sourceId, StringComparison.OrdinalIgnoreCase))
            .Select(s => (s as ISensorId)?.Identifier).FirstOrDefault());

    public string? FindMixSensor(IReadOnlyCollection<string> sourceIds, string function)
        => Read(() => _engine.CustomSensors.Cast<object>()
            .Where(s => GetProperty(s, "Config") is IMixSensorConfig c
                        && string.Equals(c.SelectedMixFunction.ToString(), function, StringComparison.OrdinalIgnoreCase)
                        && c.SelectedSensors.Count == sourceIds.Count
                        && c.SelectedSensors.All(x => sourceIds.Contains(x.Identifier, StringComparer.OrdinalIgnoreCase)))
            .Select(s => (s as ISensorId)?.Identifier).FirstOrDefault());

    public bool FanCurveExists(string name)
        => Read(() => _engine.FanCurves.Cast<object>().OfType<IFanCurveId>().Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)));

    public string? FanCurveKind(string name)
        => Read(() => _engine.FanCurves.Cast<object>().FirstOrDefault(c => string.Equals((c as IFanCurveId)?.Name, name, StringComparison.OrdinalIgnoreCase))?.GetType().Name);

    // ------------------------------------------------------------------ restore points

    private readonly RestorePointStore _restorePointStore;
    private List<RestorePoint>? _restorePoints; // loaded from the store on first use
    private readonly object _restoreLock = new();

    private List<RestorePoint> RestorePointList()
    {
        if (_restorePoints is not null) return _restorePoints;
        _restorePoints = _restorePointStore.Load();
        RestorePointStore.Trim(_restorePoints);
        return _restorePoints;
    }

    /// <summary>
    /// Snapshot of every control, fan curve and custom sensor configuration, kept in memory and in
    /// <see cref="RestorePointStore.FileName"/> next to the plugin, so it survives a restart. Restoring brings the
    /// running state back and deletes curves/sensors created afterwards. The saved config file is not touched.
    /// <paramref name="automatic"/> marks restore points the plugin creates itself; they are evicted first.
    /// </summary>
    public JsonObject CreateRestorePoint(string label, bool automatic = false)
    {
        var snapshot = Read(() => (
            Controls: _engine.Controls.Cast<object>().Select(c => Entry(c, SensorKey(c), null, Clone(GetProperty(c, "Config")))).OfType<RestoreEntry>().ToList(),
            Curves: _engine.FanCurves.Cast<object>().Select(c => Entry(c, CurveKey(c), TryGetCurveKind(c, out var k) ? k.ToString() : null, Clone(GetProperty(c, "Config")))).OfType<RestoreEntry>().ToList(),
            Sensors: _engine.CustomSensors.Cast<object>().Select(c => Entry(c, SensorKey(c), TryGetSensorKind(c, out var k) ? k.ToString() : null, Clone(GetProperty(c, "Config")))).OfType<RestoreEntry>().ToList(),
            Hardware: HardwareSensorObjects().Select(c => Entry(c, SensorKey(c), null, CloneHardware(GetProperty(c, "Config")))).OfType<RestoreEntry>().ToList()));
        lock (_restoreLock)
        {
            var list = RestorePointList();
            var now = DateTimeOffset.Now;
            var rp = new RestorePoint($"rp{RestorePointStore.NextNumber(list)}-{now:HHmmss}",
                string.IsNullOrWhiteSpace(label) ? "restore point" : label, now, automatic,
                snapshot.Controls, snapshot.Curves, snapshot.Sensors, snapshot.Hardware, RestorePointStore.CurrentFanControlVersion);
            list.Add(rp);
            RestorePointStore.Trim(list);
            var json = rp.ToJson();
            if (_restorePointStore.Save(list) is { } error) json["warning"] = error + " It is kept in memory until FanControl restarts.";
            return json;
        }
    }

    private static RestoreEntry? Entry(object target, string? key, string? kind, object? config)
        => config is null ? null : new RestoreEntry(target, key, kind, config);

    public JsonArray RestorePoints()
    {
        lock (_restoreLock) return new JsonArray(RestorePointList().Select(r => (JsonNode)r.ToJson()).ToArray());
    }

    public string? RestorePointFile => _restorePointStore.FilePath;

    public JsonObject DeleteRestorePoint(string id)
    {
        lock (_restoreLock)
        {
            var list = RestorePointList();
            var rp = list.FirstOrDefault(r => r.Id == id) ?? throw new ToolException($"Restore point '{id}' not found.");
            list.Remove(rp);
            var json = rp.ToJson();
            json["deleted"] = true;
            if (_restorePointStore.Save(list) is { } error) json["warning"] = error;
            return json;
        }
    }

    /// <param name="force">Also restore a restore point saved by another FanControl version.</param>
    public JsonObject Restore(string? id, bool force = false)
    {
        RestorePoint rp;
        lock (_restoreLock)
        {
            var list = RestorePointList();
            rp = (id is null ? list.LastOrDefault() : list.FirstOrDefault(r => r.Id == id))
                 ?? throw new ToolException(id is null ? "No restore point exists yet." : $"Restore point '{id}' not found.");
        }
        if (rp.FromOtherVersion && !force)
            throw new ToolException($"Restore point '{rp.Id}' was saved by FanControl {rp.FanControlVersion ?? "(unknown version)"}, this is {RestorePointStore.CurrentFanControlVersion}. " +
                                    "Settings this version added would get default values. Pass force=true to restore it anyway.");

        // Entries whose saved config could not be read are skipped, but their keys stay in the snapshot (step 4).
        string Unreadable(string what, RestoreEntry e) => $"{what} '{e.Key ?? "?"}' skipped: its saved config could not be read";

        // Match snapshot entries to the *current* engine objects by identity (control/sensor identifier, curve
        // name), never by object reference: FanControl rebuilds every control, curve and sensor object when a
        // config is loaded or changes are discarded in its UI. Comparing references then matched nothing, the
        // configs went to detached objects and every live curve and sensor was deleted.
        var removedCurves = new JsonArray();
        var removedSensors = new JsonArray();
        var recreated = new JsonArray();
        var skipped = new JsonArray();
        OnFanControlThread(() =>
        {
            // 0. Hardware temperature and fan sensors: only their settings (name, hidden); they cannot be created or removed.
            var liveHardware = HardwareSensorObjects().ToList();
            foreach (var e in rp.HardwareSensors)
                if (e.Config is not { } config) skipped.Add(Unreadable("sensor", e));
                else if (FindLive(liveHardware, e.Target, e.Key, SensorKey) is { } live)
                    Try(() => ApplyConfig(live, config), $"sensor '{e.Key}'", skipped);

            // 1. Find or recreate every custom sensor and curve before configuring any of them: a mix sensor or
            //    mix curve may be listed before the sensors/curves it reads, and FanControl's MixSensor throws
            //    when one of its sources does not exist yet.
            var liveSensors = _engine.CustomSensors.Cast<object>().ToList();
            var sensors = new List<(string Key, object Live, object Config)>();
            foreach (var (target, key, kindName, entryConfig, _) in rp.Sensors)
            {
                if (entryConfig is not { } config) { skipped.Add($"sensor '{key ?? "?"}' skipped: its saved config could not be read"); continue; }
                var live = FindLive(liveSensors, target, key, SensorKey);
                if (live is null && key is not null && Enum.TryParse<CustomSensorType>(kindName, out var kind))
                {
                    live = Try(() => _engine.AddCustomSensor(kind, key[(key.IndexOf('/') + 1)..]), $"sensor '{key}'", skipped);
                    if (live is not null && !string.Equals(SensorKey(live), key, StringComparison.OrdinalIgnoreCase))
                        skipped.Add($"sensor '{key}' was recreated as '{SensorKey(live)}'");
                    else if (live is not null) recreated.Add(key);
                }
                if (live is not null) sensors.Add((key ?? "?", live, config));
                else skipped.Add($"sensor '{key ?? "?"}' could not be recreated");
            }

            var liveCurves = _engine.FanCurves.Cast<object>().ToList();
            var curves = new List<(string Key, object Live, object Config)>();
            foreach (var (target, key, kindName, entryConfig, _) in rp.Curves)
            {
                if (entryConfig is not { } config) { skipped.Add($"fan curve '{key ?? "?"}' skipped: its saved config could not be read"); continue; }
                var live = FindLive(liveCurves, target, key, CurveKey);
                if (live is null && key is not null && Enum.TryParse<FanCurveType>(kindName, out var kind))
                {
                    live = Try(() => _engine.AddFanCurve(kind, key), $"fan curve '{key}'", skipped);
                    if (live is not null) recreated.Add(key);
                }
                if (live is not null) curves.Add((key ?? "?", live, config));
                else skipped.Add($"fan curve '{key ?? "?"}' could not be recreated");
            }

            // 2. Configure: sensors (curves read them), then curves, then controls (they select curves by name).
            //    Hardware controls cannot be created. One item FanControl refuses does not stop the others.
            foreach (var (key, live, config) in sensors) Try(() => ApplyConfig(live, config), $"sensor '{key}'", skipped);
            foreach (var (key, live, config) in curves) Try(() => ApplyConfig(live, config), $"fan curve '{key}'", skipped);
            var liveControls = _engine.Controls.Cast<object>().ToList();
            foreach (var (target, key, _, entryConfig, _) in rp.Controls)
            {
                if (entryConfig is not { } config) skipped.Add($"control '{key ?? "?"}' skipped: its saved config could not be read");
                else if (FindLive(liveControls, target, key, SensorKey) is { } live) Try(() => ApplyConfig(live, config), $"control '{key}'", skipped);
                else skipped.Add($"control '{key ?? "?"}' no longer exists");
            }

            // 4. Remove what was created after the snapshot (by identity). Unreadable entries count as part of it.
            var keepCurves = rp.Curves.Select(c => c.Key).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var curve in _engine.FanCurves.Cast<object>().Where(c => CurveKey(c) is { } k && !keepCurves.Contains(k)).ToList())
            {
                _engine.RemoveFanCurve((IFanCurveId)curve);
                removedCurves.Add(((IFanCurveId)curve).Name);
            }
            var keepSensors = rp.Sensors.Select(s => s.Key).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var sensor in _engine.CustomSensors.Cast<object>().Where(s => SensorKey(s) is { } k && !keepSensors.Contains(k)).ToList())
            {
                _engine.RemoveCustomSensor((ISensorId)sensor);
                removedSensors.Add(((ISensorId)sensor).Identifier);
            }
            return true;
        });
        var result = rp.ToJson();
        result["restored"] = true;
        result["removedFanCurves"] = removedCurves;
        result["removedCustomSensors"] = removedSensors;
        if (recreated.Count > 0) result["recreated"] = recreated;
        if (skipped.Count > 0) result["warnings"] = skipped;
        return result;
    }

    /// <summary>Runs one restore step; a failure becomes a warning instead of aborting the whole restore.</summary>
    private static T? Try<T>(Func<T> step, string what, JsonArray warnings) where T : class
    {
        try { return step(); }
        catch (Exception e)
        {
            var inner = e is TargetInvocationException { InnerException: { } ie } ? ie : e;
            warnings.Add($"{what} could not be restored: {inner.GetType().Name}: {inner.Message}");
            return null;
        }
    }

    private static void Try(Action step, string what, JsonArray warnings) => Try<object>(() => { step(); return what; }, what, warnings);

    private static string? CurveKey(object? o) => (o as IFanCurveId)?.Name;
    private static string? SensorKey(object? o) => (o as ISensorId)?.Identifier;

    /// <summary>The snapshot object itself if it is still live, otherwise the live object with the same key (always the
    /// case for a restore point loaded from disk, which has no snapshot object).</summary>
    internal static object? FindLive(IReadOnlyList<object> live, object? snapshotTarget, string? key, Func<object?, string?> keyOf)
        => live.FirstOrDefault(o => ReferenceEquals(o, snapshotTarget))
           ?? (key is null ? null : live.FirstOrDefault(o => string.Equals(keyOf(o), key, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The kind to recreate a deleted curve with. FanControl's curve classes carry no type property, so it comes from the class name (GraphFanCurve → Graph).</summary>
    internal static bool TryGetCurveKind(object curve, out FanCurveType kind) => TryParseKind(curve, "FanCurve", out kind);

    /// <summary>The kind to recreate a deleted custom sensor with: its CustomSensorType property, else the class name (TimeAverageSensor → TimeAverage).</summary>
    internal static bool TryGetSensorKind(object sensor, out CustomSensorType kind)
    {
        if (GetProperty(sensor, "CustomSensorType") is CustomSensorType k) { kind = k; return true; }
        return TryParseKind(sensor, "Sensor", out kind);
    }

    /// <summary>Maps an engine class name such as GraphFanCurve / TimeAverageSensor to its FanCurveType / CustomSensorType.</summary>
    internal static bool TryParseKind<TEnum>(object target, string suffix, out TEnum kind) where TEnum : struct, Enum
    {
        var name = target.GetType().Name;
        if (name.EndsWith(suffix, StringComparison.Ordinal)) name = name[..^suffix.Length];
        return Enum.TryParse(name, ignoreCase: false, out kind);
    }

    /// <summary>A hardware sensor's settings (name, hidden) copied with FanControl's own copy constructor. Only for hardware
    /// sensors: a custom sensor's config would lose its own fields, which is why <see cref="Clone"/> does not do this.</summary>
    private static object? CloneHardware(object? config) => config is ISensorConfig c ? new SerializableSensorConfig(c) : null;

    /// <summary>Hardware temperature and fan (speed) sensors, hidden ones included; custom sensors are not among them.</summary>
    private IEnumerable<object> HardwareSensorObjects()
        => _engine.Temperatures.Cast<object>().Concat(_engine.SpeedSensors.Cast<object>());

    /// <summary>Shows or hides a control, fan sensor, temperature sensor or fan curve in FanControl's UI. Hidden items keep
    /// working; only their visibility changes.</summary>
    public JsonObject SetHidden(string reference, bool hidden, string? kind)
    {
        var items = Read(() =>
            _engine.Controls.Cast<object>().Select(o => (Kind: "control", Obj: o))
                .Concat(_engine.SpeedSensors.Cast<object>().Select(o => (Kind: "fan", Obj: o)))
                .Concat(_engine.Temperatures.Cast<object>().Concat(_engine.CustomSensors).Select(o => (Kind: "temperature", Obj: o)))
                .Concat(_engine.FanCurves.Cast<object>().Select(o => (Kind: "curve", Obj: o)))
                .ToList());
        var keyed = items.Select(i => (i.Kind, Id: i.Kind == "curve" ? (i.Obj as IFanCurveId)?.Name ?? "" : (i.Obj as ISensorId)?.Identifier ?? "",
            Names: i.Kind == "curve" ? [(i.Obj as IFanCurveId)?.Name ?? ""] : new[] { DisplayName(i.Obj) ?? "", (i.Obj as ISensorSource)?.Name ?? "" })).ToList();
        var index = PickItem(keyed.Select(k => (k.Kind, k.Id, (IReadOnlyList<string>)k.Names)).ToList(), reference, kind);
        var (itemKind, target) = items[index];

        if (itemKind == "control")
        {
            var json = UpdateControl(keyed[index].Id, cfg => cfg.IsHidden = hidden);
            json["kind"] = itemKind;
            return json;
        }
        var config = GetProperty(target, "Config");
        var isHardware = Read(() => HardwareSensorObjects().Any(o => ReferenceEquals(o, target)));
        var copy = itemKind != "curve" && isHardware ? CloneHardware(config) : Clone(config);
        var prop = copy?.GetType().GetProperty("IsHidden");
        if (copy is null || ReferenceEquals(copy, config) || prop is not { CanWrite: true })
            throw new ToolException($"The hidden flag of {itemKind} '{keyed[index].Id}' ({target.GetType().Name}) cannot be changed by the plugin; hide or show it in the FanControl UI.");
        prop.SetValue(copy, hidden);
        OnFanControlThread(() => { ApplyConfig(target, copy); return true; });
        return new JsonObject { ["kind"] = itemKind, ["id"] = keyed[index].Id, ["name"] = keyed[index].Names[0], ["hidden"] = hidden };
    }

    /// <summary>Index of the item matching <paramref name="reference"/>: by id first, else by a unique name. Names shared by
    /// different kinds (a control and its fan sensor are often named alike) need the id or <paramref name="kind"/>.</summary>
    internal static int PickItem(IReadOnlyList<(string Kind, string Id, IReadOnlyList<string> Names)> items, string reference, string? kind)
    {
        if (string.IsNullOrWhiteSpace(reference)) throw new ToolException("An item id or name is required.");
        if (kind is not null && kind is not ("control" or "fan" or "temperature" or "curve"))
            throw new ToolException("'kind' must be control, fan, temperature or curve.");
        var candidates = Enumerable.Range(0, items.Count).Where(i => kind is null || items[i].Kind == kind).ToList();
        var byId = candidates.Where(i => string.Equals(items[i].Id, reference, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byId.Count == 1) return byId[0];
        var byName = (byId.Count > 1 ? byId : candidates)
            .Where(i => items[i].Names.Any(n => string.Equals(n, reference, StringComparison.OrdinalIgnoreCase))).ToList();
        if (byName.Count == 1) return byName[0];
        if (byName.Count > 1)
            throw new ToolException($"'{reference}' matches several items, use the id or kind: {string.Join(", ", byName.Select(i => $"{items[i].Kind} {items[i].Id}"))}");
        throw new ToolException($"No {kind ?? "control, fan, temperature sensor or fan curve"} with id or name '{reference}'.");
    }

    /// <summary>Copies a config object with FanControl's own copy constructors so later edits cannot change the snapshot.</summary>
    private static object? Clone(object? config) => config switch
    {
        null => null,
        IControlConfig c => new SerializableControlConfig(c),
        IGraphFanCurveConfig c => new SerializableGraphFanCurve(c),
        ILinearFanCurveConfig c => new SerializableLinearFanCurve(c),
        IMixFanCurveConfig c => new SerializableMixFanCurve(c),
        IAutoFanCurveConfig c => new SerializableAutoFanCurve(c),
        ITriggerFanCurveConfig c => new SerializableTriggerFanCurve(c),
        ITimeAverageSensorConfig c => new SerializableTimeAverageSensor(c),
        IMixSensorConfig c => new SerializableMixSensor(c),
        IOffsetSensorConfig c => new SerializableOffsetSensor(c),
        _ => config, // other types are replaced (not mutated) by FanControl, so the reference is a stable snapshot
    };

    /// <summary>Calls IConfigurable&lt;T&gt;.UpdateConfig for whichever T the target implements and the config fits.</summary>
    private static void ApplyConfig(object target, object config)
    {
        // Pick the most specific matching interface (e.g. IControlConfig over ISensorConfig).
        var candidates = target.GetType().GetInterfaces()
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IConfigurable<>) && i.GetGenericArguments()[0].IsInstanceOfType(config))
            .ToList();
        var best = candidates.FirstOrDefault(c => candidates.All(o => o == c || !c.GetGenericArguments()[0].IsAssignableFrom(o.GetGenericArguments()[0])));
        best?.GetMethod("UpdateConfig")!.Invoke(target, [config]);
    }

    public JsonObject DeleteCustomSensor(string reference)
    {
        var sensors = Read(() => _engine.CustomSensors.Cast<object>().OfType<ISensorSource>().ToList());
        var sensor = sensors.FirstOrDefault(s => string.Equals(s.Identifier, reference, StringComparison.OrdinalIgnoreCase))
                     ?? sensors.FirstOrDefault(s => string.Equals(DisplayName(s), reference, StringComparison.OrdinalIgnoreCase))
                     ?? throw new ToolException($"Custom sensor '{reference}' not found. Only custom sensors (mix, time average, offset, file) can be deleted.");

        // Refuse while anything still reads from it (curves or other custom sensors).
        var users = Read(() => _engine.FanCurves.Cast<object>().Select(c => (Name: (c as IFanCurveId)?.Name, Config: (object?)(c as IConfigured<IFanCurveConfig>)?.Config))
            .Concat(_engine.CustomSensors.Cast<object>().Where(s => !ReferenceEquals(s, sensor)).Select(s => (Name: DisplayName(s), Config: GetProperty(s, "Config"))))
            .Where(x => x.Config is not null && ConfigToJson(x.Config).ToJsonString().Contains($"\"{sensor.Identifier}\"", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Name).ToList());
        if (users.Count > 0) throw new ToolException($"'{DisplayName(sensor)}' is still used by: {string.Join(", ", users)}.");

        OnFanControlThread(() => { _engine.RemoveCustomSensor(sensor); return true; });
        return new JsonObject { ["deleted"] = sensor.Identifier };
    }

    private object FindCurve(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ToolException("A fan curve name is required.");
        var curves = Read(() => _engine.FanCurves.Cast<object>().ToList());
        return curves.FirstOrDefault(c => string.Equals((c as IFanCurveId)?.Name, name, StringComparison.OrdinalIgnoreCase))
               ?? throw new ToolException($"Fan curve '{name}' not found. Available: {string.Join(", ", curves.OfType<IFanCurveId>().Select(c => c.Name))}");
    }

    private string ResolveTemperatureId(string reference)
    {
        var sensors = Read(() => _engine.Temperatures.Cast<object>().Concat(_engine.CustomSensors).OfType<ISensorSource>().ToList());
        var byId = sensors.FirstOrDefault(s => string.Equals(s.Identifier, reference, StringComparison.OrdinalIgnoreCase));
        if (byId is not null) return byId.Identifier;
        var byName = sensors.Where(s => string.Equals(DisplayName(s), reference, StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(s.Name, reference, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byName.Count == 1) return byName[0].Identifier;
        if (byName.Count > 1) throw new ToolException($"Temperature source '{reference}' is ambiguous, use the id: {string.Join(", ", byName.Select(s => s.Identifier))}");
        throw new ToolException($"Temperature source '{reference}' not found. Use list_temperatures for ids.");
    }

    // ------------------------------------------------------------------ helpers

    private JsonObject UpdateControl(string controlRef, Action<SerializableControlConfig> mutate)
    {
        var control = FindControl(controlRef);
        var configurable = control as IConfigurable<IControlConfig>
                           ?? throw new ToolException("This control cannot be configured.");

        OnFanControlThread(() =>
        {
            var copy = new SerializableControlConfig(configurable.Config);
            mutate(copy);
            configurable.UpdateConfig(copy);
            return true;
        });
        return ControlToJson(control) ?? new JsonObject();
    }

    private object FindControl(string reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) throw new ToolException("A control id or name is required.");
        var controls = Read(() => _engine.Controls.Cast<object>().ToList());

        object? match = controls.FirstOrDefault(c => string.Equals((c as ISensorId)?.Identifier, reference, StringComparison.OrdinalIgnoreCase));
        if (match is not null) return match;

        var byName = controls.Where(c =>
            string.Equals(DisplayName(c), reference, StringComparison.OrdinalIgnoreCase) ||
            string.Equals((c as ISensorSource)?.Name, reference, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byName.Count == 1) return byName[0];
        if (byName.Count > 1) throw new ToolException($"'{reference}' is ambiguous, use the id. Candidates: {string.Join(", ", byName.Select(c => (c as ISensorId)?.Identifier))}");

        throw new ToolException($"Control '{reference}' not found. Use list_controls to see ids and names.");
    }

    private static string? DisplayName(object sensor)
    {
        var nick = ((sensor as IConfigured<ISensorConfig>)?.Config ?? (sensor as IConfigured<IControlConfig>)?.Config)?.NickName;
        return string.IsNullOrWhiteSpace(nick) ? (sensor as ISensorSource)?.Name : nick;
    }

    private static JsonArray SensorsToJson(IEnumerable<object> sensors, bool includeHidden)
    {
        var arr = new JsonArray();
        foreach (var s in sensors)
        {
            if (s is not ISensorSource src) continue;
            var config = (s as IConfigured<ISensorConfig>)?.Config;
            var hidden = (config as IHidden)?.IsHidden ?? false;
            if (hidden && !includeHidden) continue;
            var o = new JsonObject
            {
                ["id"] = src.Identifier,
                ["name"] = DisplayName(s),
                ["originalName"] = src.Name,
                ["origin"] = src.Origin,
                ["type"] = src.Type.ToString(),
                ["value"] = Round(src.Value),
                ["unit"] = Unit(src.Type),
            };
            if (s is FanControl.Domain.CustomSensors.BaseCustomSensor)
            {
                o["customSensorType"] = s.GetType().Name.Replace("Sensor", "");
                var customConfig = GetProperty(s, "Config");
                if (customConfig is not null) o["config"] = ConfigToJson(customConfig);
            }
            if (hidden) o["hidden"] = true;
            arr.Add(o);
        }
        return arr;
    }

    private static JsonObject? ControlToJson(object c)
    {
        if (c is not ISensorSource src) return null;
        var config = (c as IConfigured<IControlConfig>)?.Config;
        var o = new JsonObject
        {
            ["id"] = src.Identifier,
            ["name"] = DisplayName(c),
            ["originalName"] = src.Name,
            ["origin"] = src.Origin,
            ["currentPercent"] = Round(src.Value),
        };
        if (c is IControl ctrl)
        {
            o["targetCommand"] = Round(ctrl.CurrentCommand);
            o["externalOverride"] = ctrl.ExternalSourceOverride;
            if (InterfaceProperty(ctrl, "InAvoidMode") is bool avoid) o["avoidMode"] = avoid; // V266+
        }
        if (config is not null)
        {
            o["enabled"] = config.Enable;
            o["manualControl"] = config.ManualControl;
            o["manualPercent"] = config.ManualControlValue;
            o["fanCurve"] = config.SelectedFanCurve?.Name;
            o["pairedFanSensorId"] = PairedFanSensorId(c, config);
            if (PairedFanSensorMode(config) is { } mode) o["pairedFanSensorMode"] = mode;
            o["offset"] = config.SelectedOffset;
            o["minimumPercent"] = config.MinimumPercent;
            o["stepUp"] = config.SelectedCommandStepUp;
            o["stepDown"] = config.SelectedCommandStepDown;
            o["start"] = config.SelectedStart;
            o["stop"] = config.SelectedStop;
            if (config.IsHidden) o["hidden"] = true;
        }
        return o;
    }

    // FanControl V289 changed IControlConfig.PairedFanSensor from ISensorId to IPairedFanSensorConfig (Mode + Identifier).
    // A direct call binds to one of the two signatures and throws MissingMethodException on the other side of that change,
    // so the pairing is read by reflection: one build works with V285 to V289.

    /// <summary>The fan sensor a control is paired with: the engine's effective one (it resolves V289's "use default"
    /// mode), else the one in the config.</summary>
    private static string? PairedFanSensorId(object control, IControlConfig config)
    {
        if (GetProperty(control, "PairedFanSensor") is ISensorId live && !string.IsNullOrEmpty(live.Identifier))
            return live.Identifier;
        if (string.Equals(PairedFanSensorMode(config), "None", StringComparison.Ordinal)) return null;
        return (GetProperty(config, "PairedFanSensor") as ISensorId)?.Identifier;
    }

    /// <summary>V289+: how the pairing is chosen (UseDefault, Custom, None); null on older FanControl versions.</summary>
    private static string? PairedFanSensorMode(IControlConfig config) =>
        GetProperty(config, "PairedFanSensor") is { } paired ? GetProperty(paired, "Mode")?.ToString() : null;

    /// <summary>Generic dump of public scalar config properties (fan curve points, sources, hysteresis...).</summary>
    private static JsonObject ConfigToJson(object config)
    {
        var o = new JsonObject();
        foreach (var p in config.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (p.GetIndexParameters().Length > 0) continue;
            object? value;
            try { value = p.GetValue(config); } catch { continue; }
            o[ToCamel(p.Name)] = ToNode(value, 0);
        }
        return o;
    }

    private static JsonNode? ToNode(object? value, int depth)
    {
        switch (value)
        {
            case null: return null;
            case string s: return s;
            case bool b: return b;
            case float f: return Math.Round(f, 2);
            case double d: return Math.Round(d, 2);
            case int or long or short or byte: return JsonValue.Create(Convert.ToInt64(value));
            case Enum e: return e.ToString();
            case ISensorId sid: return sid.Identifier;
            case IFanCurveId fid: return fid.Name;
        }
        if (depth > 2) return value.ToString();
        if (value is System.Collections.IEnumerable list)
        {
            var arr = new JsonArray();
            foreach (var item in list) arr.Add(ToNode(item, depth + 1));
            return arr;
        }
        var t = value.GetType();
        if (t.IsValueType || t.Namespace?.StartsWith("FanControl", StringComparison.Ordinal) == true)
        {
            var o = new JsonObject();
            foreach (var p in t.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (p.GetIndexParameters().Length > 0) continue;
                try { o[ToCamel(p.Name)] = ToNode(p.GetValue(value), depth + 1); } catch { }
            }
            return o;
        }
        return value.ToString();
    }

    private static string ToCamel(string s) => s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s[1..];

    private static string? Unit(BackendSensorType type) => type switch
    {
        BackendSensorType.Temperature => "°C",
        BackendSensorType.RPM => "RPM",
        BackendSensorType.Control or BackendSensorType.UsagePercent => "%",
        BackendSensorType.Frequency => "MHz",
        BackendSensorType.Voltage => "V",
        BackendSensorType.Power => "W",
        _ => null,
    };

    private static JsonNode? Round(float? v) => v is null || float.IsNaN(v.Value) ? null : JsonValue.Create(Math.Round(v.Value, 1));

    /// <summary>Reads engine collections while the engine is not mid-update.</summary>
    private T Read<T>(Func<T> read)
    {
        if (_engineLock is null) return read();
        var taken = false;
        try
        {
            Monitor.TryEnter(_engineLock, TimeSpan.FromSeconds(2), ref taken);
            return read();
        }
        finally
        {
            if (taken) Monitor.Exit(_engineLock);
        }
    }

    /// <summary>
    /// Runs a mutation on the thread FanControl itself uses for it: the WPF dispatcher in desktop mode
    /// (so the UI stays consistent), otherwise under the engine lock.
    /// </summary>
    private T OnFanControlThread<T>(Func<T> action)
    {
        var app = EngineLocator.GetWpfApplication();
        if (app is not null)
        {
            var dispatcher = app.GetType().GetProperty("Dispatcher")?.GetValue(app);
            var invoke = dispatcher?.GetType().GetMethod("Invoke", [typeof(Func<T>)])
                         ?? dispatcher?.GetType().GetMethods().FirstOrDefault(m => m.Name == "Invoke" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)?.MakeGenericMethod(typeof(T));
            if (invoke is not null)
            {
                try { return (T)invoke.Invoke(dispatcher, [action])!; }
                catch (TargetInvocationException e) when (e.InnerException is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                    throw;
                }
            }
        }
        return Read(action);
    }

    private static T? GetField<T>(object target, string name) where T : class
    {
        for (var t = target.GetType(); t is not null; t = t.BaseType)
        {
            var f = t.GetField(name, AnyInstance | BindingFlags.DeclaredOnly);
            if (f is not null) return f.GetValue(target) as T;
        }
        return null;
    }

    /// <summary>The config folder; FanControl before V261 has no such property.</summary>
    private static string? ConfigFolder(object? state) => state is null ? null : InterfaceProperty(state, "ConfigFolder") as string;

    /// <summary>A property that newer FanControl versions add to an engine interface, read by name so the plugin also
    /// builds and runs against versions without it. Looks at the class, then at its interfaces (explicit implementations).</summary>
    internal static object? InterfaceProperty(object target, string name)
    {
        try
        {
            var t = target.GetType();
            var p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public)
                    ?? t.GetInterfaces().Select(i => i.GetProperty(name)).FirstOrDefault(x => x is not null);
            return p?.GetValue(target);
        }
        catch { return null; }
    }

    private static object? GetProperty(object target, string name)
    {
        try { return target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public)?.GetValue(target); }
        catch { return null; }
    }
}

