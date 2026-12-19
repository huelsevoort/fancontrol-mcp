using System.Text.Json.Nodes;
using FanControl.MCP.Engine;
using FanControl.MCP.Mcp;

namespace FanControl.MCP.Wizard;

/// <summary>What the listening test needs from FanControl (an interface so the risky paths can be tested offline).</summary>
internal interface IListeningEngine
{
    JsonArray Controls();
    JsonArray Temperatures();
    void SetManual(string controlId, int percent);
    /// <summary>Back to the fan curve; <paramref name="manualPercent"/> restores the stored manual value in the same update.</summary>
    void SetAutomatic(string controlId, int? manualPercent = null);
    void SetEnabled(string controlId, bool enabled);
    /// <summary>Extra safety net for a manual undo; the test itself never depends on it.</summary>
    string? CreateRestorePoint(string label);
}

internal sealed class BridgeListeningEngine(EngineBridge e) : IListeningEngine
{
    public JsonArray Controls() => e.Controls(true);
    public JsonArray Temperatures() => e.Temperatures(true);
    public void SetManual(string controlId, int percent) => e.SetManual(controlId, percent);
    public void SetAutomatic(string controlId, int? manualPercent = null) => e.SetAutomatic(controlId, null, manualPercent);
    public void SetEnabled(string controlId, bool enabled) => e.SetEnabled(controlId, enabled);
    public string? CreateRestorePoint(string label) => e.CreateRestorePoint(label)["id"]?.ToString();
}

/// <summary>
/// Guided listening test: steps one control through a few fixed speeds and asks the user per step whether the fan is
/// barely audible, acceptable or loud. The thresholds are saved as fans[].noise in the system profile; the planner
/// caps the curves' quiet range with them (<see cref="CurveStyle"/>).
///
/// Safety:
/// - speeds never go below the fan's stop value + 5 % (pumps: 60 %) nor below the configured minimumManualPercent;
/// - CPU/GPU/pump/radiator fans never go below their current curve output while the component is warm, and the
///   component temperature is watched every few seconds: above (no-loss temperature − 10 °C) the test stops;
/// - only the tested control is put back as it was (enabled, manual % or its curve) at the end, on cancel, on error,
///   on a temperature rise and after 10 minutes without an answer. A restore point is taken as an extra safety net.
/// </summary>
internal static class ListeningTest
{
    public const string Barely = "barely_audible";
    public const string Acceptable = "acceptable";
    public const string Loud = "loud";
    public static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan GuardInterval = TimeSpan.FromSeconds(3);

    // ------------------------------------------------------------------ pure logic

    /// <summary>
    /// Speeds to test, ascending. Requested speeds (default 30/45/60/75/90 %) are raised to the safe minimum
    /// (stop + 5 %, pumps 60 %, the configured minimum manual %), and for a component fan whose component is warm to
    /// its current curve output.
    /// </summary>
    public static List<int> PlanSpeeds(IEnumerable<int>? requested, double stop, string position, bool componentWarm, double currentPercent, int minimumManualPercent = 0)
    {
        var min = stop > 0 ? (int)Math.Ceiling(stop) + 5 : 20;
        if (position == "pump") min = Math.Max(min, 60);
        if (componentWarm && IsComponentFan(position)) min = Math.Max(min, (int)Math.Ceiling(currentPercent));
        min = Math.Clamp(Math.Max(min, minimumManualPercent), 0, 100);
        var speeds = (requested ?? [30, 45, 60, 75, 90]).Select(s => Math.Clamp(s, min, 100)).Distinct().Order().ToList();
        return speeds.Count > 0 ? speeds : [min];
    }

    public static bool IsComponentFan(string position) => position is "cpu_cooler" or "gpu" or "pump" or "radiator";

    /// <summary>
    /// Thresholds from ratings by speed: barelyAudible = highest speed up to which every rating was "barely audible",
    /// acceptable = highest speed before the first "loud", loud = first speed rated loud. Null when not reached.
    /// </summary>
    public static JsonObject Thresholds(IEnumerable<(int Percent, string Rating)> ratings)
    {
        double? barely = null, acceptable = null, loud = null;
        var stillBarely = true;
        foreach (var (p, r) in ratings.OrderBy(x => x.Percent))
        {
            if (r == Loud) { loud = p; break; }
            acceptable = p;
            if (r == Barely && stillBarely) barely = p; else stillBarely = false;
        }
        var o = new JsonObject();
        if (barely is { } b) o["barelyAudible"] = b;
        if (acceptable is { } a) o["acceptable"] = a;
        if (loud is { } l) o["loud"] = l;
        return o;
    }

    /// <summary>Profile position of a control, or a guess from its name.</summary>
    public static string Position(JsonObject profile, string controlId, string name)
    {
        var described = (profile["fans"] as JsonArray ?? []).OfType<JsonObject>()
            .FirstOrDefault(f => string.Equals(f["controlId"]?.ToString(), controlId, StringComparison.OrdinalIgnoreCase))?["position"]?.ToString();
        if (described is not null) return described;
        var n = $"{name} {controlId}".ToLowerInvariant();
        if (n.Contains("pump")) return "pump";
        if (n.Contains("nvapi") || n.Contains("adlx") || n.Contains("gpu")) return "gpu";
        if (n.Contains("cpu")) return "cpu_cooler";
        if (n.Contains("rad") || n.Contains("aio")) return "radiator";
        return "other";
    }

    // ------------------------------------------------------------------ session

    internal sealed record ControlState(bool Enabled, bool Manual, int ManualPercent);

    internal sealed class Session
    {
        public required string ControlId { get; init; }
        public required string Name { get; init; }
        public required List<int> Speeds { get; init; }
        public required ControlState Previous { get; init; }
        public required IListeningEngine Engine { get; init; }
        public required Func<DateTime> Now { get; init; }
        public required Action<string> Log { get; init; }
        /// <summary>Temperature sensor of the cooled component and the temperature at which the test stops (component fans only).</summary>
        public string? GuardSensorId { get; init; }
        public double GuardLimit { get; init; }
        public string? RestorePointId { get; init; }
        public object Gate { get; } = new();
        public List<(int Percent, string Rating)> Ratings { get; } = [];
        public int Index { get; set; }
        public DateTime LastActivity { get; set; }
        public bool Done { get; private set; }
        public string? StopReason { get; private set; }
        public Timer? Timer { get; set; }

        /// <summary>Ends the session once (thread-safe) and puts the control back. False if it had already ended.</summary>
        public bool Stop(string reason)
        {
            lock (Gate)
            {
                if (Done) return false;
                Done = true;
                StopReason = reason;
                Timer?.Dispose();
                RestoreControl(this);
                return true;
            }
        }
    }

    /// <summary>Puts only the tested control back as it was; never throws.</summary>
    private static void RestoreControl(Session s)
    {
        try
        {
            if (s.Previous.Manual) s.Engine.SetManual(s.ControlId, s.Previous.ManualPercent);
            else s.Engine.SetAutomatic(s.ControlId, s.Previous.ManualPercent); // the test overwrote the stored manual value
            if (!s.Previous.Enabled) s.Engine.SetEnabled(s.ControlId, false);
        }
        catch (Exception e)
        {
            s.Log($"Listening test: restoring '{s.Name}' failed ({e.Message}); handing it back to its curve.");
            try { s.Engine.SetAutomatic(s.ControlId); }
            catch (Exception e2) { s.Log($"Listening test: '{s.Name}' could not be handed back to its curve: {e2.Message}"); }
        }
    }

    /// <summary>Guard and watchdog: stops the test on a temperature rise or after the answer timeout. Never throws.</summary>
    public static void Tick(Session s)
    {
        try
        {
            if (s.Done) return;
            if (s.Now() - s.LastActivity > AnswerTimeout)
            {
                if (s.Stop("timeout")) s.Log($"Listening test on '{s.Name}' stopped: no answer for {AnswerTimeout.TotalMinutes:0} minutes, settings restored.");
                return;
            }
            if (s.GuardSensorId is { } id)
            {
                var t = s.Engine.Temperatures().OfType<JsonObject>().FirstOrDefault(x => x["id"]?.ToString() == id);
                if (Dbl(t?["value"]) is { } temp && temp >= s.GuardLimit && s.Stop("temperature"))
                    s.Log($"Listening test on '{s.Name}' stopped: {temp:0} °C reached the guard limit of {s.GuardLimit:0} °C, settings restored.");
            }
        }
        catch (Exception e)
        {
            try { s.Log($"Listening test guard failed: {e.Message}"); } catch { }
            try { s.Stop("error"); } catch { }
        }
    }

    /// <summary>
    /// action=start: prepares the test and (with forms) runs it completely; in chat clients sets the first speed and
    /// returns the question. action=answer: records the rating and moves on. action=cancel: restores right away.
    /// </summary>
    public static JsonObject Run(WizardContext ctx, IListeningEngine engine, JsonObject detection, string action, string? controlRef, IEnumerable<int>? speeds,
        string? rating, int settleSeconds, string lang, int minimumManualPercent = 0, Func<DateTime>? now = null, bool startGuardTimer = true, McpCallContext? call = null)
    {
        string S(string en, string de) => Loc.Say(lang, en, de);
        now ??= () => DateTime.UtcNow;
        Session? current;
        lock (ctx.ListeningGate) current = ctx.Listening;

        switch (action)
        {
            case "cancel":
                if (current is null) return new JsonObject { ["status"] = "idle" };
                Clear(ctx, current);
                current.Stop("cancel");
                return Ended(current, lang);
            case "answer":
            {
                var s = current ?? throw new ToolException("No listening test is running. Start one with action=start.");
                if (rating is not (Barely or Acceptable or Loud)) throw new ToolException("rating must be barely_audible, acceptable or loud.");
                try
                {
                    lock (s.Gate)
                    {
                        if (s.Done) { Clear(ctx, s); return Ended(s, lang); }
                        s.Ratings.Add((s.Speeds[s.Index], rating));
                        s.Index++;
                        s.LastActivity = now();
                        if (rating != Loud && s.Index < s.Speeds.Count) return SetStep(ctx, s, settleSeconds, lang);
                    }
                    return Complete(ctx, s, lang);
                }
                catch
                {
                    Clear(ctx, s);
                    s.Stop("error");
                    throw;
                }
            }
            case "start":
                break;
            default:
                throw new ToolException("action must be start, answer or cancel.");
        }

        if (current is not null) { Clear(ctx, current); current.Stop("replaced"); }
        if (string.IsNullOrWhiteSpace(controlRef)) throw new ToolException("control_id is required to start a listening test.");
        var control = engine.Controls().OfType<JsonObject>().FirstOrDefault(c =>
                          string.Equals(c["id"]?.ToString(), controlRef, StringComparison.OrdinalIgnoreCase) || string.Equals(c["name"]?.ToString(), controlRef, StringComparison.OrdinalIgnoreCase))
                      ?? throw new ToolException($"Control '{controlRef}' not found (see list_controls).");
        var id = control["id"]!.ToString();
        var name = control["name"]?.ToString() ?? id;
        var position = Position(ctx.Profile.Snapshot(), id, name);
        var (sensorId, temp, noLoss) = Component(detection, position);
        var warm = IsComponentFan(position) && (temp is null || temp >= noLoss - 20);
        var plan = PlanSpeeds(speeds, Dbl(control["stop"]) ?? 0, position, warm, Dbl(control["currentPercent"]) ?? 0, minimumManualPercent);

        var session = new Session
        {
            ControlId = id, Name = name, Speeds = plan, Engine = engine, Now = now, Log = ctx.Log,
            Previous = new ControlState(control["enabled"]?.GetValue<bool?>() != false, control["manualControl"]?.GetValue<bool?>() == true, (int)(Dbl(control["manualPercent"]) ?? 0)),
            GuardSensorId = IsComponentFan(position) ? sensorId : null,
            GuardLimit = noLoss - 10,
            RestorePointId = TryRestorePoint(engine, name, ctx.Log),
            LastActivity = now(),
        };
        lock (ctx.ListeningGate) ctx.Listening = session;
        if (startGuardTimer) session.Timer = new Timer(_ => Tick(session), null, GuardInterval, GuardInterval);

        call ??= McpCallContext.Current;
        try
        {
            if (call?.Session?.SupportsForms != true)
            {
                lock (session.Gate) return SetStep(ctx, session, settleSeconds, lang);
            }
            return RunForms(ctx, session, call, settleSeconds, lang);
        }
        catch
        {
            Clear(ctx, session);
            session.Stop("error");
            throw;
        }
    }

    private static JsonObject RunForms(WizardContext ctx, Session s, McpCallContext call, int settleSeconds, string lang)
    {
        string S(string en, string de) => Loc.Say(lang, en, de);
        while (true)
        {
            int pct;
            lock (s.Gate)
            {
                if (s.Done) { Clear(ctx, s); return Ended(s, lang); }
                if (s.Index >= s.Speeds.Count) break;
                pct = s.Speeds[s.Index];
                s.Engine.SetManual(s.ControlId, pct);
                s.LastActivity = s.Now();
            }
            Thread.Sleep(TimeSpan.FromSeconds(settleSeconds));
            if (s.Done) { Clear(ctx, s); return Ended(s, lang); }
            var result = call.Elicit(
                S($"Listening test {s.Index + 1}/{s.Speeds.Count}: '{s.Name}' now runs at {pct} %. How does it sound from where you sit?",
                  $"Hörtest {s.Index + 1}/{s.Speeds.Count}: „{s.Name}“ läuft jetzt mit {pct} %. Wie klingt er von deinem Platz aus?"),
                new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["rating"] = new JsonObject
                        {
                            ["type"] = "string", ["title"] = S("Noise", "Geräusch"),
                            ["oneOf"] = new JsonArray(
                                new JsonObject { ["const"] = Barely, ["title"] = S("Barely audible", "Kaum hörbar") },
                                new JsonObject { ["const"] = Acceptable, ["title"] = S("Acceptable", "Akzeptabel") },
                                new JsonObject { ["const"] = Loud, ["title"] = S("Loud", "Laut") }),
                        },
                    },
                    ["required"] = new JsonArray("rating"),
                }, TimeSpan.FromMinutes(5));
            lock (s.Gate)
            {
                if (s.Done) { Clear(ctx, s); return Ended(s, lang); }
                if (result?["action"]?.ToString() != "accept" || result["content"]?["rating"]?.ToString() is not ({ } r and (Barely or Acceptable or Loud)))
                {
                    Clear(ctx, s);
                    s.Stop("cancel");
                    return Ended(s, lang);
                }
                s.Ratings.Add((pct, r));
                s.Index++;
                s.LastActivity = s.Now();
                if (r == Loud) break;
            }
        }
        return Complete(ctx, s, lang);
    }

    /// <summary>Caller holds s.Gate.</summary>
    private static JsonObject SetStep(WizardContext ctx, Session s, int settleSeconds, string lang)
    {
        var pct = s.Speeds[s.Index];
        s.Engine.SetManual(s.ControlId, pct);
        s.LastActivity = s.Now();
        return new JsonObject
        {
            ["status"] = "waiting_for_rating",
            ["controlId"] = s.ControlId,
            ["step"] = s.Index + 1,
            ["steps"] = s.Speeds.Count,
            ["percent"] = pct,
            ["question"] = Loc.Say(lang,
                $"'{s.Name}' now runs at {pct} %. Wait {settleSeconds} s, listen from where you usually sit: barely audible, acceptable or loud?",
                $"„{s.Name}“ läuft jetzt mit {pct} %. Warte {settleSeconds} s und hör von deinem üblichen Platz aus hin: kaum hörbar, akzeptabel oder laut?"),
            ["next"] = "Ask the user the question, then call listening_test with action=answer and rating=barely_audible|acceptable|loud. " +
                       "action=cancel restores the previous settings; without an answer they are restored after 10 minutes, and the test stops by itself if the component gets warm.",
        };
    }

    private static JsonObject Complete(WizardContext ctx, Session s, string lang)
    {
        Clear(ctx, s);
        if (!s.Stop("done")) return Ended(s, lang);
        var noise = Thresholds(s.Ratings);
        noise["testedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        noise["ratings"] = new JsonArray(s.Ratings.Select(r => (JsonNode)new JsonObject { ["percent"] = r.Percent, ["rating"] = r.Rating }).ToArray());
        ctx.Profile.Merge(new JsonObject { ["fans"] = new JsonArray(new JsonObject { ["controlId"] = s.ControlId, ["noise"] = noise.DeepClone() }) });
        return new JsonObject
        {
            ["status"] = "done",
            ["controlId"] = s.ControlId,
            ["name"] = s.Name,
            ["noise"] = noise,
            ["restored"] = true,
            ["next"] = Loc.Say(lang,
                "Saved to the profile (fans[].noise). Test the next fan or call propose_baseline_config: the curves stay at or below 'acceptable' below the component's no-loss temperature and still reach 100 % at the limit.",
                "Im Profil gespeichert (fans[].noise). Teste den nächsten Lüfter oder rufe propose_baseline_config auf: Die Kurven bleiben unterhalb der verlustfreien Temperatur bei höchstens „akzeptabel“ und erreichen an der Grenze trotzdem 100 %."),
        };
    }

    private static JsonObject Ended(Session s, string lang) => new()
    {
        ["status"] = s.StopReason == "cancel" ? "cancelled" : "stopped",
        ["reason"] = s.StopReason,
        ["controlId"] = s.ControlId,
        ["restored"] = true,
        ["message"] = s.StopReason switch
        {
            "temperature" => Loc.Say(lang, $"The test stopped because the component reached {s.GuardLimit:0} °C; '{s.Name}' is back on its previous setting. Repeat it when the PC is idle.",
                                           $"Der Test wurde beendet, weil das Bauteil {s.GuardLimit:0} °C erreicht hat; „{s.Name}“ läuft wieder wie vorher. Wiederhole ihn, wenn der PC ruht."),
            "timeout" => Loc.Say(lang, $"No answer for {AnswerTimeout.TotalMinutes:0} minutes: '{s.Name}' is back on its previous setting.",
                                       $"{AnswerTimeout.TotalMinutes:0} Minuten keine Antwort: „{s.Name}“ läuft wieder wie vorher."),
            _ => Loc.Say(lang, $"'{s.Name}' is back on its previous setting.", $"„{s.Name}“ läuft wieder wie vorher."),
        },
    };

    private static void Clear(WizardContext ctx, Session s)
    {
        lock (ctx.ListeningGate) if (ctx.Listening == s) ctx.Listening = null;
    }

    private static string? TryRestorePoint(IListeningEngine engine, string name, Action<string> log)
    {
        try { return engine.CreateRestorePoint($"listening test {name}"); }
        catch (Exception e) { log($"Listening test: restore point failed: {e.Message}"); return null; }
    }

    /// <summary>Temperature sensor, current value and no-loss temperature of the component a fan cools.</summary>
    private static (string? SensorId, double? Temp, double NoLoss) Component(JsonObject detection, string position)
    {
        var gpu = (detection["gpus"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(g => g["integrated"]?.GetValue<bool>() != true);
        if (position == "gpu")
            return (gpu?["temperatureId"]?.ToString(), Dbl(gpu?["currentTemperature"]), Dbl(gpu?["limits"]?["noLossBelow"]) ?? 80);
        var cpu = detection["cpu"];
        return (cpu?["primaryTemperatureId"]?.ToString(), Dbl(cpu?["currentTemperature"]), Dbl(cpu?["limits"]?["noLossBelow"]) ?? 85);
    }

    private static double? Dbl(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : n is JsonValue i && i.TryGetValue<int>(out var x) ? x : null;
}
