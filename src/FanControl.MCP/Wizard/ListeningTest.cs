using System.Text.Json.Nodes;
using FanControl.MCP.Engine;
using FanControl.MCP.Mcp;

namespace FanControl.MCP.Wizard;

/// <summary>
/// Guided listening test: steps one control through a few fixed speeds and asks the user per step whether the fan is
/// barely audible, acceptable or loud. The thresholds are saved as fans[].noise in the system profile; the planner
/// caps the curves' quiet range with them (<see cref="CurveStyle"/>).
///
/// Safety: a restore point is taken first and restored at the end (also on cancel, error or 10 minutes without an
/// answer); speeds never go below the fan's stop value + 5 % (pumps: 60 %); CPU/GPU/pump/radiator fans are never set
/// below their current curve output while their component is warm.
/// </summary>
internal static class ListeningTest
{
    public const string Barely = "barely_audible";
    public const string Acceptable = "acceptable";
    public const string Loud = "loud";
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(10);

    // ------------------------------------------------------------------ pure logic (tested)

    /// <summary>
    /// Speeds to test, ascending. Requested speeds (default 30/45/60/75/90 %) are raised to the safe minimum
    /// (stop + 5 %, pumps 60 %), and for a component fan whose component is warm to its current curve output.
    /// </summary>
    public static List<int> PlanSpeeds(IEnumerable<int>? requested, double stop, string position, bool componentWarm, double currentPercent)
    {
        var min = stop > 0 ? (int)Math.Ceiling(stop) + 5 : 20;
        if (position == "pump") min = Math.Max(min, 60);
        if (componentWarm && IsComponentFan(position)) min = Math.Max(min, (int)Math.Ceiling(currentPercent));
        min = Math.Clamp(min, 0, 100);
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

    internal sealed class Session
    {
        public required string ControlId { get; init; }
        public required string Name { get; init; }
        public required string RestorePointId { get; init; }
        public required List<int> Speeds { get; init; }
        public List<(int Percent, string Rating)> Ratings { get; } = [];
        public int Index { get; set; }
        public Timer? Watchdog { get; set; }
    }

    /// <summary>
    /// action=start: prepares the test and (with forms) runs it completely; in chat clients sets the first speed and
    /// returns the question. action=answer: records the rating and moves on. action=cancel: restores right away.
    /// </summary>
    public static JsonObject Run(WizardContext ctx, EngineBridge engine, JsonObject detection, string action, string? controlRef, IEnumerable<int>? speeds, string? rating, int settleSeconds, string lang)
    {
        string S(string en, string de) => Loc.Say(lang, en, de);
        lock (ctx)
        {
            switch (action)
            {
                case "cancel":
                    if (ctx.Listening is null) return new JsonObject { ["status"] = "idle" };
                    Finish(ctx, engine, save: false);
                    return new JsonObject { ["status"] = "cancelled", ["restored"] = true };
                case "answer":
                {
                    var s = ctx.Listening ?? throw new ToolException("No listening test is running. Start one with action=start.");
                    if (rating is not (Barely or Acceptable or Loud)) throw new ToolException("rating must be barely_audible, acceptable or loud.");
                    s.Ratings.Add((s.Speeds[s.Index], rating));
                    s.Index++;
                    if (rating == Loud || s.Index >= s.Speeds.Count) return Finish(ctx, engine, save: true, lang);
                    return SetStep(ctx, engine, s, settleSeconds, lang);
                }
                case "start":
                    break;
                default:
                    throw new ToolException("action must be start, answer or cancel.");
            }

            if (ctx.Listening is not null) Finish(ctx, engine, save: false);
            if (string.IsNullOrWhiteSpace(controlRef)) throw new ToolException("control_id is required to start a listening test.");
            var control = engine.Controls(true).OfType<JsonObject>().FirstOrDefault(c =>
                              string.Equals(c["id"]?.ToString(), controlRef, StringComparison.OrdinalIgnoreCase) || string.Equals(c["name"]?.ToString(), controlRef, StringComparison.OrdinalIgnoreCase))
                          ?? throw new ToolException($"Control '{controlRef}' not found (see list_controls).");
            var id = control["id"]!.ToString();
            var name = control["name"]?.ToString() ?? id;
            var position = Position(ctx.Profile.Snapshot(), id, name);
            var warm = ComponentWarm(detection, position);
            var plan = PlanSpeeds(speeds, Dbl(control["stop"]) ?? 0, position, warm, Dbl(control["currentPercent"]) ?? 0);
            var rp = engine.CreateRestorePoint($"listening test {name}");
            var session = new Session { ControlId = id, Name = name, RestorePointId = rp["id"]!.ToString(), Speeds = plan };
            ctx.Listening = session;

            var call = McpCallContext.Current;
            if (call?.Session?.SupportsForms != true) return SetStep(ctx, engine, session, settleSeconds, lang);

            // Forms: run all steps in this call.
            try
            {
                while (session.Index < session.Speeds.Count)
                {
                    var pct = session.Speeds[session.Index];
                    engine.SetManual(id, pct);
                    Thread.Sleep(TimeSpan.FromSeconds(settleSeconds));
                    var result = call.Elicit(
                        S($"Listening test {session.Index + 1}/{session.Speeds.Count}: '{name}' now runs at {pct} %. How does it sound from where you sit?",
                          $"Hörtest {session.Index + 1}/{session.Speeds.Count}: „{name}“ läuft jetzt mit {pct} %. Wie klingt er von deinem Platz aus?"),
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
                    if (result?["action"]?.ToString() != "accept" || result["content"]?["rating"]?.ToString() is not { } r)
                    {
                        Finish(ctx, engine, save: false);
                        return new JsonObject { ["status"] = "cancelled", ["restored"] = true };
                    }
                    session.Ratings.Add((pct, r));
                    session.Index++;
                    if (r == Loud) break;
                }
                return Finish(ctx, engine, save: true, lang);
            }
            catch
            {
                Finish(ctx, engine, save: false);
                throw;
            }
        }
    }

    private static JsonObject SetStep(WizardContext ctx, EngineBridge engine, Session s, int settleSeconds, string lang)
    {
        var pct = s.Speeds[s.Index];
        engine.SetManual(s.ControlId, pct);
        s.Watchdog?.Dispose();
        s.Watchdog = new Timer(_ =>
        {
            lock (ctx) { if (ctx.Listening == s) Finish(ctx, engine, save: false); }
        }, null, AnswerTimeout, Timeout.InfiniteTimeSpan);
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
                       "action=cancel restores the previous settings; without an answer they are restored after 10 minutes.",
        };
    }

    private static JsonObject Finish(WizardContext ctx, EngineBridge engine, bool save, string lang = "en")
    {
        var s = ctx.Listening;
        ctx.Listening = null;
        if (s is null) return new JsonObject { ["status"] = "idle" };
        s.Watchdog?.Dispose();
        try { engine.Restore(s.RestorePointId); }
        catch { engine.SetAutomatic(s.ControlId, null); }
        if (!save) return new JsonObject { ["status"] = "cancelled", ["restored"] = true };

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

    /// <summary>Is the component this fan cools warm (within 20 °C of its no-loss temperature)?</summary>
    private static bool ComponentWarm(JsonObject detection, string position)
    {
        if (!IsComponentFan(position)) return false;
        bool Warm(JsonNode? temp, JsonNode? limits, double defaultN) => Dbl(temp) is { } t && t >= (Dbl(limits?["noLossBelow"]) ?? defaultN) - 20;
        var cpu = detection["cpu"];
        var gpu = (detection["gpus"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(g => g["integrated"]?.GetValue<bool>() != true);
        var cpuWarm = Warm(cpu?["currentTemperature"], cpu?["limits"], 85);
        var gpuWarm = Warm(gpu?["currentTemperature"], gpu?["limits"], 80);
        // Unknown temperatures count as warm: then the test never goes below the current curve.
        if (position == "gpu") return gpuWarm || Dbl(gpu?["currentTemperature"]) is null;
        return cpuWarm || Dbl(cpu?["currentTemperature"]) is null;
    }

    private static double? Dbl(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : n is JsonValue i && i.TryGetValue<int>(out var x) ? x : null;
}
