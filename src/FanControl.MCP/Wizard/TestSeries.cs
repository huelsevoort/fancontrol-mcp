using System.Text.Json.Nodes;

namespace FanControl.MCP.Wizard;

/// <summary>
/// Optional wizard step: a structured test series with fixed scenarios (idle, CPU only, GPU only, both, SSD, RAM),
/// heat-soak load phases and cool-downs, recorded with the measurement recorder under consistent phase names
/// ("TS idle", "TS cpu", "TS cool cpu" ...). The plugin starts no load itself: the user runs the tools they have.
/// An optional fan effect check raises one fan output at a time to 100 % during the steady combined load
/// (never lowers anything) and compares against that load phase.
/// </summary>
internal static class TestSeries
{
    public const string Prefix = "TS ";
    public static readonly string[] Scenarios = ["idle", "cpu", "gpu", "both", "ssd", "ram"];
    private static readonly string[] LoadScenarios = ["cpu", "gpu", "both", "ssd", "ram"];
    public const int MinLoadMinutes = 10;
    public const int FanEffectMinutes = 5;
    public const int RecoveryMinutes = 4;
    /// <summary>
    /// Fan effect and recovery phases run while the load is already steady, so only the fan's own settling (~2 min) is skipped.
    /// Shorter than those phases so the comparison never falls back to the warm-up samples.
    /// </summary>
    public const int ShortPhaseSkipSeconds = 120;
    public const int MaxFanEffectControls = 4;

    // ------------------------------------------------------------------ plan

    /// <summary>The ordered protocol. <paramref name="scenarios"/> null = all six; idle is always first.</summary>
    public static JsonObject Plan(JsonObject detection, IReadOnlyCollection<string>? scenarios = null, string intensity = "realistic",
        int loadMinutes = MinLoadMinutes, int cooldownMinutes = 8, bool fanEffect = false, IReadOnlyCollection<string>? fanEffectControls = null, IReadOnlyList<string>? temperatureSensors = null, JsonObject? profile = null, string lang = "en")
    {
        string S(string en, string de) => Loc.Say(lang, en, de);
        var stress = string.Equals(intensity, "stress", StringComparison.OrdinalIgnoreCase);
        loadMinutes = Math.Clamp(loadMinutes, MinLoadMinutes, 30);
        cooldownMinutes = Math.Clamp(cooldownMinutes, 5, 20);

        var wanted = (scenarios is { Count: > 0 } ? scenarios : Scenarios).Select(s => s.Trim().ToLowerInvariant()).ToHashSet();
        var unknown = wanted.Where(s => !Scenarios.Contains(s)).ToList();
        if (unknown.Count > 0) throw new Mcp.ToolException($"Unknown scenario(s): {string.Join(", ", unknown)}. Use: {string.Join(", ", Scenarios)}.");
        var warnings = new JsonArray();

        var dgpu = (detection["gpus"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(g => g["integrated"]?.GetValue<bool>() != true);
        if (dgpu is null && (wanted.Remove("gpu") | wanted.Remove("both")))
            warnings.Add(S("No dedicated GPU detected: the GPU and combined scenarios were left out.", "Keine dedizierte Grafikkarte erkannt: GPU- und Kombi-Szenario entfallen."));

        // Fan effect check: raise one output at a time during the steady combined (else CPU) load. Pumps are left alone
        // (fixed speed by design); outputs already near 100 % show nothing.
        var fxHost = wanted.Contains("both") ? "both" : wanted.Contains("cpu") ? "cpu" : wanted.Contains("gpu") ? "gpu" : null;
        var fxControls = new List<JsonObject>();
        if (fanEffect)
        {
            if (fxHost is null)
                warnings.Add(S("The fan effect check needs a CPU, GPU or combined load phase.", "Der Lüfter-Effekt-Test braucht eine CPU-, GPU- oder Kombi-Lastphase."));
            else
            {
                foreach (var c in (detection["controls"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var id = c["controlId"]?.ToString();
                    var name = c["name"]?.ToString() ?? id;
                    if (id is null || name is null) continue;
                    if (fanEffectControls is { Count: > 0 } && !fanEffectControls.Any(f => string.Equals(f, id, StringComparison.OrdinalIgnoreCase) || string.Equals(f, name, StringComparison.OrdinalIgnoreCase))) continue;
                    if (c["connected"]?.GetValue<bool?>() == false || c["enabled"]?.GetValue<bool?>() == false) continue;
                    if (IsPump(id, $"{name} {c["originalName"]}", profile)) continue;
                    var pct = c["percent"] is JsonValue v && v.TryGetValue<double>(out var p) ? p : (double?)null;
                    if (pct >= 95) continue;
                    fxControls.Add(new JsonObject { ["controlId"] = id, ["name"] = name, ["percentAtPlanTime"] = pct, ["raiseTo"] = 100, ["phase"] = $"{Prefix}fx {name}" });
                    if (fxControls.Count == MaxFanEffectControls) break;
                }
                if (fxControls.Count == 0)
                    warnings.Add(S("No fan output qualifies for the effect check (pumps, disconnected and outputs already near 100 % are skipped).",
                        "Kein Lüfterausgang eignet sich für den Effekt-Test (Pumpen, nicht angeschlossene und schon fast 100 % laufende werden übersprungen)."));
            }
        }

        JsonArray Tools(params string[] t) => new(t.Select(x => (JsonNode)x).ToArray());
        var phases = new JsonArray();
        void Add(string scenario, string kind, int minutes, string title, string run, JsonArray? tools = null, string? phase = null)
        {
            phases.Add(new JsonObject
            {
                ["step"] = phases.Count + 1,
                ["phase"] = phase ?? Prefix + scenario,
                ["scenario"] = scenario,
                ["kind"] = kind,
                ["minutes"] = minutes,
                ["title"] = title,
                ["run"] = run,
                ["suggestedTools"] = tools ?? [],
            });
        }
        void Cool(string after) => Add(after, "cooldown", cooldownMinutes, S($"Cool-down after {after}", $"Abkühlen nach {after}"),
            S("Stop the load and leave the PC idle. Continue when CPU and GPU temperature are within about 3 °C of the idle phase (extend the pause if not).",
              "Last beenden und den PC ruhen lassen. Weiter, wenn CPU- und GPU-Temperatur wieder etwa 3 °C an der Leerlaufphase sind (sonst Pause verlängern)."),
            phase: $"{Prefix}cool {after}");

        Add("idle", "idle", 10, S("Idle baseline", "Leerlauf-Basis"),
            S("Close games, renders and downloads; leave the desktop idle (browser closed). This is the reference for every delta.",
              "Spiele, Renderings und Downloads schließen, Desktop ruhen lassen (Browser zu). Das ist die Referenz für alle Differenzen."));
        if (wanted.Contains("cpu"))
        {
            Add("cpu", "load", loadMinutes, S("CPU only", "Nur CPU"),
                S($"Load only the CPU for {loadMinutes} min (all cores), GPU idle.", $"Nur die CPU {loadMinutes} min auslasten (alle Kerne), GPU im Leerlauf."),
                stress ? Tools("OCCT CPU (steady, AVX2)", "Prime95 small FFTs", "y-cruncher stress test")
                       : Tools("Cinebench multi-core with a 10-minute minimum test duration", "a long compile or video export (CPU encoder)"));
            Cool("cpu");
        }
        if (wanted.Contains("gpu"))
        {
            Add("gpu", "load", loadMinutes, S("GPU only", "Nur GPU"),
                S($"Load only the graphics card for {loadMinutes} min, CPU as idle as possible.", $"Nur die Grafikkarte {loadMinutes} min auslasten, CPU möglichst ruhig."),
                stress ? Tools("FurMark", "OCCT 3D Adaptive", "3DMark stress test (looped)")
                       : Tools("a game benchmark or a GPU-heavy game scene in a loop", "Unigine Superposition / Heaven in a loop", "3DMark stress test"));
            Cool("gpu");
        }
        if (wanted.Contains("both"))
        {
            Add("both", "load", loadMinutes, S("CPU and GPU together", "CPU und GPU zusammen"),
                S($"Load CPU and GPU at the same time for {loadMinutes} min: the worst case for case airflow.",
                  $"CPU und GPU gleichzeitig {loadMinutes} min auslasten: der Ernstfall für den Gehäuseluftstrom."),
                stress ? Tools("OCCT Power test", "Prime95 + FurMark together")
                       : Tools("a demanding game (loads both)", "Cinebench + a GPU benchmark loop together"));
        }
        if (fxHost is not null && fxControls.Count > 0)
        {
            // Inserted right after the host load phase, before its cool-down, while the load keeps running.
            var hostIndex = phases.OfType<JsonObject>().ToList().FindIndex(p => p["phase"]?.ToString() == Prefix + fxHost);
            var insertAt = hostIndex + 1;
            var fxPhases = new List<JsonObject>();
            foreach (var c in fxControls)
            {
                fxPhases.Add(new JsonObject
                {
                    ["phase"] = c["phase"]!.ToString(), ["scenario"] = fxHost, ["kind"] = "fan_effect", ["minutes"] = FanEffectMinutes,
                    ["title"] = S($"Fan effect: {c["name"]} at 100 %", $"Lüfter-Effekt: {c["name"]} auf 100 %"),
                    ["run"] = S($"Keep the {fxHost} load running. Raise only '{c["name"]}' to 100 %, everything else unchanged; hand it back right after this phase.",
                                $"Die {fxHost}-Last weiterlaufen lassen. Nur „{c["name"]}“ auf 100 % anheben, alles andere unverändert; direkt nach dieser Phase zurückgeben."),
                    ["controlId"] = c["controlId"]!.ToString(), ["raiseTo"] = 100, ["suggestedTools"] = new JsonArray(),
                    ["afterwards"] = $"restore_restore_point(<id from create_restore_point>), then set_fan_automatic(\"{c["controlId"]}\") unless that output was deliberately manual before the series.",
                });
                fxPhases.Add(new JsonObject
                {
                    // Numbered: get_measurement_summary groups by label, so a repeated label would merge separate recoveries.
                    ["phase"] = $"{Prefix}{fxHost} again {fxPhases.Count / 2 + 1}", ["scenario"] = fxHost, ["kind"] = "load", ["minutes"] = RecoveryMinutes,
                    ["title"] = S("Back to normal fan settings", "Zurück zu den normalen Lüftereinstellungen"),
                    ["run"] = S("Load keeps running; fans are back on their curves (restore point). Lets temperatures return before the next output.",
                                "Last läuft weiter; Lüfter wieder auf ihren Kurven (Wiederherstellungspunkt). Temperaturen kehren zurück, bevor der nächste Ausgang dran ist."),
                    ["suggestedTools"] = new JsonArray(),
                });
            }
            fxPhases.RemoveAt(fxPhases.Count - 1); // the last output is followed by the cool-down directly
            var list = phases.OfType<JsonObject>().Select(p => (JsonObject)p.DeepClone()).ToList();
            list.InsertRange(insertAt, fxPhases);
            phases = new JsonArray(list.Select((p, i) => { p["step"] = i + 1; return (JsonNode)p; }).ToArray());
        }
        if (wanted.Contains("both")) Cool("both");
        if (wanted.Contains("ssd"))
        {
            Add("ssd", "load", MinLoadMinutes, S("SSD", "SSD"),
                S("Sustained writes to the NVMe/SSD for 10 min; shows whether the drive needs airflow (most throttle around 70–80 °C).",
                  "Dauerhaft 10 min auf die NVMe/SSD schreiben; zeigt, ob das Laufwerk Luftstrom braucht (die meisten drosseln ab etwa 70–80 °C)."),
                Tools("CrystalDiskMark with 5 runs and a large test size, repeated", "copying a large folder (tens of GB) back and forth"));
            Cool("ssd");
        }
        if (wanted.Contains("ram"))
        {
            Add("ram", "load", MinLoadMinutes, S("RAM", "Arbeitsspeicher"),
                S("Memory stress for 10 min; shows DIMM temperatures (only if the modules report them).",
                  "10 min Speicherlast; zeigt DIMM-Temperaturen (nur wenn die Module sie melden)."),
                Tools("OCCT Memory", "TestMem5", "y-cruncher (memory-bound tests)"));
            Cool("ram");
        }

        var total = phases.OfType<JsonObject>().Sum(p => p["minutes"]!.GetValue<int>());
        var maxMinutes = Math.Min(180, total + 15);
        if (total + 15 > 180)
            warnings.Add(S($"The series takes {total} min but one measurement records at most 180 min: leave out scenarios or run it in two parts.",
                $"Die Serie dauert {total} min, eine Messung zeichnet aber höchstens 180 min auf: Szenarien weglassen oder in zwei Teilen messen."));
        if (stress)
            warnings.Add(S("Stress tools are a worst case beyond normal use: temperatures may reach their limits. The guard stays on; stop the tool if anything looks wrong.",
                "Stresstests sind ein Worst Case jenseits normaler Nutzung: Temperaturen können ihre Grenzen erreichen. Der Wächter bleibt an; das Tool bei Auffälligkeiten beenden."));

        var sensorArg = temperatureSensors is { Count: > 0 }
            ? ", temperature_sensors=" + new JsonArray(temperatureSensors.Select(t => (JsonNode)t).ToArray()).ToJsonString()
            : "";
        return new JsonObject
        {
            ["title"] = S("Structured test series (optional)", "Strukturierte Testreihe (optional)"),
            ["why"] = S("Fixed scenarios show which component heats which sensor and which fan reacts, with heat soak and cool-downs so phases are comparable.",
                        "Feste Szenarien zeigen, welche Komponente welchen Sensor aufheizt und welcher Lüfter reagiert; mit Aufwärm- und Abkühlzeiten, damit die Phasen vergleichbar sind."),
            ["intensity"] = stress ? "stress" : "realistic",
            ["totalMinutes"] = total,
            ["phases"] = phases,
            ["temperatureSensors"] = new JsonArray((temperatureSensors ?? []).Select(t => (JsonNode)t).ToArray()),
            ["fanEffectControls"] = new JsonArray(fxControls.Select(c => (JsonNode)c).ToArray()),
            ["warnings"] = warnings,
            ["noDownloads"] = S("Use tools the user already has installed; the plugin starts and downloads nothing.",
                                "Nur bereits installierte Tools verwenden; das Plugin startet und lädt nichts herunter."),
            ["instructions"] = new JsonArray(
                "Explain the series and get the user's OK. Each load phase needs at least 10 minutes (heat soak).",
                $"start_measurement(phase=\"{Prefix}idle\", guard=true, max_minutes={maxMinutes}, interval_seconds=5{sensorArg}). Never pass guard=false.",
                "Walk through 'phases' in order: tell the user what to run (run, suggestedTools), call mark_phase with the exact 'phase' label the moment the load starts or stops, wait 'minutes'.",
                "Cool-downs: check get_measurement_summary(skip_seconds=0) and extend the pause until CPU/GPU are within ~3 °C of the idle phase.",
                "fan_effect phases: create_restore_point first; set_fan_speed(controlId, 100) only if that is higher than the output's current percent (never lower any fan, never touch CPU/GPU/pump settings otherwise); mark_phase; after 'minutes' IMMEDIATELY hand the output back ('afterwards': restore_restore_point, then set_fan_automatic) before anything else, then mark_phase with the next label. Never leave an output at a manual 100 %.",
                "If the series is interrupted or abandoned during a fan_effect phase, restore and set_fan_automatic that output first.",
                "If the guard event fires, stop the series and let the system cool down.",
                "Before any save_config: make sure every fan_effect output is back on automatic (list_controls; set_fan_automatic) so no test override is saved.",
                "At the end: stop_measurement, then compare_test_series and explain which component heats which sensor, which fans react and what each fan output changed."),
        };
    }

    /// <summary>A pump by the wizard profile (fans[].position or role "pump") or by its name.</summary>
    internal static bool IsPump(string controlId, string names, JsonObject? profile)
    {
        var entry = (profile?["fans"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(f => string.Equals(f["controlId"]?.ToString(), controlId, StringComparison.OrdinalIgnoreCase));
        if (entry is not null && (entry["position"]?.ToString() == "pump" || entry["role"]?.ToString() == "pump")) return true;
        return names.Contains("pump", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Seconds to skip at the start of a phase: fan effect and recovery phases are short and start under steady load.</summary>
    internal static int SkipFor(string label, int defaultSkip) =>
        Key(label) == "fx" || label.Contains(" again", StringComparison.OrdinalIgnoreCase) ? Math.Min(defaultSkip, ShortPhaseSkipSeconds) : defaultSkip;

    private static readonly string[] SensorHints =
        ["ssd", "nvme", "drive", "disk", "composite", "dimm", "memory", "liquid", "coolant", "water", "chipset", "pch", "vrm", "ambient", "hot spot", "hotspot"];

    /// <summary>
    /// Temperatures worth recording besides CPU/GPU: the ones fan curves read plus drives, DIMMs, liquid, chipset, VRM and
    /// hot spot, so the SSD and RAM scenarios have something to show. Curve sources first, no duplicates.
    /// </summary>
    internal static List<string> SuggestSensors(JsonArray allTemperatures, IEnumerable<string> curveSources)
    {
        var ids = new List<string>();
        void Add(string? id)
        {
            if (!string.IsNullOrWhiteSpace(id) && !ids.Contains(id, StringComparer.OrdinalIgnoreCase)) ids.Add(id);
        }
        foreach (var id in curveSources) Add(id);
        foreach (var t in allTemperatures.OfType<JsonObject>())
        {
            var text = $"{t["name"]} {t["originalName"]} {t["origin"]} {t["id"]}";
            if (SensorHints.Any(h => text.Contains(h, StringComparison.OrdinalIgnoreCase))) Add(t["id"]?.ToString());
        }
        return ids;
    }

    // ------------------------------------------------------------------ comparison

    /// <summary>Compares the "TS ..." phases of a measurement summary against the idle phase.</summary>
    public static JsonObject Compare(JsonObject summary, string lang = "en")
    {
        string S(string en, string de) => Loc.Say(lang, en, de);
        var phases = (summary["phases"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(p => (Label: p["phase"]?.ToString() ?? "", Metrics: p["metrics"] as JsonObject ?? []))
            .Where(p => p.Label.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        var notes = new JsonArray();
        var idle = phases.FirstOrDefault(p => Key(p.Label) == "idle");
        if (idle.Label is null)
            return new JsonObject { ["error"] = S("No 'TS idle' phase recorded: run the series from plan_test_series first.", "Keine Phase „TS idle“ aufgezeichnet: zuerst die Serie aus plan_test_series durchführen.") };

        static double? Avg(JsonObject m, string k) => m[k]?["avg"] is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
        static double? Get(JsonObject m, string k, string f) => m[k]?[f] is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
        static bool IsTemp(string k) => k is "cpu_temp_c" or "gpu_temp_c" || k.StartsWith("temp ", StringComparison.Ordinal);
        static bool IsFan(string k) => k.StartsWith("rpm ", StringComparison.Ordinal) || k.StartsWith("pct ", StringComparison.Ordinal);
        static double R(double v) => Math.Round(v, 1);

        JsonArray Deltas(JsonObject metrics, JsonObject reference, Func<string, bool> filter) => new(metrics
            .Where(kv => filter(kv.Key) && Avg(metrics, kv.Key) is not null && Avg(reference, kv.Key) is not null)
            .Select(kv => new { kv.Key, Avg = Avg(metrics, kv.Key)!.Value, Delta = Avg(metrics, kv.Key)!.Value - Avg(reference, kv.Key)!.Value, Max = Get(metrics, kv.Key, "max") })
            .OrderByDescending(x => x.Delta)
            .Select(x => (JsonNode)new JsonObject { ["metric"] = x.Key, ["avg"] = R(x.Avg), ["max"] = x.Max, ["delta"] = R(x.Delta) }).ToArray());

        // Load phases (the first phase per scenario; "TS both again" etc. only serve the fan effect check).
        var scenarios = new JsonArray();
        var byScenario = new Dictionary<string, JsonObject>();
        foreach (var p in phases.Where(p => LoadScenarios.Contains(Key(p.Label)) && !p.Label.Contains(" again", StringComparison.OrdinalIgnoreCase)))
        {
            var scenario = Key(p.Label);
            if (byScenario.ContainsKey(scenario)) continue;
            var cpuSpread = Get(p.Metrics, "cpu_temp_c", "max") - Get(p.Metrics, "cpu_temp_c", "min");
            var gpuSpread = Get(p.Metrics, "gpu_temp_c", "max") - Get(p.Metrics, "gpu_temp_c", "min");
            var temps = Deltas(p.Metrics, idle.Metrics, IsTemp);
            var entry = new JsonObject
            {
                ["phase"] = p.Label,
                ["scenario"] = scenario,
                // Steady state: the settled part of the phase moved less than 4 °C on CPU and GPU.
                ["steady"] = (cpuSpread ?? 0) <= 4 && (gpuSpread ?? 0) <= 4,
                ["temperatures"] = temps,
                ["fans"] = Deltas(p.Metrics, idle.Metrics, IsFan),
                ["hottest"] = new JsonArray(temps.Take(3).Select(t => t!.DeepClone()).ToArray()),
            };
            if (entry["steady"]!.GetValue<bool>() is false)
                notes.Add(S($"'{p.Label}' was still warming up (spread over 4 °C): lengthen that phase or raise skip_seconds.",
                    $"„{p.Label}“ hat sich noch aufgewärmt (Spanne über 4 °C): Phase verlängern oder skip_seconds erhöhen."));
            byScenario[scenario] = entry;
            scenarios.Add(entry);
        }

        // Which scenario heats each sensor most / raises each fan most.
        JsonArray Attribution(string listName, string resultName)
        {
            var best = new Dictionary<string, (string Scenario, double Delta)>(StringComparer.Ordinal);
            foreach (var (scenario, entry) in byScenario)
                foreach (var t in (entry[listName] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var metric = t["metric"]!.ToString();
                    var d = t["delta"]!.GetValue<double>();
                    if (!best.TryGetValue(metric, out var b) || d > b.Delta) best[metric] = (scenario, d);
                }
            return new JsonArray(best.Where(b => b.Value.Delta >= 1).OrderBy(b => b.Key, StringComparer.Ordinal)
                .Select(b => (JsonNode)new JsonObject { ["metric"] = b.Key, [resultName] = b.Value.Scenario, ["delta"] = b.Value.Delta }).ToArray());
        }

        // Fan effect: each fx phase against the load phase it interrupted (the newest earlier load phase of the same scenario).
        var effects = new JsonArray();
        for (var i = 0; i < phases.Count; i++)
        {
            var p = phases[i];
            if (Key(p.Label) != "fx") continue;
            // The load phase right before this one (the host load or the previous recovery), never a later or merged group.
            var reference = i > 0 && LoadScenarios.Contains(Key(phases[i - 1].Label)) ? phases[i - 1] : default;
            if (reference.Label is null) continue;
            var temps = Deltas(p.Metrics, reference.Metrics, IsTemp);
            var ordered = temps.OfType<JsonObject>().OrderBy(t => t["delta"]!.GetValue<double>()).ToList();
            effects.Add(new JsonObject
            {
                ["phase"] = p.Label,
                ["output"] = p.Label[(Prefix.Length + 3)..].Trim(),
                ["comparedWith"] = reference.Label,
                ["temperatures"] = new JsonArray(ordered.Select(t => (JsonNode)t.DeepClone()).ToArray()),
                ["fans"] = Deltas(p.Metrics, reference.Metrics, IsFan),
                ["bestDrop"] = ordered.FirstOrDefault()?.DeepClone(),
            });
        }
        if (effects.Count > 0)
            notes.Add(S("Fan effect: negative deltas are cooling by that output at 100 %. A drop under ~1 °C means the output barely helps that sensor.",
                "Lüfter-Effekt: negative Differenzen sind Kühlung durch diesen Ausgang auf 100 %. Unter ~1 °C hilft der Ausgang diesem Sensor kaum."));

        // Cool-downs: did temperatures return to idle (the minimum of the phase against the idle average)?
        var cooldowns = new JsonArray();
        foreach (var p in phases.Where(p => Key(p.Label) == "cool"))
        {
            var residual = new JsonObject();
            foreach (var k in new[] { "cpu_temp_c", "gpu_temp_c" })
                if (Get(p.Metrics, k, "min") is { } min && Avg(idle.Metrics, k) is { } baseline) residual[k] = R(min - baseline);
            var recovered = residual.All(r => r.Value!.GetValue<double>() <= 3);
            cooldowns.Add(new JsonObject { ["phase"] = p.Label, ["residualVsIdle"] = residual, ["recovered"] = recovered });
            if (!recovered)
                notes.Add(S($"'{p.Label}' did not get back to idle temperatures: the next phase started warm; compare it with care.",
                    $"„{p.Label}“ kam nicht auf Leerlauftemperatur zurück: die nächste Phase startete warm, mit Vorsicht vergleichen."));
        }

        return new JsonObject
        {
            ["idlePhase"] = idle.Label,
            ["scenarios"] = scenarios,
            ["sensorHeatedMostBy"] = Attribution("temperatures", "heatedMostBy"),
            ["fanRaisedMostBy"] = Attribution("fans", "raisedMostBy"),
            ["fanEffects"] = effects,
            ["cooldowns"] = cooldowns,
            ["notes"] = notes,
            ["legend"] = S("delta = steady-state average minus the idle average (°C, RPM or %). Load phases are compared without their first skip_seconds.",
                           "delta = eingeschwungener Mittelwert minus Leerlauf-Mittelwert (°C, RPM oder %). Lastphasen ohne ihre ersten skip_seconds verglichen."),
        };
    }

    /// <summary>"TS cool cpu" → "cool", "TS cpu" → "cpu", "TS fx Front" → "fx".</summary>
    internal static string Key(string label)
    {
        if (!label.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return "";
        var rest = label[Prefix.Length..].Trim();
        var space = rest.IndexOf(' ');
        return (space < 0 ? rest : rest[..space]).ToLowerInvariant();
    }
}
