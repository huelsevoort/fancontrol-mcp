using System.Reflection;
using System.Text.Json.Nodes;
using FanControl.Domain;
using FanControl.Domain.Engine;
using FanControl.Domain.Interfaces;
using FanControl.MCP;
using FanControl.MCP.Engine;
using FanControl.Serializable;
using FanControl.Serializable.Interfaces;

/// <summary>
/// Runs FanControl's real engine (from FanControl.Library) offline: no hardware, the computer access layer,
/// application state, clock and logger are inert stubs. Fan curves and custom sensors are fully functional,
/// so restore points can be tested against the objects FanControl actually builds.
/// </summary>
static class EngineTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var engine = new FanControlEngine(Stub.Of<IComputerAccessLayer>(), Stub.Of<IApplicationState>(), Stub.Of<IApplicationClock>(), Stub.Of<ILogger>());
        // What FanControl does when a config is loaded or changes are discarded: rebuild every curve and sensor.
        var load = typeof(FanControlEngine).GetMethod("Restore", BindingFlags.NonPublic | BindingFlags.Instance)
                   ?? throw new InvalidOperationException("FanControlEngine.Restore not found");
        var config = new SerializableFanControlConfig
        {
            CustomSensors =
            [
                new SerializableTimeAverageSensor { Identifier = "Time/CPU avg", NickName = "CPU avg", SelectedTime = 10, SelectedTempSource = new SerializableSensorId { Identifier = "/cpu/temp" } },
                new SerializableTimeAverageSensor { Identifier = "Time/GPU avg", NickName = "GPU avg", SelectedTime = 5, SelectedTempSource = new SerializableSensorId { Identifier = "/gpu/temp" } },
                new SerializableMixSensor { Identifier = "Mix/Hottest", NickName = "Hottest", SelectedMixFunction = SensorMixFunction.Max, SelectedSensors = [new SerializableSensorId { Identifier = "Time/CPU avg" }, new SerializableSensorId { Identifier = "Time/GPU avg" }] },
            ],
            FanCurves =
            [
                // The mix curve comes first on purpose: it references curves that are listed (and recreated) after it.
                new SerializableMixFanCurve { Name = "Case mix", SelectedFanCurves = [new SerializableFanCurve { Name = "CPU" }, new SerializableFanCurve { Name = "GPU" }] },
                new SerializableGraphFanCurve { Name = "CPU", SelectedTempSource = new SerializableSensorId { Identifier = "Time/CPU avg" } },
                new SerializableLinearFanCurve { Name = "GPU", SelectedTempSource = new SerializableSensorId { Identifier = "Mix/Hottest" }, MinimumTemperature = 40, MaximumTemperature = 80, MinimumFanSpeed = 25, MaximumFanSpeed = 100 },
                new SerializableAutoFanCurve { Name = "Radiator", SelectedTempSource = new SerializableSensorId { Identifier = "Time/CPU avg" }, MinFanSpeed = 30, MaxFanSpeed = 100, IdleTemperature = 35, LoadTemperature = 70, Step = 2, Deadband = 5 },
            ],
        };
        load.Invoke(engine, [config]);
        var bridge = new EngineBridge(engine);

        string[] Curves() => engine.FanCurves.Cast<object>().Select(c => ((IFanCurveId)c).Name).Order().ToArray();
        string[] Sensors() => engine.CustomSensors.Cast<object>().Select(s => ((ISensorId)s).Identifier).Order().ToArray();
        object Curve(string name) => engine.FanCurves.Cast<object>().First(c => ((IFanCurveId)c).Name == name);

        var auto = bridge.FanCurves().OfType<JsonObject>().First(c => c["name"]?.GetValue<string>() == "Radiator");
        check("engine: Auto curve config keys", auto["config"]?["minFanSpeed"]?.GetValue<double>() == 30 && auto["config"]?["loadTemperature"]?.GetValue<double>() == 70, auto["config"]?.ToJsonString() ?? "");

        OutputShapingTests(check, bridge);

        bridge.CreateRestorePoint("before");
        var oldCpu = Curve("CPU");
        load.Invoke(engine, [config]);
        check("engine: config load rebuilds curve objects", !ReferenceEquals(oldCpu, Curve("CPU")), "");

        // After the reload: add a curve and a sensor, delete a curve and a sensor, change a curve.
        engine.AddFanCurve(FanCurveType.Flat, "Added later");
        engine.AddCustomSensor(CustomSensorType.Offset, "Added later");
        engine.RemoveFanCurve((IFanCurveId)Curve("GPU"));
        engine.RemoveCustomSensor(engine.CustomSensors.Cast<ISensorId>().First(s => s.Identifier == "Time/CPU avg"));
        var radiator = (IConfigurable<IAutoFanCurveConfig>)Curve("Radiator");
        radiator.UpdateConfig(new SerializableAutoFanCurve(radiator.Config) { MinFanSpeed = 0 });

        var result = bridge.Restore(null);
        check("restore after reload: snapshot curves kept", Curves().SequenceEqual(["Case mix", "CPU", "GPU", "Radiator"]), string.Join(", ", Curves()));
        check("restore after reload: snapshot sensors kept", Sensors().SequenceEqual(["Mix/Hottest", "Time/CPU avg", "Time/GPU avg"]), string.Join(", ", Sensors()));
        check("restore after reload: deleted curve recreated", Curve("GPU") is IConfigured<ILinearFanCurveConfig> gpu && gpu.Config.MinimumFanSpeed == 25 && gpu.Config.SelectedTempSource?.Identifier == "Mix/Hottest", result.ToJsonString());
        check("restore after reload: deleted sensor recreated", engine.CustomSensors.Cast<object>().OfType<IConfigured<ITimeAverageSensorConfig>>().Any(s => s.Config.SelectedTime == 10 && s.Config.SelectedTempSource?.Identifier == "/cpu/temp"), "");
        check("restore after reload: changed curve reverted", ((IConfigured<IAutoFanCurveConfig>)Curve("Radiator")).Config.MinFanSpeed == 30, "");
        var mix = ((IConfigured<IMixFanCurveConfig>)Curve("Case mix")).Config.SelectedFanCurves.Select(c => c.Name).ToArray();
        check("restore after reload: mix curve keeps its recreated inputs", mix.SequenceEqual(["CPU", "GPU"]), string.Join(", ", mix));
        check("restore after reload: reports what was added and recreated",
            result["removedFanCurves"]!.AsArray().Select(n => n!.GetValue<string>()).SequenceEqual(["Added later"])
            && result["removedCustomSensors"]!.AsArray().Select(n => n!.GetValue<string>()).SequenceEqual(["Offset/Added later"])
            && result["recreated"]?.AsArray().Count == 2 && result["warnings"] is null, result.ToJsonString());

        OrderAndFailureTests(check, load);
        KindTests(check);
        HiddenTests(check, load);
        RestorePointPersistenceTests.Run(check, load);
        MixTriggerTests(check, load);
        LockOrderTests(check);
    }

    /// <summary>create_fan_curve / update_fan_curve for mix and trigger curves on the real engine, the delete guard and restore points.</summary>
    private static void MixTriggerTests(Action<string, bool, string> check, MethodInfo load)
    {
        var engine = new FanControlEngine(Stub.Of<IComputerAccessLayer>(), Stub.Of<IApplicationState>(), Stub.Of<IApplicationClock>(), Stub.Of<ILogger>());
        load.Invoke(engine, [new SerializableFanControlConfig
        {
            CustomSensors = [new SerializableTimeAverageSensor { Identifier = "Time/CPU avg", NickName = "CPU avg", SelectedTime = 10, SelectedTempSource = new SerializableSensorId { Identifier = "/cpu/temp" } }],
            FanCurves =
            [
                new SerializableGraphFanCurve { Name = "CPU", SelectedTempSource = new SerializableSensorId { Identifier = "Time/CPU avg" } },
                new SerializableFlatFanCurve { Name = "RAM", Percent = 30 },
                new SerializableFlatFanCurve { Name = "SSD", Percent = 35 },
            ],
        }]);
        var bridge = new EngineBridge(engine);
        object? Curve(string n) => engine.FanCurves.Cast<object>().FirstOrDefault(c => ((IFanCurveId)c).Name == n);
        string Error(Action a) { try { a(); return ""; } catch (FanControl.MCP.Mcp.ToolException e) { return e.Message; } }
        string[] Inputs(string n) => ((IConfigured<IMixFanCurveConfig>)Curve(n)!).Config.SelectedFanCurves.Select(c => c.Name).ToArray();
        bridge.CreateRestorePoint("before mix");

        var mix = bridge.CreateFanCurve("Case", "mix", new FanCurveChange { Curves = ["cpu", "RAM", "SSD"], Function = "max" });
        check("mix curve: created with inputs and function", Curve("Case") is IConfigured<IMixFanCurveConfig> m && m.Config.SelectedMixFunction == MixFunction.Max
            && Inputs("Case").SequenceEqual(["CPU", "RAM", "SSD"]) && mix["config"]?["selectedFanCurves"]?.AsArray().Count == 3, mix.ToJsonString());
        bridge.UpdateFanCurve("Case", new FanCurveChange { Function = "Average", Curves = ["CPU", "RAM"] });
        check("mix curve: function and inputs updated", ((IConfigured<IMixFanCurveConfig>)Curve("Case")!).Config.SelectedMixFunction == MixFunction.Average && Inputs("Case").SequenceEqual(["CPU", "RAM"]), string.Join(", ", Inputs("Case")));

        var missing = Error(() => bridge.CreateFanCurve("Bad", "mix", new FanCurveChange { Curves = ["CPU", "No such"] }));
        var noInputs = Error(() => bridge.CreateFanCurve("Bad", "mix", new FanCurveChange { Function = "Max" }));
        var badFn = Error(() => bridge.CreateFanCurve("Bad", "mix", new FanCurveChange { Curves = ["CPU", "RAM"], Function = "Median" }));
        var wrongField = Error(() => bridge.CreateFanCurve("Bad", "mix", new FanCurveChange { Curves = ["CPU", "RAM"], Points = [new(30, 20), new(60, 60)] }));
        check("mix curve: unknown input, no inputs, bad function and graph fields refused, nothing created",
            missing.Contains("not found") && noInputs.Contains("needs 'curves'") && badFn.Contains("Subtract") && wrongField.Contains("points") && Curve("Bad") is null,
            string.Join(" | ", missing, noInputs, badFn, wrongField));

        var self = Error(() => bridge.UpdateFanCurve("Case", new FanCurveChange { Curves = ["CPU", "case"] }));
        bridge.CreateFanCurve("Outer", "mix", new FanCurveChange { Curves = ["Case", "SSD"] });
        var cycle = Error(() => bridge.UpdateFanCurve("Case", new FanCurveChange { Curves = ["CPU", "Outer"] }));
        check("mix curve: itself and cycles refused", self.Contains("itself") && cycle.Contains("Case -> Outer -> Case") && Inputs("Case").SequenceEqual(["CPU", "RAM"]), self + " | " + cycle);

        var inUse = Error(() => bridge.DeleteFanCurve("RAM"));
        var mixInUse = Error(() => bridge.DeleteFanCurve("Case"));
        check("delete_fan_curve: refused while a mix curve uses it", inUse.Contains("Case") && mixInUse.Contains("Outer") && Curve("RAM") is not null, inUse + " | " + mixInUse);

        var trig = bridge.CreateFanCurve("Burst", "trigger", new FanCurveChange
        {
            TemperatureSource = "CPU avg", IdleTemperature = 45, LoadTemperature = 70, IdleSpeed = 25, LoadSpeed = 80, ResponseTimeUp = 4, ResponseTimeDown = 12,
        });
        var tc = ((IConfigured<ITriggerFanCurveConfig>)Curve("Burst")!).Config;
        check("trigger curve: created with source, temperatures, speeds and response times",
            tc.SelectedTempSource?.Identifier == "Time/CPU avg" && tc.IdleTemperature == 45 && tc.LoadTemperature == 70 && tc.IdleFanSpeed == 25 && tc.LoadFanSpeed == 80
            && tc.ResponseTimeConfig.ResponseTimeUp == 4 && tc.ResponseTimeConfig.ResponseTimeDown == 12 && trig["config"]?["loadFanSpeed"]?.GetValue<long>() == 80, trig.ToJsonString());
        bridge.UpdateFanCurve("Burst", new FanCurveChange { LoadSpeed = 100, ResponseTimeDown = 20 });
        tc = ((IConfigured<ITriggerFanCurveConfig>)Curve("Burst")!).Config;
        check("trigger curve: update keeps the rest", tc.LoadFanSpeed == 100 && tc.IdleFanSpeed == 25 && tc.ResponseTimeConfig.ResponseTimeUp == 4 && tc.ResponseTimeConfig.ResponseTimeDown == 20, "");
        var order = Error(() => bridge.UpdateFanCurve("Burst", new FanCurveChange { IdleTemperature = 75 }));
        var speeds = Error(() => bridge.UpdateFanCurve("Burst", new FanCurveChange { IdleSpeed = 100, LoadSpeed = 50 }));
        var hyst = Error(() => bridge.UpdateFanCurve("Burst", new FanCurveChange { HysteresisUp = 2 }));
        var badCreate = Error(() => bridge.CreateFanCurve("Bad trigger", "trigger", new FanCurveChange { IdleTemperature = 80, LoadTemperature = 60 }));
        check("trigger curve: idle >= load, decreasing speeds and hysteresis refused, nothing left behind",
            order.Contains("below load_temperature") && speeds.Contains("idle_speed") && hyst.Contains("hysteresis") && badCreate.Contains("below load_temperature")
            && Curve("Bad trigger") is null && ((IConfigured<ITriggerFanCurveConfig>)Curve("Burst")!).Config.IdleTemperature == 45,
            string.Join(" | ", order, speeds, hyst, badCreate));
        var ambiguous = Error(() => EngineBridge.ResolveCurveName(["CPU", "cpu", "RAM"], "Cpu"));
        check("mix curve: names differing only in case resolved exactly or refused clearly",
            EngineBridge.ResolveCurveName(["CPU", "cpu"], "cpu") == "cpu" && EngineBridge.ResolveCurveName(["CPU", "RAM"], "ram") == "RAM" && ambiguous.Contains("differ only in case"), ambiguous);
        var trigOnGraph = Error(() => bridge.UpdateFanCurve("CPU", new FanCurveChange { LoadSpeed = 50 }));
        check("graph curve: trigger/mix fields refused", trigOnGraph.Contains("idle/load"), trigOnGraph);

        // Restore points: the new curves are removed by an earlier restore point and recreated by a later one.
        bridge.CreateRestorePoint("with mix and trigger");
        engine.RemoveFanCurve((IFanCurveId)Curve("Outer")!);
        engine.RemoveFanCurve((IFanCurveId)Curve("Case")!);
        engine.RemoveFanCurve((IFanCurveId)Curve("Burst")!);
        var result = bridge.Restore(null);
        tc = (Curve("Burst") as IConfigured<ITriggerFanCurveConfig>)?.Config!;
        check("restore: deleted mix and trigger curves recreated with their settings",
            Curve("Case") is IConfigured<IMixFanCurveConfig> && Inputs("Case").SequenceEqual(["CPU", "RAM"]) && Inputs("Outer").SequenceEqual(["Case", "SSD"])
            && tc is { LoadFanSpeed: 100, IdleTemperature: 45 } && tc.ResponseTimeConfig.ResponseTimeDown == 20 && result["warnings"] is null, result.ToJsonString());
        var first = bridge.RestorePoints().OfType<JsonObject>().First()["id"]!.GetValue<string>();
        result = bridge.Restore(first);
        check("restore: mix and trigger curves created after the snapshot removed",
            Curve("Case") is null && Curve("Outer") is null && Curve("Burst") is null && result["warnings"] is null, result.ToJsonString());
    }

    /// <summary>set_hidden on the real engine: curves (incl. Auto) and custom sensors, undone by a restore point.</summary>
    private static void HiddenTests(Action<string, bool, string> check, MethodInfo load)
    {
        var engine = new FanControlEngine(Stub.Of<IComputerAccessLayer>(), Stub.Of<IApplicationState>(), Stub.Of<IApplicationClock>(), Stub.Of<ILogger>());
        load.Invoke(engine, [new SerializableFanControlConfig
        {
            CustomSensors = [new SerializableTimeAverageSensor { Identifier = "Time/CPU avg", NickName = "CPU avg", SelectedTime = 10, SelectedTempSource = new SerializableSensorId { Identifier = "/cpu/temp" } }],
            FanCurves =
            [
                new SerializableGraphFanCurve { Name = "CPU", SelectedTempSource = new SerializableSensorId { Identifier = "Time/CPU avg" } },
                new SerializableAutoFanCurve { Name = "Radiator", SelectedTempSource = new SerializableSensorId { Identifier = "Time/CPU avg" }, MinFanSpeed = 30, MaxFanSpeed = 100, IdleTemperature = 35, LoadTemperature = 70, Step = 2, Deadband = 5 },
                new SerializableFlatFanCurve { Name = "Flat", Percent = 40 },
            ],
        }]);
        var bridge = new EngineBridge(engine);
        bool Hidden(object o) => GetConfig(o) is IHidden { IsHidden: true };
        object Curve(string n) => engine.FanCurves.Cast<object>().First(c => ((IFanCurveId)c).Name == n);
        object Sensor() => engine.CustomSensors.Cast<object>().First();

        bridge.CreateRestorePoint("visible");
        bridge.SetHidden("CPU", true, null);
        bridge.SetHidden("Radiator", true, "curve");
        bridge.SetHidden("Time/CPU avg", true, null);
        var auto = ((IConfigured<IAutoFanCurveConfig>)Curve("Radiator")).Config;
        check("set_hidden: graph curve, Auto curve and custom sensor hidden", Hidden(Curve("CPU")) && Hidden(Curve("Radiator")) && Hidden(Sensor()), "");
        check("set_hidden: other settings kept", auto.MinFanSpeed == 30 && auto.LoadTemperature == 70
            && ((IConfigured<ITimeAverageSensorConfig>)Sensor()).Config.SelectedTime == 10, "");
        check("set_hidden: hidden items listed only with include_hidden",
            bridge.Temperatures(false).OfType<JsonObject>().All(t => t["id"]?.GetValue<string>() != "Time/CPU avg")
            && bridge.Temperatures(true).OfType<JsonObject>().Any(t => t["id"]?.GetValue<string>() == "Time/CPU avg" && t["hidden"]?.GetValue<bool>() == true), "");

        var refused = "";
        try { bridge.SetHidden("Flat", true, null); } catch (FanControl.MCP.Mcp.ToolException e) { refused = e.Message; }
        check("set_hidden: unsupported curve type refused, not changed", refused.Contains("cannot be changed") && !Hidden(Curve("Flat")), refused);

        bridge.Restore(null);
        check("set_hidden: restore point shows them again", !Hidden(Curve("CPU")) && !Hidden(Curve("Radiator")) && !Hidden(Sensor()), "");
    }

    private static object? GetConfig(object o) => o.GetType().GetProperty("Config")?.GetValue(o);

    /// <summary>
    /// A mix sensor listed before the sensor it reads (the UI allows reordering), and a sensor whose source is
    /// gone: FanControl's MixSensor throws from UpdateConfig when one of its sources does not exist.
    /// One such item must not abort the restore halfway.
    /// </summary>
    private static void OrderAndFailureTests(Action<string, bool, string> check, MethodInfo load)
    {
        foreach (var broken in new[] { false, true })
        {
            var engine = new FanControlEngine(Stub.Of<IComputerAccessLayer>(), Stub.Of<IApplicationState>(), Stub.Of<IApplicationClock>(), Stub.Of<ILogger>());
            List<ISensorConfig> sensors =
            [
                new SerializableMixSensor { Identifier = "Mix/Case", NickName = "Case", SelectedMixFunction = SensorMixFunction.Max, SelectedSensors = [new SerializableSensorId { Identifier = "Time/A" }, new SerializableSensorId { Identifier = "Time/B" }] },
                new SerializableTimeAverageSensor { Identifier = "Time/A", NickName = "A", SelectedTime = 7, SelectedTempSource = new SerializableSensorId { Identifier = "/cpu/temp" } },
                new SerializableTimeAverageSensor { Identifier = "Time/B", NickName = "B", SelectedTime = 9, SelectedTempSource = new SerializableSensorId { Identifier = "/gpu/temp" } },
            ];
            // A mix sensor with a source that no longer exists: FanControl's MixSensor then throws whenever one
            // of its other sources changes.
            if (broken) sensors.Add(new SerializableMixSensor { Identifier = "Mix/Broken", NickName = "Broken", SelectedMixFunction = SensorMixFunction.Max, SelectedSensors = [new SerializableSensorId { Identifier = "Time/A" }, new SerializableSensorId { Identifier = "/no/such/sensor" }] });
            load.Invoke(engine, [new SerializableFanControlConfig
            {
                CustomSensors = sensors,
                FanCurves = [new SerializableGraphFanCurve { Name = "Case", SelectedTempSource = new SerializableSensorId { Identifier = "Mix/Case" } }],
            }]);
            var bridge = new EngineBridge(engine);
            bridge.CreateRestorePoint("order");
            engine.RemoveCustomSensor(engine.CustomSensors.Cast<ISensorId>().First(s => s.Identifier == "Time/A"));
            engine.RemoveFanCurve(engine.FanCurves.Cast<IFanCurveId>().First());

            JsonObject? result = null;
            var error = "";
            try { result = bridge.Restore(null); }
            catch (Exception e) { error = (e.InnerException ?? e).GetType().Name + ": " + (e.InnerException ?? e).Message; }
            string[] ids = [.. engine.CustomSensors.Cast<ISensorId>().Select(s => s.Identifier).Order()];
            var sourceRestored = engine.CustomSensors.Cast<object>().OfType<IConfigured<ITimeAverageSensorConfig>>().Any(s => s.Config.SelectedTime == 7);
            var curveRestored = engine.FanCurves.Cast<IFanCurveId>().Any(c => c.Name == "Case");
            if (!broken)
            {
                check("restore: mix sensor listed before its recreated source", result is not null && result["warnings"] is null && sourceRestored && curveRestored
                    && ids.SequenceEqual(["Mix/Case", "Time/A", "Time/B"]), error + result?.ToJsonString());
            }
            else
            {
                check("restore: an item FanControl refuses does not abort the rest", result is not null && sourceRestored && curveRestored
                    && ids.SequenceEqual(["Mix/Broken", "Mix/Case", "Time/A", "Time/B"]), error + string.Join(", ", ids));
                check("restore: refused item reported as warning", result?["warnings"]?.AsArray().Count > 0, result?.ToJsonString() ?? error);
            }
        }
    }

    /// <summary>Every curve and custom sensor kind FanControl can create maps back to its kind (used to recreate deleted ones).</summary>
    private static void KindTests(Action<string, bool, string> check)
    {
        var engine = new FanControlEngine(Stub.Of<IComputerAccessLayer>(), Stub.Of<IApplicationState>(), Stub.Of<IApplicationClock>(), Stub.Of<ILogger>());
        var bad = new List<string>();
        foreach (var kind in Enum.GetValues<FanCurveType>())
        {
            var curve = engine.AddFanCurve(kind, "kind " + kind);
            if (!EngineBridge.TryGetCurveKind(curve, out var parsed) || parsed != kind) bad.Add($"{kind} -> {curve.GetType().Name}");
        }
        foreach (var kind in Enum.GetValues<CustomSensorType>())
        {
            var sensor = engine.AddCustomSensor(kind, "kind " + kind);
            if (!EngineBridge.TryGetSensorKind(sensor, out var parsed) || parsed != kind) bad.Add($"{kind} -> {sensor.GetType().Name}");
        }
        check("restore: every curve and sensor kind can be recreated", bad.Count == 0, string.Join("; ", bad));

        // Short form keeps each curve kind's dependencies, also when unset (null), and nothing else from the config.
        var shortByType = OutputShaping.ShortCurves(new EngineBridge(engine).FanCurves()).OfType<JsonObject>()
            .Where(c => c["name"]?.GetValue<string>().StartsWith("kind ") == true).ToDictionary(c => c["type"]!.GetValue<string>());
        bool Deps(string type, params string[] keys) => shortByType.TryGetValue(type, out var c)
            && c.Select(p => p.Key).Except(["name", "type", "currentOutput"]).Order().SequenceEqual(keys.Order());
        check("shape: short curve dependencies per kind", Deps("GraphFanCurve", "source") && Deps("LinearFanCurve", "source") && Deps("TriggerFanCurve", "source")
            && Deps("AutoFanCurve", "source") && Deps("MixFanCurve", "curves", "mixFunction") && Deps("SyncFanCurve", "control") && Deps("FlatFanCurve"),
            string.Join(" ", shortByType.Values.Select(c => c.ToJsonString())));

        // The analyzer reads these keys from list_fan_curves.
        var trigger = new EngineBridge(engine).FanCurves().OfType<JsonObject>().First(c => c["type"]?.GetValue<string>() == "TriggerFanCurve")["config"] as JsonObject;
        check("engine: Trigger curve config keys", trigger?["idleFanSpeed"] is not null && trigger["loadFanSpeed"] is not null && trigger["loadTemperature"] is not null, trigger?.ToJsonString() ?? "");
    }

    /// <summary>filter / detail "short" of the read tools, on the JSON the real engine produces.</summary>
    private static void OutputShapingTests(Action<string, bool, string> check, EngineBridge bridge)
    {
        static string[] Names(JsonArray a) => [.. a.Select(x => x?["name"]?.GetValue<string>() ?? "")];

        var curves = bridge.FanCurves();
        var total = curves.Count;
        check("shape: no filter keeps all curves", OutputShaping.Filter(bridge.FanCurves(), null).Count == total && OutputShaping.Filter(bridge.FanCurves(), "  ").Count == total, "");
        check("shape: curve filter is a case-insensitive substring", Names(OutputShaping.Filter(bridge.FanCurves(), "cpu")).SequenceEqual(["CPU"]), "");
        check("shape: curve filter without match -> empty", OutputShaping.Filter(bridge.FanCurves(), "nope").Count == 0, "");

        var shortCurves = OutputShaping.ShortCurves(bridge.FanCurves()).OfType<JsonObject>().ToList();
        var cpu = shortCurves.First(c => c["name"]?.GetValue<string>() == "CPU");
        var mix = shortCurves.First(c => c["name"]?.GetValue<string>() == "Case mix");
        check("shape: short curve has source, no config", cpu["source"]?.GetValue<string>() == "Time/CPU avg" && cpu["config"] is null && cpu["type"] is not null, cpu.ToJsonString());
        check("shape: short mix curve lists its curves", mix["curves"]?.AsArray().Select(x => x?.ToString()).Order().SequenceEqual(["CPU", "GPU"]) == true, mix.ToJsonString());
        check("shape: short mix curve has its function", mix["mixFunction"]?.GetValue<string>() == "Max", mix.ToJsonString());
        check("shape: short form is smaller", OutputShaping.ShortCurves(bridge.FanCurves()).ToJsonString().Length * 2 < bridge.FanCurves().ToJsonString().Length, "");

        check("shape: sensor filter by name", OutputShaping.Filter(bridge.Temperatures(true), "AVG").Count == 2, "");
        check("shape: sensor filter by exact id", OutputShaping.Filter(bridge.Temperatures(true), "mix/hottest").Count == 1, "");
        var shortTemps = OutputShaping.ShortSensors(OutputShaping.Filter(bridge.Temperatures(true), "Hottest"), true, out _);
        var hottest = shortTemps[0] as JsonObject;
        check("shape: short sensor keeps id/name/value/type, drops config", hottest?["id"]?.GetValue<string>() == "Mix/Hottest" && hottest["type"]?.GetValue<string>() == "Mix"
            && hottest.ContainsKey("value") && hottest["config"] is null, hottest?.ToJsonString() ?? "");

        // DIMM thermal sensors (LibreHardwareMonitor SPD hub) as FanControl lists them: one reading, constant limits.
        static JsonObject Hw(string id, string name, double v) => new() { ["id"] = id, ["name"] = name, ["originalName"] = name, ["type"] = "Temperature", ["value"] = v, ["unit"] = "°C" };
        var dimm = new JsonArray(Hw("/memory/dimm/0/temperature/0", "Temperature", 41.5), Hw("/memory/dimm/0/temperature/1", "Thermal Sensor Low Limit", 0),
            Hw("/memory/dimm/0/temperature/2", "Thermal Sensor High Limit", 55), Hw("/memory/dimm/0/temperature/3", "Thermal Sensor Critical High Limit", 85),
            new JsonObject { ["id"] = "Offset/x", ["name"] = "Upper Limit", ["originalName"] = "Upper Limit", ["customSensorType"] = "Offset", ["value"] = 50 });
        var kept = OutputShaping.ShortSensors(dimm, omitLimits: true, out var omitted);
        check("shape: short form omits DIMM limit pseudo-sensors only", omitted == 3 && Names(kept).SequenceEqual(["Temperature", "Upper Limit"]), kept.ToJsonString());
        check("shape: limits kept when not omitted", OutputShaping.ShortSensors(dimm, omitLimits: false, out _).Count == 5, "");

        var controls = new JsonArray(
            new JsonObject { ["id"] = "/c/0", ["name"] = "CPU fan", ["originalName"] = "Fan #1", ["currentPercent"] = 40, ["enabled"] = true, ["manualControl"] = false, ["manualPercent"] = 50, ["fanCurve"] = "CPU", ["stepUp"] = 8 },
            new JsonObject { ["id"] = "/c/1", ["name"] = "Pump", ["originalName"] = "Fan #2", ["currentPercent"] = 70, ["enabled"] = true, ["manualControl"] = true, ["manualPercent"] = 70, ["fanCurve"] = "CPU", ["hidden"] = true });
        var sc = OutputShaping.ShortControls(OutputShaping.Filter(controls, "fan #"));
        check("shape: control filter matches original name, which short form keeps", sc.Count == 2 && sc[0]?["originalName"]?.GetValue<string>() == "Fan #1", sc.ToJsonString());
        check("shape: short control: mode, curve, manual % only when manual", sc[0]?["mode"]?.GetValue<string>() == "automatic" && sc[0]?["manualPercent"] is null && sc[0]?["stepUp"] is null
            && sc[0]?["fanCurve"]?.GetValue<string>() == "CPU" && sc[1]?["mode"]?.GetValue<string>() == "manual" && sc[1]?["manualPercent"]?.GetValue<int>() == 70 && sc[1]?["hidden"]?.GetValue<bool>() == true, sc.ToJsonString());

        var bad = false;
        try { OutputShaping.IsShort("tiny"); } catch (FanControl.MCP.Mcp.ToolException) { bad = true; }
        check("shape: detail accepts full/short only", bad && !OutputShaping.IsShort(null) && !OutputShaping.IsShort("FULL") && OutputShaping.IsShort("short"), "");
    }

    /// <summary>
    /// Reading backend sensors while FanControl starts or refreshes. FanControl then holds the computer access layer's lock and
    /// waits for the engine's (Initialize → Initialized → FanControlEngine.LoadSensors); from V286 on, AllSensors takes the
    /// layer's lock too. A reader that already holds the engine lock deadlocks FanControl. TryEnter keeps a failure finite.
    /// </summary>
    private static void LockOrderTests(Action<string, bool, string> check)
    {
        var layer = Stub.Of<IComputerAccessLayer>();
        var engine = new FanControlEngine(layer, Stub.Of<IApplicationState>(), Stub.Of<IApplicationClock>(), Stub.Of<ILogger>());
        var engineLock = typeof(FanControlEngine).GetField("_lock", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(engine)
                         ?? throw new InvalidOperationException("FanControlEngine._lock not found");
        var bridge = new EngineBridge(engine);
        var layerLock = new object();
        using var layerHeld = new ManualResetEventSlim();
        using var reading = new ManualResetEventSlim();
        ((Stub)(object)layer).OnCall = name =>
        {
            if (name != "get_AllSensors") return;
            reading.Set();
            lock (layerLock) { }
        };

        bool readerCame = false, gotEngineLock = false;
        var refresh = Task.Run(() =>
        {
            lock (layerLock)
            {
                layerHeld.Set();
                readerCame = reading.Wait(TimeSpan.FromSeconds(5));
                gotEngineLock = Monitor.TryEnter(engineLock, TimeSpan.FromSeconds(2));
                if (gotEngineLock) Monitor.Exit(engineLock);
            }
        });
        layerHeld.Wait();
        var sensors = bridge.HardwareSensorsJson(BackendSensorType.UsagePercent);
        refresh.Wait();
        check("hardware sensors: read during a FanControl refresh does not hold the engine lock (deadlock)",
            bridge.HasHardwareSensors && readerCame && gotEngineLock && sensors.Count == 0, $"readerCame={readerCame}, gotEngineLock={gotEngineLock}");
    }

    /// <summary>Interface stub: void, default values, empty enumerables, no-op disposables.</summary>
    public class Stub : DispatchProxy
    {
        public static T Of<T>() where T : class => Create<T, Stub>();

        /// <summary>Called with the member's name before every stubbed call.</summary>
        public Action<string>? OnCall { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            OnCall?.Invoke(method!.Name);
            var type = method!.ReturnType;
            if (type == typeof(void)) return null;
            if (type == typeof(IDisposable)) return new Nothing();
            if (type.IsValueType) return Activator.CreateInstance(type);
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>)) return Array.CreateInstance(type.GetGenericArguments()[0], 0);
            return null;
        }

        private sealed class Nothing : IDisposable { public void Dispose() { } }
    }
}
