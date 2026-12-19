using System.Reflection;
using System.Windows;
using FanControl.Domain;
using FanControl.Domain.Engine;
using FanControl.Domain.Interfaces;
using FanControl.MCP.Engine;
using FanControl.Serializable;
using FanControl.Serializable.Interfaces;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using static EngineTests;

/// <summary>
/// Restore points kept in a file: every config kind survives the round trip (with the fallback settings and with
/// FanControl's own service settings), and a restore point taken before a simulated restart restores the engine.
/// </summary>
static class RestorePointPersistenceTests
{
    public static void Run(Action<string, bool, string> check, MethodInfo load)
    {
        var dir = Path.Combine(Path.GetTempPath(), "fancontrol-mcp-rp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            RoundTrip(check, "fallback settings", RestorePointStore.FallbackSettings(), Path.Combine(dir, "fallback.json"));
            if (FanControlServiceSettings() is { } fc) RoundTrip(check, "FanControl's settings", fc, Path.Combine(dir, "fancontrol.json"));
            else if (!File.Exists(ServiceDll)) Console.WriteLine("SKIP  restore points file with FanControl's service settings: no FanControl.Service (before V268)");
            else check("restore points file: FanControl's own serializer settings found", false, "FanControl.Service.dll not loadable");
            check("restore points file: config types limited to FanControl's Serializable classes",
                RestorePointStore.ConfigType("FanControl.Serializable.SerializableGraphFanCurve") is not null
                && RestorePointStore.ConfigType("System.Diagnostics.Process") is null
                && RestorePointStore.ConfigType("FanControl.Serializable.SerializableGraphFanCurve, System.Diagnostics.Process") is null, "");
            Restart(check, load, Path.Combine(dir, RestorePointStore.FileName));
            Tampered(check, load, Path.Combine(dir, "tampered.json"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static string ServiceDll => Path.Combine(Environment.GetEnvironmentVariable("FANCONTROL_DIR") ?? @"C:\Program Files (x86)\FanControl", "FanControl.Service.dll");

    /// <summary>FanControl's serializer settings exactly as its service builds them (V289: FanControlServiceExtension).</summary>
    private static JsonSerializerSettings? FanControlServiceSettings()
    {
        try
        {
            var type = Assembly.LoadFrom(ServiceDll).GetType("FanControl.Service.FanControlServiceExtension");
            return type?.GetMethod("GetSerializerSettings", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(null, null) as JsonSerializerSettings;
        }
        catch { return null; }
    }

    /// <summary>One restore point holding every config kind, saved and read back by a second store.</summary>
    private static void RoundTrip(Action<string, bool, string> check, string what, JsonSerializerSettings settings, string path)
    {
        var hysteresis = new SerializableHysteresisConfig { HysteresisValueUp = 2, HysteresisValueDown = 3.5, ResponseTimeUp = 3, ResponseTimeDown = 8, IgnoreHysteresisAtLimits = true };
        object[] curves =
        [
            new SerializableGraphFanCurve { Name = "CPU", SelectedTempSource = Id("/cpu/temp"), Points = [new Point(40, 20), new Point(70.5, 55.25), new Point(90, 100)], MaximumTemperature = 120, MinimumTemperature = 20, MaximumCommand = 100, IsHidden = true, HysteresisConfig = hysteresis },
            new SerializableLinearFanCurve { Name = "GPU", SelectedTempSource = Id("Mix/Hottest"), MinimumTemperature = 40, MaximumTemperature = 80, MinimumFanSpeed = 25, MaximumFanSpeed = 100, HysteresisConfig = hysteresis },
            new SerializableMixFanCurve { Name = "Case mix", SelectedFanCurves = [new SerializableFanCurve { Name = "CPU" }, new SerializableFanCurve { Name = "GPU" }], SelectedMixFunction = MixFunction.Max },
            new SerializableAutoFanCurve { Name = "Radiator", SelectedTempSource = Id("Time/CPU avg"), MinFanSpeed = 30, MaxFanSpeed = 100, IdleTemperature = 35, LoadTemperature = 70, Step = 2, Deadband = 5 },
            new SerializableTriggerFanCurve { Name = "Trigger", SelectedTempSource = Id("/cpu/temp"), IdleFanSpeed = 20, LoadFanSpeed = 80, IdleTemperature = 50, LoadTemperature = 75, ResponseTimeConfig = new SerializableResponseTimeConfig { ResponseTimeUp = 2, ResponseTimeDown = 9 } },
            new SerializableFlatFanCurve { Name = "Flat", Percent = 42.5f },
            new SerializableSyncFanCurve { Name = "Sync", SelectedControl = Id("/lpc/control/1"), SelectedOffset = 5, Proportional = true },
        ];
        object[] sensors =
        [
            new SerializableTimeAverageSensor { Identifier = "Time/CPU avg", NickName = "CPU avg", SelectedTime = 10, SelectedTempSource = Id("/cpu/temp") },
            new SerializableMixSensor { Identifier = "Mix/Hottest", NickName = "Hottest", SelectedMixFunction = SensorMixFunction.Max, SelectedSensors = [Id("Time/CPU avg"), Id("/gpu/temp")] },
            new SerializableOffsetSensor { Identifier = "Offset/Water", NickName = "Water", SelectedTempSource = Id("/cpu/temp"), Offset = -2.5, Proportional = true },
            new SerializableFileSensor { Identifier = "File/Ext", NickName = "Ext", FileFullName = @"C:\temp\ext.sensor", FileName = "ext.sensor" },
        ];
        var control = new SerializableControlConfig
        {
            Identifier = "/lpc/control/1", NickName = "Front", Enable = true, SelectedFanCurve = new SerializableFanCurve { Name = "Case mix" },
            SelectedStart = 16, SelectedStop = 7, MinimumPercent = 10, SelectedOffset = 1.5f, SelectedCommandStepUp = 8, SelectedCommandStepDown = 4,
            ManualControl = true, ManualControlValue = 55, SelectedActivation = 2,
            // SelectedCommandStep (legacy, overrides Up/Down) is left out: FanControl's own settings do not write it either.
        };
        SetPairedFan(control, "/lpc/fan/1");
        typeof(SerializableControlConfig).GetProperty("MaximumPercent")?.SetValue(control, 90); // newer FanControl only
        var hardware = new SerializableSensorConfig { Identifier = "/cpu/temp", NickName = "CPU die", IsHidden = true };

        var created = new DateTimeOffset(2026, 12, 19, 14, 30, 5, TimeSpan.FromHours(1));
        var original = new RestorePoint("rp7-143005", "round trip", created, true,
            [new RestoreEntry(new object(), "/lpc/control/1", null, control)],
            curves.Select(c => new RestoreEntry(new object(), ((IFanCurveId)c).Name, c.GetType().Name.Replace("Serializable", "").Replace("FanCurve", ""), c)).ToList(),
            sensors.Select(s => new RestoreEntry(new object(), ((ISensorId)s).Identifier, s.GetType().Name.Replace("Serializable", "").Replace("Sensor", ""), s)).ToList(),
            [new RestoreEntry(new object(), "/cpu/temp", null, hardware)], RestorePointStore.CurrentFanControlVersion);

        var error = new RestorePointStore(path, settings).Save([original]);
        var loaded = new RestorePointStore(path, settings).Load();
        check($"restore points file ({what}): saved and read back", error is null && loaded.Count == 1, error ?? $"{loaded.Count} restore points");
        if (loaded.Count != 1) return;
        var rp = loaded[0];
        check($"restore points file ({what}): id, label, time and automatic flag",
            rp.Id == original.Id && rp.Label == original.Label && rp.Created == created && rp.Automatic, $"{rp.Id} {rp.Label} {rp.Created:o} {rp.Automatic}");

        var serializer = JsonSerializer.Create(settings);
        var bad = new List<string>();
        foreach (var (before, after) in original.Controls.Concat(original.Curves).Concat(original.Sensors).Concat(original.HardwareSensors)
                     .Zip(rp.Controls.Concat(rp.Curves).Concat(rp.Sensors).Concat(rp.HardwareSensors)))
        {
            if (before.Config!.GetType() != after.Config?.GetType() || before.Key != after.Key || before.Kind != after.Kind || after.Target is not null)
                bad.Add($"{before.Key}: {after.Config?.GetType().Name ?? "unreadable"} {after.Key} {after.Kind}");
            else if (after.Config is null || !JToken.DeepEquals(JToken.FromObject(before.Config!, serializer), JToken.FromObject(after.Config, serializer)))
                bad.Add($"{before.Key}: {(after.Config is null ? "unreadable" : JToken.FromObject(after.Config, serializer).ToString(Formatting.None))}");
        }
        var count = original.Controls.Count + original.Curves.Count + original.Sensors.Count + original.HardwareSensors.Count;
        check($"restore points file ({what}): every config kind round-trips unchanged",
            bad.Count == 0 && rp.Controls.Count + rp.Curves.Count + rp.Sensors.Count + rp.HardwareSensors.Count == count, string.Join("; ", bad));

        if (rp.Curves[0].Config is not IGraphFanCurveConfig graph || rp.Controls[0].Config is not SerializableControlConfig c
            || rp.Sensors[1].Config is not IMixSensorConfig mix)
        {
            check($"restore points file ({what}): nested values (points, hysteresis, paired sensor, curve reference)", false, "a config did not read back");
            return;
        }
        check($"restore points file ({what}): nested values (points, hysteresis, paired sensor, curve reference)",
            graph.Points.Count == 3 && graph.Points[1] == new Point(70.5, 55.25) && graph.HysteresisConfig.HysteresisValueDown == 3.5 && graph.HysteresisConfig.ResponseTimeDown == 8
            && graph.SelectedTempSource?.Identifier == "/cpu/temp" && graph.IsHidden
            && PairedFanId(c) == "/lpc/fan/1" && c.SelectedFanCurve?.Name == "Case mix" && c.ManualControlValue == 55 && c.SelectedCommandStepUp == 8 && c.SelectedCommandStepDown == 4
            && mix.SelectedSensors.Select(s => s.Identifier).SequenceEqual(["Time/CPU avg", "/gpu/temp"]), "");
    }

    // V289 changed PairedFanSensor from ISensorId to IPairedFanSensorConfig (Identifier + Mode); set and read it either way.
    private static void SetPairedFan(SerializableControlConfig control, string id)
    {
        var prop = typeof(SerializableControlConfig).GetProperty("PairedFanSensor")!;
        object value;
        if (prop.PropertyType == typeof(ISensorId)) value = new SerializableSensorId { Identifier = id };
        else
        {
            var t = prop.PropertyType.Assembly.GetTypes().First(t => t.Name == "SerializablePairedFanSensorConfig");
            value = Activator.CreateInstance(t)!;
            t.GetProperty("Identifier")!.SetValue(value, id);
            var mode = t.GetProperty("Mode")!;
            mode.SetValue(value, Enum.ToObject(mode.PropertyType, 1));
        }
        prop.SetValue(control, value);
    }

    private static string? PairedFanId(SerializableControlConfig control)
    {
        var v = typeof(SerializableControlConfig).GetProperty("PairedFanSensor")!.GetValue(control);
        return v?.GetType().GetProperty("Identifier")?.GetValue(v) as string;
    }

    /// <summary>A restore point outlives the bridge (FanControl or its service restarting, the plugin reloading) and
    /// restores by identity onto the engine objects built after the restart.</summary>
    private static void Restart(Action<string, bool, string> check, MethodInfo load, string file)
    {
        var config = new SerializableFanControlConfig
        {
            CustomSensors =
            [
                new SerializableTimeAverageSensor { Identifier = "Time/CPU avg", NickName = "CPU avg", SelectedTime = 10, SelectedTempSource = Id("/cpu/temp") },
                new SerializableTimeAverageSensor { Identifier = "Time/GPU avg", NickName = "GPU avg", SelectedTime = 5, SelectedTempSource = Id("/gpu/temp") },
                new SerializableMixSensor { Identifier = "Mix/Hottest", NickName = "Hottest", SelectedMixFunction = SensorMixFunction.Max, SelectedSensors = [Id("Time/CPU avg"), Id("Time/GPU avg")] },
            ],
            FanCurves =
            [
                new SerializableMixFanCurve { Name = "Case mix", SelectedFanCurves = [new SerializableFanCurve { Name = "CPU" }, new SerializableFanCurve { Name = "GPU" }] },
                new SerializableGraphFanCurve { Name = "CPU", SelectedTempSource = Id("Time/CPU avg"), Points = [new Point(30, 20), new Point(80, 100)] },
                new SerializableLinearFanCurve { Name = "GPU", SelectedTempSource = Id("Mix/Hottest"), MinimumTemperature = 40, MaximumTemperature = 80, MinimumFanSpeed = 25, MaximumFanSpeed = 100 },
                new SerializableAutoFanCurve { Name = "Radiator", SelectedTempSource = Id("Time/CPU avg"), MinFanSpeed = 30, MaxFanSpeed = 100, IdleTemperature = 35, LoadTemperature = 70, Step = 2, Deadband = 5 },
            ],
        };
        var engine = new FanControlEngine(Stub.Of<IComputerAccessLayer>(), Stub.Of<IApplicationState>(), Stub.Of<IApplicationClock>(), Stub.Of<ILogger>());
        load.Invoke(engine, [config]);
        var before = new EngineBridge(engine, file);
        var id = before.CreateRestorePoint("before restart")["id"]!.GetValue<string>();
        check("restore points file: written on create", File.Exists(file), file);

        // Restart: a new engine object graph, a new bridge that only has the file; then changes made after the restart.
        load.Invoke(engine, [config]);
        var after = new EngineBridge(engine, file);
        object Curve(string name) => engine.FanCurves.Cast<object>().First(c => ((IFanCurveId)c).Name == name);
        engine.AddFanCurve(FanCurveType.Flat, "Added later");
        engine.RemoveFanCurve((IFanCurveId)Curve("GPU"));
        engine.RemoveCustomSensor(engine.CustomSensors.Cast<ISensorId>().First(s => s.Identifier == "Time/CPU avg"));
        var radiator = (IConfigurable<IAutoFanCurveConfig>)Curve("Radiator");
        radiator.UpdateConfig(new SerializableAutoFanCurve(radiator.Config) { MinFanSpeed = 0 });

        var listed = after.RestorePoints();
        check("restore points file: listed after restart", listed.Count == 1 && listed[0]?["id"]?.GetValue<string>() == id && listed[0]?["label"]?.GetValue<string>() == "before restart", listed.ToJsonString());
        var result = after.Restore(id);
        string[] curves = [.. engine.FanCurves.Cast<IFanCurveId>().Select(c => c.Name).Order()];
        string[] sensors = [.. engine.CustomSensors.Cast<ISensorId>().Select(s => s.Identifier).Order()];
        check("restore after restart: curves and sensors as before",
            curves.SequenceEqual(["Case mix", "CPU", "GPU", "Radiator"]) && sensors.SequenceEqual(["Mix/Hottest", "Time/CPU avg", "Time/GPU avg"]), string.Join(", ", curves.Concat(sensors)));
        check("restore after restart: deleted curve and sensor recreated with their settings",
            Curve("GPU") is IConfigured<ILinearFanCurveConfig> gpu && gpu.Config.MinimumFanSpeed == 25 && gpu.Config.SelectedTempSource?.Identifier == "Mix/Hottest"
            && engine.CustomSensors.Cast<object>().OfType<IConfigured<ITimeAverageSensorConfig>>().Any(s => s.Config.SelectedTime == 10 && s.Config.SelectedTempSource?.Identifier == "/cpu/temp")
            && result["recreated"]?.AsArray().Count == 2, result.ToJsonString());
        check("restore after restart: changed curve reverted, added curve removed, no warnings",
            ((IConfigured<IAutoFanCurveConfig>)Curve("Radiator")).Config.MinFanSpeed == 30
            && ((IConfigured<IGraphFanCurveConfig>)Curve("CPU")).Config.Points.Count == 2
            && result["removedFanCurves"]!.AsArray().Select(n => n!.GetValue<string>()).SequenceEqual(["Added later"]) && result["warnings"] is null, result.ToJsonString());

        // Cap: the user's own restore points outlive a series of automatic ones; ids stay unique across restarts.
        for (var i = 0; i < RestorePointStore.MaxCount + 5; i++) after.CreateRestorePoint($"auto {i}", automatic: true);
        var manual = after.CreateRestorePoint("manual")["id"]!.GetValue<string>();
        var reloaded = new EngineBridge(engine, file).RestorePoints();
        var ids = reloaded.Select(n => n!["id"]!.GetValue<string>()).ToList();
        check("restore points file: capped, automatic ones evicted first",
            reloaded.Count == RestorePointStore.MaxCount && ids.Contains(id) && ids.Contains(manual) && ids.Distinct().Count() == ids.Count
            && reloaded.Count(n => n!["automatic"]!.GetValue<bool>()) == RestorePointStore.MaxCount - 2, string.Join(", ", ids));

        var deleted = new EngineBridge(engine, file).DeleteRestorePoint(id);
        var remaining = new EngineBridge(engine, file).RestorePoints().Select(n => n!["id"]!.GetValue<string>()).ToList();
        check("delete_restore_point: removed from the file", deleted["deleted"]?.GetValue<bool>() == true && !remaining.Contains(id) && remaining.Count == RestorePointStore.MaxCount - 1, string.Join(", ", remaining));

        File.WriteAllText(file, "{ not json");
        var broken = new EngineBridge(engine, file);
        check("restore points file: a broken file is set aside, not fatal", broken.RestorePoints().Count == 0 && File.Exists(file + ".broken"), "");
    }

    /// <summary>A file changed behind the plugin's back: an entry with an unknown config type, a restore point from
    /// another FanControl version, an oversized file.</summary>
    private static void Tampered(Action<string, bool, string> check, MethodInfo load, string file)
    {
        var engine = new FanControlEngine(Stub.Of<IComputerAccessLayer>(), Stub.Of<IApplicationState>(), Stub.Of<IApplicationClock>(), Stub.Of<ILogger>());
        load.Invoke(engine, [new SerializableFanControlConfig
        {
            CustomSensors = [new SerializableTimeAverageSensor { Identifier = "Time/CPU avg", NickName = "CPU avg", SelectedTime = 10, SelectedTempSource = Id("/cpu/temp") }],
            FanCurves =
            [
                new SerializableMixFanCurve { Name = "Case mix", SelectedFanCurves = [new SerializableFanCurve { Name = "CPU" }, new SerializableFanCurve { Name = "GPU" }] },
                new SerializableGraphFanCurve { Name = "CPU", SelectedTempSource = Id("Time/CPU avg") },
                new SerializableLinearFanCurve { Name = "GPU", SelectedTempSource = Id("Time/CPU avg"), MinimumFanSpeed = 25, MaximumFanSpeed = 100, MinimumTemperature = 40, MaximumTemperature = 80 },
            ],
        }]);
        var id = new EngineBridge(engine, file).CreateRestorePoint("tampered")["id"]!.GetValue<string>();
        void Edit(Action<JObject> change) { var root = JObject.Parse(File.ReadAllText(file)); change(root); File.WriteAllText(file, root.ToString()); }
        object Curve(string name) => engine.FanCurves.Cast<object>().First(c => ((IFanCurveId)c).Name == name);

        // 1. The GPU curve's entry cannot be read: it is skipped with a warning, never deleted as "created later".
        Edit(r => r["restorePoints"]![0]!["fanCurves"]!.First(e => (string?)e["key"] == "GPU")["type"] = "FanControl.Serializable.SerializableNoSuchCurve");
        var gpu = (IConfigurable<ILinearFanCurveConfig>)Curve("GPU");
        gpu.UpdateConfig(new SerializableLinearFanCurve(gpu.Config) { MinimumFanSpeed = 60 });
        var bridge = new EngineBridge(engine, file);
        check("restore points file: unreadable entry listed", bridge.RestorePoints()[0]?["unreadableEntries"]?.GetValue<int>() == 1, bridge.RestorePoints().ToJsonString());
        var result = bridge.Restore(id);
        check("restore: unreadable entry skipped with a warning, its live curve kept",
            engine.FanCurves.Cast<IFanCurveId>().Any(c => c.Name == "GPU") && result["removedFanCurves"]!.AsArray().Count == 0
            && result["warnings"]?.AsArray().Any(w => w!.GetValue<string>().Contains("'GPU'")) == true
            && ((IConfigured<IMixFanCurveConfig>)Curve("Case mix")).Config.SelectedFanCurves.Select(c => c.Name).SequenceEqual(["CPU", "GPU"]), result.ToJsonString());
        bridge.CreateRestorePoint("next");
        check("restore points file: unreadable entry written back unchanged",
            JObject.Parse(File.ReadAllText(file))["restorePoints"]![0]!["fanCurves"]!.Any(e => (string?)e["type"] == "FanControl.Serializable.SerializableNoSuchCurve" && e["config"] is JObject), "");

        // 2. Saved by another FanControl version: refused unless forced.
        Edit(r => r["restorePoints"]![1]!["fanControl"] = "1.0.0.0");
        bridge = new EngineBridge(engine, file);
        var other = bridge.RestorePoints()[1]!;
        var refused = "";
        try { bridge.Restore(other["id"]!.GetValue<string>()); } catch (FanControl.MCP.Mcp.ToolException e) { refused = e.Message; }
        check("restore: restore point from another FanControl version refused without force",
            other["savedByFanControl"]?.GetValue<string>() == "1.0.0.0" && refused.Contains("force=true"), refused);
        var forced = bridge.Restore(other["id"]!.GetValue<string>(), force: true);
        check("restore: restore point from another FanControl version restored with force", forced["restored"]?.GetValue<bool>() == true, forced.ToJsonString());

        // 3. Oversized file: not parsed, set aside.
        File.WriteAllText(file, "{\"restorePoints\":[],\"pad\":\"" + new string('x', RestorePointStore.MaxBytes) + "\"}");
        var big = new EngineBridge(engine, file);
        check("restore points file: an oversized file is set aside, not read", big.RestorePoints().Count == 0 && File.Exists(file + ".broken"), "");
    }

    private static SerializableSensorId Id(string id) => new() { Identifier = id };
}
