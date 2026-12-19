using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using FanControl.MCP;
using FanControl.Plugins;

var remote = args.FirstOrDefault(a => a.StartsWith("http", StringComparison.OrdinalIgnoreCase));
var write = args.Contains("--write");
var token = args.SkipWhile(a => a != "--token").Skip(1).FirstOrDefault();
var failures = 0;

McpPlugin? plugin = null;
string url;
if (remote is null)
{
    // Host the plugin like FanControl would, on a test port.
    var dir = AppContext.BaseDirectory;
    var settingsPath = Path.Combine(dir, "FanControl.MCP.json");
    const string testSettings = """{ "port": 48699, "virtualSensorCount": 2 }""";
    // OneDrive sometimes locks files in synced folders; only write when needed.
    if (!File.Exists(settingsPath) || File.ReadAllText(settingsPath) != testSettings) File.WriteAllText(settingsPath, testSettings);
    plugin = new McpPlugin();
    plugin.Initialize();
    var container = new Container();
    plugin.Load(container);
    Check("plugin registers virtual sensors", container.TempSensors.Count == 2, $"{container.TempSensors.Count} sensors");
    url = "http://127.0.0.1:48699/mcp";
    write = true;
}
else
{
    url = remote;
}

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
if (token is not null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
var nextId = 1;

async Task<(int Status, JsonNode? Body)> Post(string json, string? origin = null)
{
    using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    req.Headers.Accept.ParseAdd("application/json, text/event-stream");
    req.Headers.Add("MCP-Protocol-Version", "2025-06-18");
    if (origin is not null) req.Headers.Add("Origin", origin);
    using var res = await http.SendAsync(req);
    var text = await res.Content.ReadAsStringAsync();
    JsonNode? node = null;
    try { if (text.Length > 0) node = JsonNode.Parse(text); } catch { }
    return ((int)res.StatusCode, node);
}

async Task<JsonNode?> Rpc(string method, JsonObject? @params = null)
{
    var msg = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = nextId++, ["method"] = method };
    if (@params is not null) msg["params"] = @params;
    var (_, body) = await Post(msg.ToJsonString());
    return body;
}

async Task<JsonNode?> Call(string tool, JsonObject? arguments = null)
{
    var res = await Rpc("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments ?? new JsonObject() });
    var result = res?["result"];
    var isError = result?["isError"]?.GetValue<bool>() == true;
    var text = result?["content"]?[0]?["text"]?.GetValue<string>() ?? res?.ToJsonString() ?? "<no response>";
    Console.WriteLine($"--- {tool} {(isError ? "(tool error)" : "")}");
    Console.WriteLine(text.Length > 3000 ? text[..3000] + "\n..." : text);
    return result;
}

void Check(string name, bool ok, string detail = "")
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name} {detail}");
    if (!ok) failures++;
}

try
{
    var init = await Rpc("initialize", new JsonObject
    {
        ["protocolVersion"] = "2025-06-18",
        ["capabilities"] = new JsonObject(),
        ["clientInfo"] = new JsonObject { ["name"] = "smoke-test", ["version"] = "1.0" },
    });
    Check("initialize", init?["result"]?["serverInfo"]?["name"]?.GetValue<string>() == "fancontrol-mcp", init?["result"]?["protocolVersion"]?.ToString() ?? init?.ToJsonString() ?? "");

    var (notifStatus, _) = await Post("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
    Check("initialized notification -> 202", notifStatus == 202, notifStatus.ToString());

    var ping = await Rpc("ping");
    Check("ping", ping?["result"] is JsonObject);

    var tools = await Rpc("tools/list");
    var toolNames = tools?["result"]?["tools"]?.AsArray().Select(t => t?["name"]?.GetValue<string>()).ToList() ?? [];
    Check("tools/list", toolNames.Count >= 10, string.Join(", ", toolNames));

    var unknown = await Rpc("does/not/exist");
    Check("unknown method -> -32601", unknown?["error"]?["code"]?.GetValue<int>() == -32601);

    var (badStatus, bad) = await Post("{not json");
    Check("parse error -> -32700", bad?["error"]?["code"]?.GetValue<int>() == -32700, badStatus.ToString());

    var (forbidden, _) = await Post("""{"jsonrpc":"2.0","id":99,"method":"ping"}""", origin: "https://evil.example");
    Check("foreign Origin -> 403", forbidden == 403, forbidden.ToString());

    var (batchStatus, batch) = await Post("""[{"jsonrpc":"2.0","id":"a","method":"ping"},{"jsonrpc":"2.0","method":"notifications/x"},{"jsonrpc":"2.0","id":"b","method":"ping"}]""");
    Check("batch", batch is JsonArray { Count: 2 }, batchStatus.ToString());

    var status = await Call("get_status");
    Check("get_status", status?["isError"]?.GetValue<bool>() == false);

    var snapshot = await Call("get_snapshot");
    if (remote is null)
        Check("get_snapshot without engine -> tool error", snapshot?["isError"]?.GetValue<bool>() == true);
    else
        Check("get_snapshot", snapshot?["isError"]?.GetValue<bool>() == false);

    if (remote is not null)
    {
        await Call("list_fan_curves");
        await Call("list_configs");
    }

    // ---------------------------------------------------------------- built-in skill
    var resources = await Rpc("resources/list");
    Check("resources/list has guide", resources?["result"]?["resources"]?[0]?["uri"]?.GetValue<string>() == "fancontrol://guides/fan-curve-best-practices");
    var guideRes = await Rpc("resources/read", new JsonObject { ["uri"] = "fancontrol://guides/fan-curve-best-practices" });
    Check("resources/read returns markdown", guideRes?["result"]?["contents"]?[0]?["text"]?.GetValue<string>().StartsWith("# FanControl fan curve best practices") == true);
    var missingRes = await Rpc("resources/read", new JsonObject { ["uri"] = "fancontrol://nope" });
    Check("resources/read unknown -> error", missingRes?["error"] is not null);
    var prompts = await Rpc("prompts/list");
    var promptNames = prompts?["result"]?["prompts"]?.AsArray().Select(p => p?["name"]?.GetValue<string>()).ToList() ?? [];
    Check("prompts/list", promptNames.Contains("tune_fan_curves") && promptNames.Contains("diagnose_fan_noise") && promptNames.Contains("review_fan_setup"), string.Join(", ", promptNames));
    var prompt = await Rpc("prompts/get", new JsonObject { ["name"] = "tune_fan_curves", ["arguments"] = new JsonObject { ["goal"] = "silent", ["focus"] = "CPU" } });
    var msgs = prompt?["result"]?["messages"]?.AsArray();
    Check("prompts/get embeds guide + task", msgs?.Count == 2 && msgs[0]?["content"]?["type"]?.GetValue<string>() == "resource"
                                            && msgs[1]?["content"]?["text"]?.GetValue<string>().Contains("Goal: silent. Focus: CPU.") == true);
    var promptMissingArg = await Rpc("prompts/get", new JsonObject { ["name"] = "diagnose_fan_noise" });
    Check("prompts/get missing required arg -> error", promptMissingArg?["error"] is not null);
    var guideTool = await Rpc("tools/call", new JsonObject { ["name"] = "get_fan_curve_guide", ["arguments"] = new JsonObject() });
    Check("get_fan_curve_guide returns plain markdown", guideTool?["result"]?["content"]?[0]?["text"]?.GetValue<string>().StartsWith("# FanControl") == true);

    if (remote is null) { AnalyzerTests(); WizardTests(); SaveConfigTests(); PlanApplyTests(); RestoreMatchingTests(); EngineTests.Run(Check); MeasurementKeyTests(); HiddenPickTests(); CurveStyleTests(); ListeningSafetyTests(); }

    if (remote is not null && args.Contains("--elicit")) await ElicitationTest();

    if (remote is not null)
    {
        var detect = await Call("detect_hardware");
        Check("detect_hardware", detect?["structuredContent"]?["cpu"]?["name"] is not null, detect?["structuredContent"]?["cpu"]?["name"]?.ToString() ?? "");
        var wizard = await Call("setup_wizard");
        Check("setup_wizard has 7 steps", wizard?["structuredContent"]?["steps"]?.AsArray().Count == 7);
        var plan = await Call("propose_baseline_config", new JsonObject { ["goal"] = "quiet_no_perf_loss" });
        Check("propose_baseline_config", plan?["structuredContent"]?["actions"]?.AsArray().Count > 0 && plan?["structuredContent"]?["planId"] is not null);
        var hw = await Call("list_hardware_sensors");
        Check("list_hardware_sensors", hw?["isError"]?.GetValue<bool>() == false);
    }

    if (remote is not null)
    {
        var analysis = await Call("analyze_fan_setup");
        Check("analyze_fan_setup", analysis?["isError"]?.GetValue<bool>() == false && analysis?["structuredContent"]?["summary"] is JsonObject);
    }

    if (remote is not null && write && args.SkipWhile(a => a != "--curve").Skip(1).FirstOrDefault() is { } curveName)
    {
        // Round trip on an existing curve: change response time + rewrite identical points, then restore.
        var curves = await Rpc("tools/call", new JsonObject { ["name"] = "list_fan_curves", ["arguments"] = new JsonObject() });
        var original = curves?["result"]?["structuredContent"]?["fanCurves"]?.AsArray().FirstOrDefault(c => c?["name"]?.GetValue<string>() == curveName)?["config"];
        var origRt = original?["hysteresisConfig"]?["responseTimeUp"]?.GetValue<int>() ?? 5;
        var origPoints = new JsonArray(original?["points"]?.AsArray().Select(p => (JsonNode)new JsonObject { ["temperature"] = p!["x"]!.GetValue<double>(), ["percent"] = p["y"]!.GetValue<double>() }).ToArray() ?? []);
        var changed = await Call("update_fan_curve", new JsonObject { ["name"] = curveName, ["response_time_up"] = origRt + 1, ["points"] = origPoints.DeepClone() });
        Check("update_fan_curve applies", changed?["structuredContent"]?["config"]?["hysteresisConfig"]?["responseTimeUp"]?.GetValue<int>() == origRt + 1);
        var restored = await Call("update_fan_curve", new JsonObject { ["name"] = curveName, ["response_time_up"] = origRt });
        Check("update_fan_curve restores", restored?["structuredContent"]?["config"]?["hysteresisConfig"]?["responseTimeUp"]?.GetValue<int>() == origRt);
        var badCurve = await Call("update_fan_curve", new JsonObject { ["name"] = curveName, ["points"] = new JsonArray(new JsonArray(40, 60), new JsonArray(60, 30)) });
        Check("update_fan_curve rejects decreasing curve", badCurve?["isError"]?.GetValue<bool>() == true);

        // Create -> use -> delete a temporary curve and smoothed sensor.
        var created = await Call("create_fan_curve", new JsonObject
        {
            ["name"] = "MCP Smoke Test", ["type"] = "graph", ["temperature_source"] = "/amdcpu/0/temperature/2",
            ["points"] = new JsonArray(new JsonArray(40, 30), new JsonArray(70, 60), new JsonArray(85, 100)), ["hysteresis_up"] = 2, ["response_time_up"] = 3,
        });
        Check("create_fan_curve", created?["structuredContent"]?["config"]?["points"]?.AsArray().Count == 3);
        var deleted = await Call("delete_fan_curve", new JsonObject { ["name"] = "MCP Smoke Test" });
        Check("delete_fan_curve", deleted?["structuredContent"]?["deleted"]?.GetValue<string>() == "MCP Smoke Test");

        var avg = await Call("create_time_average_sensor", new JsonObject { ["name"] = "MCP Smoke Avg", ["source"] = "/amdcpu/0/temperature/2", ["seconds"] = 7 });
        var avgId = avg?["structuredContent"]?["id"]?.GetValue<string>();
        Check("create_time_average_sensor", avgId is not null, avgId ?? "");
        await Task.Delay(2500);
        var temps = await Rpc("tools/call", new JsonObject { ["name"] = "list_temperatures", ["arguments"] = new JsonObject() });
        var avgNow = temps?["result"]?["structuredContent"]?["temperatures"]?.AsArray().FirstOrDefault(t => t?["id"]?.GetValue<string>() == avgId);
        Check("time average sensor has value + config", avgNow?["value"] is not null && avgNow?["config"]?["selectedTime"]?.GetValue<long>() == 7, avgNow?.ToJsonString() ?? "");
        if (avgId is not null)
        {
            var delAvg = await Call("delete_custom_sensor", new JsonObject { ["sensor"] = avgId });
            Check("delete_custom_sensor", delAvg?["isError"]?.GetValue<bool>() == false);
        }
    }

    if (remote is not null && write && args.SkipWhile(a => a != "--control").Skip(1).FirstOrDefault() is { } tuneControl)
    {
        var controls = await Rpc("tools/call", new JsonObject { ["name"] = "list_controls", ["arguments"] = new JsonObject() });
        var ctl = controls?["result"]?["structuredContent"]?["controls"]?.AsArray().FirstOrDefault(c => c?["id"]?.GetValue<string>() == tuneControl);
        var origDown = (int)(ctl?["stepDown"]?.GetValue<double>() ?? 8);
        var tuned = await Call("update_control_tuning", new JsonObject { ["control"] = tuneControl, ["step_down"] = Math.Max(1, origDown - 3) });
        Check("update_control_tuning applies", (int)(tuned?["structuredContent"]?["stepDown"]?.GetValue<double>() ?? -1) == Math.Max(1, origDown - 3));
        var back = await Call("update_control_tuning", new JsonObject { ["control"] = tuneControl, ["step_down"] = origDown });
        Check("update_control_tuning restores", (int)(back?["structuredContent"]?["stepDown"]?.GetValue<double>() ?? -1) == origDown);
    }

    if (write)
    {
        var v = await Call("set_virtual_sensor", new JsonObject { ["index"] = 1, ["value"] = 42.5 });
        Check("set_virtual_sensor", v?["structuredContent"]?["value"]?.GetValue<double>() == 42.5);
        var outOfRange = await Call("set_virtual_sensor", new JsonObject { ["index"] = 99, ["value"] = 1 });
        Check("set_virtual_sensor invalid index -> tool error", outOfRange?["isError"]?.GetValue<bool>() == true);
    }

    if (remote is not null && write && args.SkipWhile(a => a != "--control").Skip(1).FirstOrDefault() is { } control)
    {
        // Round-trip on one control: fixed speed, then back to automatic.
        var manual = await Call("set_fan_speed", new JsonObject { ["control"] = control, ["percent"] = 60 });
        Check("set_fan_speed", manual?["structuredContent"]?["manualControl"]?.GetValue<bool>() == true);
        await Task.Delay(3000);
        var after = await Call("list_controls");
        var auto = await Call("set_fan_automatic", new JsonObject { ["control"] = control });
        Check("set_fan_automatic", auto?["structuredContent"]?["manualControl"]?.GetValue<bool>() == false);
    }
}
catch (Exception e)
{
    Console.WriteLine("FAIL  exception: " + e);
    failures++;
}
finally
{
    plugin?.Close();
}

if (remote is null) await BindRetryTest();

Console.WriteLine(failures == 0 ? "\nALL PASSED" : $"\n{failures} FAILED");
return failures == 0 ? 0 : 1;

// Full elicitation round trip like Claude Code does it: session with form capability, tools/call answered as SSE,
// server asks via elicitation/create, client answers with a separate POST, final result arrives on the stream.
async Task ElicitationTest()
{
    using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    var backup = await Call("get_system_profile");

    var init = new HttpRequestMessage(HttpMethod.Post, url)
    {
        Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{"elicitation":{"form":{}}},"clientInfo":{"name":"elicit-test","version":"1"}}}""", Encoding.UTF8, "application/json"),
    };
    var initRes = await client.SendAsync(init);
    var session = initRes.Headers.TryGetValues("MCP-Session-Id", out var ids) ? ids.First() : null;
    Check("session id issued on initialize", session is not null, session ?? "");
    if (session is null) return;

    HttpRequestMessage Msg(string json) => new(HttpMethod.Post, url)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
        Headers = { { "MCP-Session-Id", session }, { "Accept", "application/json, text/event-stream" } },
    };

    var unknown = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, url)
    {
        Content = new StringContent("""{"jsonrpc":"2.0","id":2,"method":"ping"}""", Encoding.UTF8, "application/json"),
        Headers = { { "MCP-Session-Id", "does-not-exist" } },
    });
    Check("unknown session -> 404", (int)unknown.StatusCode == 404, ((int)unknown.StatusCode).ToString());

    var call = await client.SendAsync(Msg("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"setup_wizard_form","arguments":{"step":"goal"}}}"""), HttpCompletionOption.ResponseHeadersRead);
    Check("tools/call answered as SSE", call.Content.Headers.ContentType?.MediaType == "text/event-stream", call.Content.Headers.ContentType?.ToString() ?? "");
    using var sse = new StreamReader(await call.Content.ReadAsStreamAsync());

    async Task<JsonNode?> NextEvent()
    {
        string? line;
        while ((line = await sse.ReadLineAsync()) is not null)
            if (line.StartsWith("data: ", StringComparison.Ordinal)) return JsonNode.Parse(line[6..]);
        return null;
    }

    var ask = await NextEvent();
    var schema = ask?["params"]?["requestedSchema"]?["properties"]?.AsObject();
    Check("elicitation/create with goal form", ask?["method"]?.ToString() == "elicitation/create" && schema?.ContainsKey("goal_primary") == true,
        string.Join(", ", schema?.Select(p => p.Key) ?? []));
    var oneOf = schema?["goal_primary"]?["oneOf"]?.AsArray().Select(o => o?["const"]?.ToString()).ToList() ?? [];
    Check("goal options as oneOf", oneOf.Contains("quiet_no_perf_loss") && oneOf.Contains("max_performance"));

    var answer = new JsonObject
    {
        ["jsonrpc"] = "2.0", ["id"] = ask?["id"]?.DeepClone(),
        ["result"] = new JsonObject { ["action"] = "accept", ["content"] = new JsonObject { ["goal_primary"] = "balanced", ["goal_annoyances"] = new JsonArray("ramping") } },
    };
    var posted = await client.SendAsync(Msg(answer.ToJsonString()));
    Check("elicitation answer -> 202", (int)posted.StatusCode == 202, ((int)posted.StatusCode).ToString());

    var final = await NextEvent();
    var saved = final?["result"]?["structuredContent"]?["profile"]?["goal"];
    Check("form answers saved into profile", saved?["primary"]?.ToString() == "balanced" && saved?["annoyances"]?[0]?.ToString() == "ramping", final?.ToJsonString()[..Math.Min(200, final.ToJsonString().Length)] ?? "");

    // restore the user's profile as it was
    await Call("save_system_profile", new JsonObject { ["reset"] = true, ["patch"] = backup?["structuredContent"]?.DeepClone() ?? new JsonObject() });
}

// Hardware detection + baseline planning on data shaped like a real system (Ryzen 9600X, RTX 2070, 4 case fans, air cooler).
void WizardTests()
{
    var temps = JsonNode.Parse("""
        [
          {"id":"/amdcpu/0/temperature/2","name":"Core (Tctl/Tdie)","origin":"AMD Ryzen 5 9600X","value":72},
          {"id":"/gpu-amd/0/temperature/0","name":"GPU Core","origin":"AMD Radeon(TM) Graphics","value":44},
          {"id":"NVApiWrapper/0-TU106-A/sensor/0","name":"GPU","origin":"NVIDIA GeForce RTX 2070","value":69}
        ]
        """)!.AsArray();
    var fans = JsonNode.Parse("""
        [
          {"id":"/lpc/nct6799d/fan/0","name":"Fan #1","value":1064},{"id":"/lpc/nct6799d/fan/1","name":"CPU","value":1278},
          {"id":"/lpc/nct6799d/fan/2","name":"Front","value":1031},{"id":"/lpc/nct6799d/fan/3","name":"Fan #4","value":1065},
          {"id":"/lpc/nct6799d/fan/5","name":"Fan #6","value":1030},{"id":"/lpc/nct6799d/fan/4","name":"Fan #5","value":0},
          {"id":"NVApiWrapper/0-TU106-A/fan/0","name":"Fan 1 - NVIDIA GeForce RTX 2070","value":3040}
        ]
        """)!.AsArray();
    var controls = JsonNode.Parse("""
        [
          {"id":"/lpc/nct6799d/control/2","name":"Intake Front","originalName":"Fan #3","origin":"ASUS TUF GAMING B650-PLUS WIFI","pairedFanSensorId":"/lpc/nct6799d/fan/2","start":16,"stop":7,"enabled":true},
          {"id":"/lpc/nct6799d/control/5","name":"Intake Top","originalName":"Fan #6","origin":"ASUS TUF GAMING B650-PLUS WIFI","pairedFanSensorId":"/lpc/nct6799d/fan/5","start":16,"stop":7,"enabled":true},
          {"id":"/lpc/nct6799d/control/3","name":"Exhaust Top","originalName":"Fan #4","origin":"ASUS TUF GAMING B650-PLUS WIFI","pairedFanSensorId":"/lpc/nct6799d/fan/3","start":16,"stop":7,"enabled":true},
          {"id":"/lpc/nct6799d/control/0","name":"Exhaust Back","originalName":"Fan #1","origin":"ASUS TUF GAMING B650-PLUS WIFI","pairedFanSensorId":"/lpc/nct6799d/fan/0","start":16,"stop":7,"enabled":true},
          {"id":"/lpc/nct6799d/control/1","name":"CPU","originalName":"Fan #2","origin":"ASUS TUF GAMING B650-PLUS WIFI","pairedFanSensorId":"/lpc/nct6799d/fan/1","start":0,"stop":0,"enabled":true},
          {"id":"/lpc/nct6799d/control/4","name":"Fan #5","originalName":"Fan #5","origin":"ASUS TUF GAMING B650-PLUS WIFI","pairedFanSensorId":"/lpc/nct6799d/fan/4","enabled":false},
          {"id":"NVApiWrapper/0-TU106-A/control/0","name":"Control 1 - NVIDIA GeForce RTX 2070","originalName":"Control 1 - NVIDIA GeForce RTX 2070","origin":"NVIDIA GeForce RTX 2070","start":32,"stop":32,"enabled":true}
        ]
        """)!.AsArray();

    var detection = FanControl.MCP.Wizard.HardwareDetector.Detect(temps, fans, controls, [], ["explorer", "MSIAfterburner"]);
    Check("detect: CPU name", detection["cpu"]?["name"]?.ToString() == "AMD Ryzen 5 9600X");
    Check("detect: CPU family limits", detection["cpu"]?["limits"]?["family"]?.ToString() == "AMD Ryzen 7000/9000");
    var dgpu = detection["gpus"]!.AsArray()[0];
    Check("detect: discrete GPU first", dgpu?["name"]?.ToString() == "NVIDIA GeForce RTX 2070" && dgpu?["vendor"]?.ToString() == "nvidia", dgpu?["name"]?.ToString() ?? "");
    Check("detect: iGPU marked integrated", detection["gpus"]!.AsArray().Any(g => g?["integrated"]?.GetValue<bool>() == true));
    Check("detect: empty header", detection["controls"]!.AsArray().Any(c => c?["controlId"]?.ToString() == "/lpc/nct6799d/control/4" && c?["connected"]?.GetValue<bool?>() == false));
    Check("detect: Afterburner conflict", detection["fanSoftwareRunning"]!.AsArray().Any(s => s?["product"]?.ToString() == "MSI Afterburner"));

    var empty = new JsonObject();
    var state = FanControl.MCP.Wizard.SetupWizard.State(empty, detection);
    Check("wizard: starts at goal", state["nextStep"]?.ToString() == "goal");
    var fanRows = state["steps"]!.AsArray().First(s => s?["id"]?.ToString() == "fans")!["questions"]![0]!["rows"]!.AsArray();
    Check("wizard: fan rows prefilled", fanRows.Any(r => r?["prefill"]?["position"]?.ToString() == "rear" && r?["prefill"]?["direction"]?.ToString() == "exhaust"),
        string.Join("; ", fanRows.Select(r => $"{r?["name"]}={r?["prefill"]?["position"]}/{r?["prefill"]?["direction"]}")));

    var profile = JsonNode.Parse("""
        {"goal":{"primary":"quiet_no_perf_loss"},"environment":{"ambientC":22},"cpu":{"cooler":{"type":"air"}},
         "fans":[
           {"controlId":"/lpc/nct6799d/control/2","position":"front","direction":"intake","count":1},
           {"controlId":"/lpc/nct6799d/control/5","position":"top_front","direction":"intake"},
           {"controlId":"/lpc/nct6799d/control/3","position":"top_rear","direction":"exhaust"},
           {"controlId":"/lpc/nct6799d/control/0","position":"rear","direction":"exhaust"},
           {"controlId":"/lpc/nct6799d/control/1","position":"cpu_cooler","direction":"internal"},
           {"controlId":"NVApiWrapper/0-TU106-A/control/0","position":"gpu","direction":"internal"}]}
        """)!.AsObject();
    var plan = FanControl.MCP.Wizard.BaselinePlanner.Plan(profile, detection);
    var acts = plan["actions"]!.AsArray().OfType<JsonObject>().ToList();
    string Names(string type) => string.Join(",", acts.Where(a => a["type"]?.ToString() == type).Select(a => a["name"] ?? a["controlName"]));
    Check("plan: curves CPU/GPU/Case", Names("upsert_curve") == "MCP CPU,MCP GPU,MCP Case", Names("upsert_curve"));
    Check("plan: 6 assignments, empty header skipped", acts.Count(a => a["type"]?.ToString() == "assign") == 6 && acts.All(a => a["controlId"]?.ToString() != "/lpc/nct6799d/control/4"));
    Check("plan: exhausts -5 % for positive pressure", acts.Where(a => a["type"]?.ToString() == "assign" && a["controlName"]?.ToString()?.StartsWith("Exhaust") == true).All(a => a["offset"]?.GetValue<int>() == -5));
    Check("plan: no false short-circuit warning for top-front intake", !plan["warnings"]!.AsArray().Any(w => w!.ToString().Contains("short circuit", StringComparison.OrdinalIgnoreCase)));
    var gpuPts = acts.First(a => a["name"]?.ToString() == "MCP GPU")["points"]!.AsArray().Select(p => (T: p![0]!.GetValue<double>(), P: p[1]!.GetValue<double>())).ToList();
    Check("plan: GPU 100 % by 84 °C, floor ≥ 30 %", gpuPts[^1] == (84, 100) && gpuPts.Min(p => p.P) >= 30, string.Join(" ", gpuPts));
    var cpuPts = acts.First(a => a["name"]?.ToString() == "MCP CPU")["points"]!.AsArray().Select(p => (T: p![0]!.GetValue<double>(), P: p[1]!.GetValue<double>())).ToList();
    Check("plan: CPU curve monotonic, 100 % by 90 °C", cpuPts.Zip(cpuPts.Skip(1)).All(z => z.First.T < z.Second.T && z.First.P <= z.Second.P) && cpuPts[^1] == (90, 100), string.Join(" ", cpuPts));
    Check("plan: warns about Afterburner", plan["warnings"]!.AsArray().Any(w => w!.ToString().Contains("Afterburner")));

    // Liquid-cooled variant: pump fixed, radiator on liquid temperature.
    var aioProfile = profile.DeepClone().AsObject();
    aioProfile["cpu"] = JsonNode.Parse("""{"cooler":{"type":"aio","model":"Arctic Liquid Freezer III 360","radiatorPosition":"bottom"}}""");
    aioProfile["fans"] = JsonNode.Parse("""[{"controlId":"/lpc/nct6799d/control/1","position":"pump"},{"controlId":"/lpc/nct6799d/control/2","position":"radiator","direction":"intake"}]""");
    var liquidTemps = temps.DeepClone().AsArray();
    liquidTemps.Add(JsonNode.Parse("""{"id":"/aio/liquid","name":"Liquid Temperature","origin":"AIO","value":31}"""));
    var aioPlan = FanControl.MCP.Wizard.BaselinePlanner.Plan(aioProfile, FanControl.MCP.Wizard.HardwareDetector.Detect(liquidTemps, fans, controls, [], []));
    var aioActs = aioPlan["actions"]!.AsArray().OfType<JsonObject>().ToList();
    Check("plan AIO: Arctic pump at 100 %", aioActs.Any(a => a["name"]?.ToString() == "MCP Pump" && a["percent"]?.GetValue<int>() == 100));
    Check("plan AIO: radiator on liquid sensor", aioActs.Any(a => a["name"]?.ToString() == "MCP Radiator" && a["source"]?.ToString() == "/aio/liquid"));
    Check("plan AIO: bottom radiator warning", aioPlan["warnings"]!.AsArray().Any(w => w!.ToString().Contains("Bottom-mounted radiator")));

    // German: every user-facing text of the wizard and the plan must be translated.
    var deState = FanControl.MCP.Wizard.SetupWizard.State(profile, detection, "de");
    var untranslated = new List<string>();
    void Collect(JsonNode? n)
    {
        if (n is JsonObject o)
        {
            foreach (var (k, v) in o)
            {
                if (k is "title" or "why" or "prompt" or "label" or "hint" && v is JsonValue sv && sv.TryGetValue<string>(out var s)
                    && FanControl.MCP.Wizard.Loc.T("de", s) == s && System.Text.RegularExpressions.Regex.IsMatch(s, @"\b(the|and|your|you|of|for|with|is|are|Which|What|How|Where|Does)\b"))
                    untranslated.Add(s);
                else Collect(v);
            }
        }
        else if (n is JsonArray a) foreach (var i in a) Collect(i);
    }
    Collect(deState["steps"]);
    Check("German wizard fully translated", untranslated.Count == 0, string.Join(" | ", untranslated.Take(5)));
    Check("German step title", deState["steps"]![0]!["title"]!.ToString() == "Ziel" && deState["language"]?.ToString() == "de");
    var dePlan = FanControl.MCP.Wizard.BaselinePlanner.Plan(profile, detection, null, "de");
    var englishLines = dePlan["summary"]!.AsArray().Concat(dePlan["warnings"]!.AsArray()).Select(x => x!.ToString())
        .Where(x => System.Text.RegularExpressions.Regex.IsMatch(x, @"\b(the|and|follow|floor|fans)\b")).ToList();
    Check("German plan texts", englishLines.Count == 0 && dePlan["goalLabel"]?.ToString() == "Am leisesten ohne Leistungsverlust", string.Join(" | ", englishLines.Take(3)));
    var enState = FanControl.MCP.Wizard.SetupWizard.State(profile, detection);
    Check("English stays default", enState["steps"]![0]!["title"]!.ToString() == "Goal");

    // Profile merge: fans merged by controlId.
    var merged = FanControl.MCP.Wizard.SystemProfile.MergePatch(profile, JsonNode.Parse("""{"fans":[{"controlId":"/lpc/nct6799d/control/2","sizeMm":140}],"goal":{"notes":"x"}}"""));
    var front = merged["fans"]!.AsArray().First(f => f?["controlId"]?.ToString() == "/lpc/nct6799d/control/2");
    Check("profile merge keeps fields", front?["position"]?.ToString() == "front" && front?["sizeMm"]?.GetValue<int>() == 140 && merged["fans"]!.AsArray().Count == 6 && merged["goal"]?["primary"] is not null);
}

// Rule checks of the setup analyzer on a synthetic, deliberately bad setup.
void AnalyzerTests()
{
    var temps = JsonNode.Parse("""
        [
          {"id":"/amdcpu/0/temperature/2","name":"Core (Tctl/Tdie)","origin":"AMD Ryzen 5 9600X","type":"Temperature","value":94},
          {"id":"/aio/liquid","name":"Liquid","origin":"AIO","type":"Temperature","value":32},
          {"id":"Time/CPU Avg.","name":"CPU Avg.","customSensorType":"TimeAverage","value":70,"config":{"selectedTempSource":"/amdcpu/0/temperature/2","selectedTime":5}}
        ]
        """)!.AsArray();
    var curves = JsonNode.Parse("""
        [
          {"name":"CPU raw","type":"GraphFanCurve","currentOutput":50,"config":{"points":[{"x":40,"y":0},{"x":95,"y":90}],"selectedTempSource":"/amdcpu/0/temperature/2","hysteresisConfig":{"hysteresisValueUp":0,"hysteresisValueDown":0,"responseTimeUp":0,"responseTimeDown":0,"ignoreHysteresisAtLimits":true}}},
          {"name":"Smooth","type":"GraphFanCurve","currentOutput":40,"config":{"points":[{"x":40,"y":30},{"x":60,"y":20},{"x":85,"y":100}],"selectedTempSource":"Time/CPU Avg.","hysteresisConfig":{"hysteresisValueUp":2,"hysteresisValueDown":2,"responseTimeUp":3,"responseTimeDown":5,"ignoreHysteresisAtLimits":true}}},
          {"name":"Unused","type":"FlatFanCurve","config":{"percent":50}},
          {"name":"Auto floor","type":"AutoFanCurve","currentOutput":30,"config":{"selectedTempSource":"Time/CPU Avg.","step":2,"deadband":5,"selectedResponseTime":5,"minFanSpeed":30,"maxFanSpeed":100,"loadTemperature":70,"idleTemperature":35}},
          {"name":"Auto zero","type":"AutoFanCurve","currentOutput":0,"config":{"selectedTempSource":"Time/CPU Avg.","step":2,"deadband":5,"selectedResponseTime":5,"minFanSpeed":0,"maxFanSpeed":100,"loadTemperature":70,"idleTemperature":35}},
          {"name":"Trigger floor","type":"TriggerFanCurve","currentOutput":35,"config":{"selectedTempSource":"Time/CPU Avg.","idleFanSpeed":35,"loadFanSpeed":100,"idleTemperature":50,"loadTemperature":65}},
          {"name":"Trigger no source","type":"TriggerFanCurve","config":{"idleFanSpeed":35,"loadFanSpeed":100,"idleTemperature":50,"loadTemperature":65}},
          {"name":"Gone source","type":"GraphFanCurve","config":{"points":[{"x":30,"y":30},{"x":80,"y":100}],"selectedTempSource":"/does/not/exist","hysteresisConfig":{"hysteresisValueUp":2,"hysteresisValueDown":2,"responseTimeUp":3,"responseTimeDown":3,"ignoreHysteresisAtLimits":true}}}
        ]
        """)!.AsArray();
    var controls = JsonNode.Parse("""
        [
          {"id":"c/cpu","name":"CPU","enabled":true,"manualControl":false,"fanCurve":"CPU raw","pairedFanSensorId":"f/1","stepUp":8,"stepDown":8,"start":16,"stop":7,"minimumPercent":0},
          {"id":"c/pump","name":"AIO Pump","enabled":true,"manualControl":true,"manualPercent":20,"fanCurve":"Smooth","pairedFanSensorId":"f/2","stepUp":8,"stepDown":8,"start":0,"stop":0},
          {"id":"c/rad","name":"Radiator Top","enabled":true,"manualControl":false,"fanCurve":"Smooth","pairedFanSensorId":"f/3","stepUp":5,"stepDown":20,"start":20,"stop":25},
          {"id":"c/case","name":"Intake Front","enabled":true,"manualControl":false,"fanCurve":"Gone source","stepUp":8,"stepDown":4,"start":10,"stop":5},
          {"id":"c/cpu2","name":"CPU Fan 2","enabled":true,"manualControl":false,"fanCurve":"Auto floor","pairedFanSensorId":"f/5","stepUp":8,"stepDown":4,"start":0,"stop":0,"minimumPercent":0},
          {"id":"c/rad2","name":"Radiator Bottom","enabled":true,"manualControl":false,"fanCurve":"Auto zero","pairedFanSensorId":"f/6","stepUp":8,"stepDown":4,"start":0,"stop":0,"minimumPercent":0},
          {"id":"c/cpu3","name":"CPU Fan 3","enabled":true,"manualControl":false,"fanCurve":"Trigger floor","pairedFanSensorId":"f/7","stepUp":8,"stepDown":4,"start":0,"stop":0,"minimumPercent":0}
        ]
        """)!.AsArray();

    var result = FanControl.MCP.SetupAnalyzer.Analyze(temps, controls, curves);
    var codes = result["findings"]!.AsArray().Select(f => $"{f!["code"]}@{f["target"]}").ToList();
    bool HasCode(string code, string target) => codes.Contains($"{code}@{target}");

    Check("analyzer: CPU temp high", HasCode("TEMP_HIGH", "Core (Tctl/Tdie)"));
    Check("analyzer: zero rpm on CPU fan", HasCode("ZERO_RPM_CRITICAL", "control 'CPU'"));
    Check("analyzer: CPU curve never 100 %", HasCode("CURVE_NO_FULL_SPEED", "curve 'CPU raw'"));
    Check("analyzer: raw CPU source spiky", HasCode("CURVE_SPIKY_SOURCE", "curve 'CPU raw'"));
    Check("analyzer: curve too low now", HasCode("CURVE_TOO_LOW_NOW", "curve 'CPU raw'"));
    Check("analyzer: smoothed source not flagged", !HasCode("CURVE_SPIKY_SOURCE", "curve 'Smooth'"));
    Check("analyzer: non-monotonic", HasCode("CURVE_NON_MONOTONIC", "curve 'Smooth'"));
    Check("analyzer: manual pump low", HasCode("MANUAL_LOW", "control 'AIO Pump'"));
    Check("analyzer: radiator on CPU", HasCode("RADIATOR_ON_CPU", "control 'Radiator Top'"));
    Check("analyzer: floor below stop", HasCode("BELOW_STOP", "control 'Radiator Top'"));
    Check("analyzer: step down faster", HasCode("STEP_DOWN_FASTER", "control 'Radiator Top'"));
    Check("analyzer: missing source", HasCode("SOURCE_MISSING", "curve 'Gone source'"));
    Check("analyzer: not paired", HasCode("NOT_PAIRED", "control 'Intake Front'"));
    Check("analyzer: unused curve", HasCode("CURVE_UNUSED", "curve 'Unused'"));
    Check("analyzer: auto curve floor respected", !HasCode("ZERO_RPM_CRITICAL", "control 'CPU Fan 2'"));
    Check("analyzer: auto curve at 0 % flagged", HasCode("ZERO_RPM_CRITICAL", "control 'Radiator Bottom'"));
    Check("analyzer: trigger curve floor respected", !HasCode("ZERO_RPM_CRITICAL", "control 'CPU Fan 3'"));
    Check("analyzer: trigger curve without source", HasCode("SOURCE_NONE", "curve 'Trigger no source'"));
    Check("analyzer: critical first", result["findings"]![0]!["severity"]!.GetValue<string>() == "critical");
    if (failures > 0) Console.WriteLine(string.Join("\n", codes));
}

// Restore points must survive FanControl rebuilding its objects (config load / "discard changes"):
// snapshot entries are matched to live objects by key, not by reference.
void RestoreMatchingTests()
{
    var oldA = new Keyed("Time/CPU avg"); var oldB = new Keyed("Radiator");
    var rebuiltA = new Keyed("Time/CPU avg"); var rebuiltB = new Keyed("radiator"); var other = new Keyed("GPU");
    Func<object?, string?> key = o => (o as Keyed)?.Key;

    var live = new List<object> { rebuiltA, rebuiltB, other };
    Check("restore: rebuilt object found by key", ReferenceEquals(FanControl.MCP.Engine.EngineBridge.FindLive(live, oldA, "Time/CPU avg", key), rebuiltA));
    Check("restore: key match ignores case", ReferenceEquals(FanControl.MCP.Engine.EngineBridge.FindLive(live, oldB, "Radiator", key), rebuiltB));
    var liveWithOld = new List<object> { rebuiltA, oldA };
    Check("restore: same reference preferred", ReferenceEquals(FanControl.MCP.Engine.EngineBridge.FindLive(liveWithOld, oldA, "Time/CPU avg", key), oldA));
    Check("restore: missing object -> null (recreate)", FanControl.MCP.Engine.EngineBridge.FindLive([other], oldA, "Time/CPU avg", key) is null);

    Check("restore: curve kind from class name", FanControl.MCP.Engine.EngineBridge.TryParseKind<TestKind>(new GraphFanCurve(), "FanCurve", out var k1) && k1 == TestKind.Graph);
    Check("restore: sensor kind from class name", FanControl.MCP.Engine.EngineBridge.TryParseKind<TestKind>(new TimeAverageSensor(), "Sensor", out var k2) && k2 == TestKind.TimeAverage);
    Check("restore: unknown kind rejected", !FanControl.MCP.Engine.EngineBridge.TryParseKind<TestKind>(new Keyed("x"), "Sensor", out _));
}

// The measurement records every fan (hidden headers included) and the temperatures fan curves read, e.g. DIMM sensors.
void MeasurementKeyTests()
{
    var curves = JsonNode.Parse("""
        [
          {"name":"CPU","type":"GraphFanCurve","config":{"selectedTempSource":"/amdcpu/0/temperature/2"}},
          {"name":"RAM","type":"GraphFanCurve","config":{"selectedTempSource":"/memory/dimm/1/temperature/0"}},
          {"name":"RAM again","type":"LinearFanCurve","config":{"selectedTempSource":{"identifier":"/MEMORY/dimm/1/temperature/0"}}},
          {"name":"RAM B","type":"GraphFanCurve","config":{"selectedTempSource":{"identifier":"/memory/dimm/3/temperature/0"}}},
          {"name":"Mix","type":"MixFanCurve","config":{"selectedFanCurves":["CPU","RAM"]}},
          {"name":"Flat","type":"FlatFanCurve","config":{"percent":40}}
        ]
        """)!.AsArray();
    var src = FanControl.MCP.Wizard.MeasurementRecorder.CurveSources(curves);
    Check("measurement: curve sources, once each, in order",
        src.SequenceEqual(["/amdcpu/0/temperature/2", "/memory/dimm/1/temperature/0", "/memory/dimm/3/temperature/0"]), string.Join(", ", src));

    var all = JsonNode.Parse("""
        [{"id":"/lpc/a/fan/0","name":"CPU Front"},{"id":"/lpc/b/fan/0","name":"System Fan #5 / Pump"},{"id":"/LPC/A/FAN/0","name":"dup"}]
        """)!.AsArray();
    var fans = FanControl.MCP.Wizard.MeasurementRecorder.AddMissingFans([("/lpc/a/fan/0", "CPU Front")], all);
    Check("measurement: hidden-header fan added, detected one kept", fans.Count == 2 && fans[1] == ("/lpc/b/fan/0", "System Fan #5 / Pump"));

    var named = FanControl.MCP.Wizard.MeasurementRecorder.Named([("a", "Temperature"), ("b", "Temperature"), ("c", "DIMM #1")]);
    Check("measurement: duplicate names get their id", named[1].Name == "Temperature (b)" && named[0].Name == "Temperature" && named[2].Name == "DIMM #1");
}

// set_hidden finds items by id first, else by a unique name; a control and its fan sensor often share a name.
void HiddenPickTests()
{
    IReadOnlyList<(string Kind, string Id, IReadOnlyList<string> Names)> items =
    [
        ("control", "/lpc/b/control/0", ["System Fan #5 / Pump"]),
        ("fan", "/lpc/b/fan/0", ["System Fan #5 / Pump"]),
        ("temperature", "/memory/dimm/1/temperature/0", ["DIMM #1"]),
        ("curve", "RAM", ["RAM"]),
    ];
    int Pick(string r, string? k = null) => FanControl.MCP.Engine.EngineBridge.PickItem(items, r, k);
    bool Throws(string r, string? k, string text)
    {
        try { Pick(r, k); return false; } catch (FanControl.MCP.Mcp.ToolException e) { return e.Message.Contains(text); }
    }
    Check("hidden: id wins", Pick("/LPC/B/FAN/0") == 1);
    Check("hidden: unique name", Pick("dimm #1") == 2 && Pick("RAM") == 3);
    Check("hidden: shared name needs id or kind", Throws("System Fan #5 / Pump", null, "/lpc/b/control/0") && Pick("System Fan #5 / Pump", "fan") == 1);
    Check("hidden: unknown item and kind refused", Throws("nope", null, "No control") && Throws("RAM", "pump", "'kind' must be"));
}

// FanControl refreshes plugins by closing them and loading again. A closed instance must free the port at once, and a
// failed bind (port still taken, e.g. by another process) must be retried from Update() until it succeeds.
async Task BindRetryTest()
{
    // A port of its own, so a smoke test running in parallel on 48699 cannot answer for this one.
    var free = new TcpListener(IPAddress.Loopback, 0);
    free.Start();
    var port = ((IPEndPoint)free.LocalEndpoint).Port;
    free.Stop();
    var settingsPath = Path.Combine(AppContext.BaseDirectory, "FanControl.MCP.json");
    var savedSettings = File.ReadAllText(settingsPath);
    File.WriteAllText(settingsPath, $$"""{ "port": {{port}}, "virtualSensorCount": 2 }""");
    try { await BindRetryOn(port); }
    finally { File.WriteAllText(settingsPath, savedSettings); }
}

async Task BindRetryOn(int port)
{
    var root = $"http://127.0.0.1:{port}/";
    using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
    async Task<bool> Serves()
    {
        try { return (await (await probe.GetAsync(root)).Content.ReadAsStringAsync()).StartsWith("FanControl MCP server"); }
        catch { return false; }
    }

    var first = new McpPlugin();
    first.Initialize();
    first.Load(new Container());
    var kept = await Serves(); // leaves a keep-alive connection open, like a connected client
    first.Close();
    var second = new McpPlugin();
    second.Initialize();
    second.Load(new Container());
    Check("refresh: next instance binds right after Close, client connected", kept && await Serves());
    second.Close();

    var blocker = new TcpListener(IPAddress.Loopback, port);
    blocker.Server.ExclusiveAddressUse = true;
    blocker.Start();
    var retry = new McpPlugin();
    try
    {
        retry.Initialize();
        retry.Load(new Container());
        retry.Update();
        Check("bind retry: port taken, not serving", !await Serves());
        blocker.Stop();
        var served = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!served && sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            retry.Update();
            served = await Serves();
            if (!served) await Task.Delay(100);
        }
        Check("bind retry: serves once the port is free", served, $"{sw.Elapsed.TotalSeconds:0.0} s");
        retry.Close();
        retry.Update();
        Check("bind retry: Update after Close does not start the server again", !await Serves());
    }
    finally
    {
        retry.Close();
        blocker.Stop();
    }
}

// save_config in service mode, on a config FanControl 286 saved this way: rename_item on two temperature sensors, then
// save_config, left only __VERSION__ and FanControl, so FanControl lost its sensor settings (GPU library off, NVIDIA off)
// and its window settings. FanControl's own ApplicationState is set up as its service sets it up: the engine registers
// the "FanControl" section and nothing registers "Sensors" or "MainWindow", which belong to the desktop app.
void SaveConfigTests()
{
    var dir = Directory.CreateTempSubdirectory("fcmcp-save-").FullName;
    try
    {
        var path = Path.Combine(dir, "userConfig_final.json");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "service-mode-config.json"), path);
        var before = JsonNode.Parse(File.ReadAllText(path))!.AsObject();

        var state = new FanControl.Domain.ApplicationState("userConfig.json", new Newtonsoft.Json.JsonSerializerSettings { Formatting = Newtonsoft.Json.Formatting.Indented }, new NullLogger(), "287");
        Check("save_config: config folder", state.ChangeConfigFolder(dir));
        var engine = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(path))["FanControl"]!;
        using var registration = state.RegisterToConfig("FanControl", () => engine);
        Check("save_config: config loads", state.Load("userConfig_final.json") && state.CurrentConfigFileName == "userConfig_final.json");
        engine["TemperatureSensors"]![0]!["NickName"] = "NVMe M2A_CPU";
        engine["TemperatureSensors"]![1]!["NickName"] = "NVMe M2D_SB";

        Check("save_config: saved", FanControl.MCP.Engine.EngineBridge.SaveEngineSection(state));
        var after = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Check("save_config: keeps Sensors", JsonNode.DeepEquals(after["Sensors"], before["Sensors"]), after["Sensors"]?.ToJsonString() ?? "missing");
        Check("save_config: keeps MainWindow", JsonNode.DeepEquals(after["MainWindow"], before["MainWindow"]), after["MainWindow"]?.ToJsonString() ?? "missing");
        Check("save_config: keeps __VERSION__", after["__VERSION__"]?.ToString() == "287");
        var names = after["FanControl"]?["TemperatureSensors"]?.AsArray().Select(s => s?["NickName"]?.ToString()).ToList() ?? [];
        Check("save_config: writes the engine's section", names.SequenceEqual(["NVMe M2A_CPU", "NVMe M2D_SB"]) && JsonNode.DeepEquals(after["FanControl"]?["FanCurves"], before["FanControl"]?["FanCurves"]), string.Join(", ", names));
        // SavePartialConfig(key, fileName) would store the file name as the section's value (FanControl 286-288):
        // the section must stay an object and no other file may appear.
        Check("save_config: section stays an object, same file", after["FanControl"] is JsonObject && Directory.GetFiles(dir).Length == 1,
            string.Join(", ", Directory.GetFiles(dir).Select(Path.GetFileName)));
    }
    finally
    {
        Directory.Delete(dir, recursive: true);
    }

    // No config file yet (fresh install, or the file was deleted): FanControl writes every registered section,
    // which is the engine's, so the save still produces a loadable config.
    dir = Directory.CreateTempSubdirectory("fcmcp-save-new-").FullName;
    try
    {
        var state = new FanControl.Domain.ApplicationState("userConfig.json", new Newtonsoft.Json.JsonSerializerSettings { Formatting = Newtonsoft.Json.Formatting.Indented }, new NullLogger(), "287");
        Check("save_config (no file): config folder", state.ChangeConfigFolder(dir));
        var engine = new Newtonsoft.Json.Linq.JObject { ["Controls"] = new Newtonsoft.Json.Linq.JArray(), ["FanCurves"] = new Newtonsoft.Json.Linq.JArray() };
        using var registration = state.RegisterToConfig("FanControl", () => engine);
        Check("save_config (no file): saved", FanControl.MCP.Engine.EngineBridge.SaveEngineSection(state));
        var path = Path.Combine(dir, state.CurrentConfigFileName);
        var after = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path))?.AsObject() : null;
        Check("save_config (no file): writes the engine's section", after?["FanControl"] is JsonObject && after["__VERSION__"]?.ToString() == "287",
            after?.ToJsonString() ?? $"{state.CurrentConfigFileName} missing");
    }
    finally
    {
        Directory.Delete(dir, recursive: true);
    }
}

// Curve style (stepped/smooth), run-on and listening-test thresholds (issue #4, finding 5).
void CurveStyleTests()
{
    JsonObject Merge(JsonObject target, JsonNode? patch) => FanControl.MCP.Wizard.SystemProfile.MergePatch(target, patch).AsObject();
    // Thresholds from ratings: barely up to 45, acceptable up to 60, loud from 75.
    var th = FanControl.MCP.Wizard.ListeningTest.Thresholds([(30, "barely_audible"), (45, "barely_audible"), (60, "acceptable"), (75, "loud"), (90, "loud")]);
    Check("listening: thresholds", th["barelyAudible"]?.GetValue<double>() == 45 && th["acceptable"]?.GetValue<double>() == 60 && th["loud"]?.GetValue<double>() == 75, th.ToJsonString());
    var th2 = FanControl.MCP.Wizard.ListeningTest.Thresholds([(40, "acceptable"), (30, "barely_audible"), (50, "barely_audible")]);
    Check("listening: barely stops at first louder rating, no loud", th2["barelyAudible"]?.GetValue<double>() == 30 && th2["acceptable"]?.GetValue<double>() == 50 && th2["loud"] is null, th2.ToJsonString());
    var th3 = FanControl.MCP.Wizard.ListeningTest.Thresholds([(30, "loud")]);
    Check("listening: loud at first step", th3["loud"]?.GetValue<double>() == 30 && th3["acceptable"] is null, th3.ToJsonString());

    // Speed plan: never below stop + 5, pumps ≥ 60 %, warm component fans never below their current curve output.
    var sp = FanControl.MCP.Wizard.ListeningTest.PlanSpeeds(null, 28, "front", false, 0);
    Check("listening: speeds above stop + 5", sp.SequenceEqual([33, 45, 60, 75, 90]), string.Join(",", sp));
    var pump = FanControl.MCP.Wizard.ListeningTest.PlanSpeeds(null, 20, "pump", false, 0);
    Check("listening: pump never below 60 %", pump.Min() == 60, string.Join(",", pump));
    var hotCpu = FanControl.MCP.Wizard.ListeningTest.PlanSpeeds(null, 20, "cpu_cooler", true, 52);
    Check("listening: warm CPU fan not below current curve", hotCpu.Min() == 52, string.Join(",", hotCpu));
    var coolCpu = FanControl.MCP.Wizard.ListeningTest.PlanSpeeds(null, 20, "cpu_cooler", false, 52);
    Check("listening: cool CPU fan may go lower", coolCpu.Min() == 30, string.Join(",", coolCpu));
    var warmCase = FanControl.MCP.Wizard.ListeningTest.PlanSpeeds(null, 20, "front", true, 52);
    Check("listening: case fans ignore component warmth", warmCase.Min() == 30, string.Join(",", warmCase));

    // Steps(): plateaus, same end points, monotonic.
    var stepped = FanControl.MCP.Wizard.CurveStyle.Steps([(50, 30), (60, 40), (70, 60), (84, 100)]);
    Check("stepped: plateaus with jumps at midpoints", stepped.SequenceEqual([(50.0, 30.0), (55, 30), (56, 40), (65, 40), (66, 60), (77, 60), (78, 100), (84, 100)]), string.Join(" ", stepped));

    // Planner with the options, on a small synthetic system (Ryzen 7000 + RTX: N 85/80, F 92/84).
    var temps = JsonNode.Parse("""
        [{"id":"/amdcpu/0/temperature/2","name":"Core (Tctl/Tdie)","origin":"AMD Ryzen 5 9600X","value":60},
         {"id":"NVApiWrapper/0-TU106-A/sensor/0","name":"GPU","origin":"NVIDIA GeForce RTX 2070","value":50}]
        """)!.AsArray();
    var fans = JsonNode.Parse("""[{"id":"/lpc/nct6799d/fan/0","name":"Fan #1","value":900},{"id":"/lpc/nct6799d/fan/1","name":"Fan #2","value":800}]""")!.AsArray();
    var controls = JsonNode.Parse("""
        [{"id":"/lpc/nct6799d/control/0","name":"Front","originalName":"Fan #1","origin":"Board","pairedFanSensorId":"/lpc/nct6799d/fan/0","start":20,"stop":15,"enabled":true},
         {"id":"/lpc/nct6799d/control/1","name":"CPU","originalName":"Fan #2","origin":"Board","pairedFanSensorId":"/lpc/nct6799d/fan/1","start":20,"stop":15,"enabled":true},
         {"id":"NVApiWrapper/0-TU106-A/control/0","name":"Control 1 - NVIDIA GeForce RTX 2070","originalName":"Control 1","origin":"NVIDIA GeForce RTX 2070","start":30,"stop":30,"enabled":true}]
        """)!.AsArray();
    var detection = FanControl.MCP.Wizard.HardwareDetector.Detect(temps, fans, controls, [], []);
    var profile = JsonNode.Parse("""
        {"goal":{"primary":"quiet_no_perf_loss"},"environment":{"ambientC":22},"cpu":{"cooler":{"type":"air"}},
         "fans":[{"controlId":"/lpc/nct6799d/control/0","position":"front","direction":"intake"},
                 {"controlId":"/lpc/nct6799d/control/1","position":"cpu_cooler","direction":"internal"},
                 {"controlId":"NVApiWrapper/0-TU106-A/control/0","position":"gpu","direction":"internal"}]}
        """)!.AsObject();
    List<(double T, double P)> Pts(JsonObject plan, string curve) => plan["actions"]!.AsArray().OfType<JsonObject>().First(a => a["name"]?.ToString() == curve)["points"]!.AsArray()
        .Select(p => (p![0]!.GetValue<double>(), p[1]!.GetValue<double>())).ToList();
    JsonObject Curve(JsonObject plan, string curve) => plan["actions"]!.AsArray().OfType<JsonObject>().First(a => a["name"]?.ToString() == curve);
    bool Monotonic(List<(double T, double P)> p) => p.Zip(p.Skip(1)).All(z => z.First.T < z.Second.T && z.First.P <= z.Second.P);

    var smooth = FanControl.MCP.Wizard.BaselinePlanner.Plan(profile, detection);
    var smoothCpu = Pts(smooth, "MCP CPU");

    var steppedProfile = Merge(profile, JsonNode.Parse("""{"goal":{"curveStyle":"stepped","runOn":"long"}}"""));
    var sPlan = FanControl.MCP.Wizard.BaselinePlanner.Plan(steppedProfile, detection);
    var sCpu = Pts(sPlan, "MCP CPU");
    var sCpuCurve = Curve(sPlan, "MCP CPU");
    Check("plan stepped: more points, same end points, monotonic", sCpu.Count > smoothCpu.Count && sCpu[0] == smoothCpu[0] && sCpu[^1] == smoothCpu[^1] && Monotonic(sCpu), string.Join(" ", sCpu));
    Check("plan stepped: plateaus (equal speed on consecutive points)", sCpu.Zip(sCpu.Skip(1)).Count(z => z.First.P == z.Second.P) >= 3, string.Join(" ", sCpu));
    Check("plan stepped + long run-on: hysteresis ≤2 up / 8 down, 30 s down",
        sCpuCurve["hysteresis_up"]!.GetValue<double>() <= 2 && sCpuCurve["hysteresis_down"]!.GetValue<double>() == 8 && sCpuCurve["response_time_down"]!.GetValue<int>() == 30,
        sCpuCurve.ToJsonString());
    Check("plan stepped: GPU still 100 % by 84 °C", Pts(sPlan, "MCP GPU")[^1] == (84, 100));
    Check("plan stepped: summary mentions plateaus", sPlan["summary"]!.AsArray().Any(x => x!.ToString().Contains("Stepped curves")));
    var medium = FanControl.MCP.Wizard.BaselinePlanner.Plan(Merge(profile, JsonNode.Parse("""{"goal":{"runOn":"medium"}}""")), detection);
    Check("plan smooth + medium run-on: 15 s down, points unchanged", Curve(medium, "MCP CPU")["response_time_down"]!.GetValue<int>() == 15 && Pts(medium, "MCP CPU").SequenceEqual(smoothCpu));

    // Listening caps: CPU fan acceptable up to 45 %, barely audible up to 35 %.
    var noisy = Merge(profile, JsonNode.Parse("""{"fans":[{"controlId":"/lpc/nct6799d/control/1","noise":{"barelyAudible":35,"acceptable":45,"loud":60}}]}"""));
    var cPlan = FanControl.MCP.Wizard.BaselinePlanner.Plan(noisy, detection);
    var cCpu = Pts(cPlan, "MCP CPU");
    var n = detection["cpu"]!["limits"]!["noLossBelow"]!.GetValue<double>();
    Check("plan capped: ≤ 45 % below the no-loss temperature", cCpu.Where(p => p.T <= n).All(p => p.P <= 45) && cCpu.Any(p => p.T <= n && smoothCpu.Any(s => s.T == p.T && s.P > 45)), string.Join(" ", cCpu));
    Check("plan capped: ≤ 35 % in the light-load range", cCpu.Where(p => p.T <= n - 15).All(p => p.P <= 35), string.Join(" ", cCpu));
    Check("plan capped: still 100 % at the limit, monotonic", cCpu[^1] == smoothCpu[^1] && Monotonic(cCpu), string.Join(" ", cCpu));
    Check("plan capped: other curves untouched", Pts(cPlan, "MCP Case").SequenceEqual(Pts(smooth, "MCP Case")));
    Check("plan capped: summary names the limit", cPlan["summary"]!.AsArray().Any(x => x!.ToString().Contains("listening test")));
    var tooLoud = FanControl.MCP.Wizard.BaselinePlanner.Plan(Merge(profile,
        JsonNode.Parse("""{"fans":[{"controlId":"/lpc/nct6799d/control/1","noise":{"acceptable":10}}]}""")), detection);
    var floorCpu = Pts(tooLoud, "MCP CPU");
    Check("plan capped: never below the curve floor, warns", floorCpu[0].P == smoothCpu[0].P && tooLoud["warnings"]!.AsArray().Any(w => w!.ToString().Contains("acceptable")), string.Join(" ", floorCpu));

    // German texts of the new options.
    var de = FanControl.MCP.Wizard.BaselinePlanner.Plan(Merge(noisy, JsonNode.Parse("""{"goal":{"curveStyle":"stepped","runOn":"long"}}""")), detection, null, "de");
    Check("plan stepped/capped German", de["summary"]!.AsArray().Any(x => x!.ToString().Contains("Stufenkurven")) && de["summary"]!.AsArray().Any(x => x!.ToString().Contains("Hörtest")));
    var deState = FanControl.MCP.Wizard.SetupWizard.State(profile, detection, "de");
    var goalQs = deState["steps"]![0]!["questions"]!.AsArray().Select(q => q!["id"]!.ToString()).ToList();
    Check("wizard: curve style + run-on questions", goalQs.Contains("goal.curveStyle") && goalQs.Contains("goal.runOn")
        && deState["steps"]![0]!["questions"]!.AsArray().First(q => q!["id"]!.ToString() == "goal.curveStyle")!["prompt"]!.ToString() == "Welchen Kurvenstil bevorzugst du?");
}

// Listening test safety: only the tested control is restored, on cancel, error, timeout and temperature rise; never throws in the guard.
void ListeningSafetyTests()
{
    var temps = JsonNode.Parse("""[{"id":"/amdcpu/0/temperature/2","name":"Core (Tctl/Tdie)","origin":"AMD Ryzen 5 9600X","value":50}]""")!.AsArray();
    var detection = FanControl.MCP.Wizard.HardwareDetector.Detect(temps, new JsonArray(), new JsonArray(), [], []);
    var profile = JsonNode.Parse("""{"fans":[{"controlId":"c/cpu","position":"cpu_cooler"},{"controlId":"c/front","position":"front"}]}""")!.AsObject();
    var logs = new List<string>();
    var clock = new DateTime(2026, 1, 1, 12, 0, 0);
    (FanControl.MCP.Wizard.WizardContext Ctx, FakeListeningEngine Engine) Setup()
    {
        var c = new FanControl.MCP.Wizard.WizardContext(new FanControl.MCP.Wizard.SystemProfile(profile.DeepClone().AsObject()), new FanControl.MCP.Wizard.MeasurementRecorder(() => null, _ => { })) { Log = logs.Add };
        var e = new FakeListeningEngine();
        e.State["c/cpu"] = (true, false, 0);
        e.State["c/front"] = (true, false, 0);
        return (c, e);
    }
    JsonObject Run(FanControl.MCP.Wizard.WizardContext c, FakeListeningEngine e, string action, string? control = null, string? rating = null, int minimum = 0)
        => FanControl.MCP.Wizard.ListeningTest.Run(c, e, detection, action, control, null, rating, 1, "en", minimum, () => clock, startGuardTimer: false);

    // cancel: the control goes back to its curve
    var (ctx, eng) = Setup();
    var first = Run(ctx, eng, "start", "c/cpu");
    Check("listening safety: start sets first speed", first["status"]?.ToString() == "waiting_for_rating" && eng.State["c/cpu"] == (true, true, 30), $"{first} {eng.State["c/cpu"]}");
    var cancelled = Run(ctx, eng, "cancel");
    Check("listening safety: cancel restores the control", eng.State["c/cpu"].Manual == false && ctx.Listening is null && cancelled["restored"]?.GetValue<bool>() == true, eng.State["c/cpu"].ToString());

    // previous state is restored exactly (disabled, manual 55 %), other controls untouched
    (ctx, eng) = Setup();
    eng.State["c/front"] = (false, true, 55);
    Run(ctx, eng, "start", "c/front");
    Run(ctx, eng, "answer", rating: "acceptable");
    Run(ctx, eng, "cancel");
    Check("listening safety: previous manual % and disabled state restored", eng.State["c/front"] == (false, true, 55) && eng.State["c/cpu"] == (true, false, 0), eng.State["c/front"].ToString());

    // error while stepping: control restored, session cleared, error surfaced
    (ctx, eng) = Setup();
    Run(ctx, eng, "start", "c/cpu");
    eng.FailOnSetManualCall = eng.SetManualCalls + 1;
    var threw = false;
    try { Run(ctx, eng, "answer", rating: "barely_audible"); } catch (InvalidOperationException) { threw = true; }
    Check("listening safety: error restores the control", threw && eng.State["c/cpu"].Manual == false && ctx.Listening is null, eng.State["c/cpu"].ToString());

    // watchdog timeout (fake clock)
    (ctx, eng) = Setup();
    Run(ctx, eng, "start", "c/cpu");
    var session = ctx.Listening!;
    clock = clock.AddMinutes(9);
    FanControl.MCP.Wizard.ListeningTest.Tick(session);
    Check("listening safety: no timeout before 10 minutes", !session.Done && eng.State["c/cpu"].Manual);
    clock = clock.AddMinutes(2);
    FanControl.MCP.Wizard.ListeningTest.Tick(session);
    var late = Run(ctx, eng, "answer", rating: "acceptable");
    Check("listening safety: timeout restores, late answer reports it", session.Done && eng.State["c/cpu"].Manual == false && late["reason"]?.ToString() == "timeout" && ctx.Listening is null, late.ToJsonString());

    // temperature rise on a component fan
    (ctx, eng) = Setup();
    Run(ctx, eng, "start", "c/cpu");
    session = ctx.Listening!;
    eng.CpuTemp = session.GuardLimit - 5;
    FanControl.MCP.Wizard.ListeningTest.Tick(session);
    Check("listening safety: guard on the CPU sensor, quiet below the limit", session.GuardSensorId == "/amdcpu/0/temperature/2" && !session.Done && session.GuardLimit < 85, $"{session.GuardSensorId} {session.GuardLimit}");
    eng.CpuTemp = session.GuardLimit + 1;
    FanControl.MCP.Wizard.ListeningTest.Tick(session);
    Check("listening safety: temperature rise stops and restores", session.Done && session.StopReason == "temperature" && eng.State["c/cpu"].Manual == false);
    (ctx, eng) = Setup();
    Run(ctx, eng, "start", "c/front");
    Check("listening safety: case fan has no temperature guard", ctx.Listening!.GuardSensorId is null);
    Run(ctx, eng, "cancel");

    // restore failures inside the guard never throw (thread-pool timer) and are logged
    (ctx, eng) = Setup();
    Run(ctx, eng, "start", "c/cpu");
    session = ctx.Listening!;
    eng.FailRestore = true;
    clock = clock.AddMinutes(11);
    var guardThrew = false;
    try { FanControl.MCP.Wizard.ListeningTest.Tick(session); } catch { guardThrew = true; }
    Check("listening safety: failing restore in the guard does not throw, is logged", !guardThrew && session.Done && logs.Any(l => l.Contains("could not be handed back")), string.Join(" | ", logs.TakeLast(2)));
    eng.FailRestore = false;

    // configured minimum manual % is honoured
    (ctx, eng) = Setup();
    Run(ctx, eng, "start", "c/front", minimum: 40);
    Check("listening safety: minimumManualPercent respected", eng.State["c/front"].Pct == 40 && ctx.Listening!.Speeds.Min() == 40, string.Join(",", ctx.Listening!.Speeds));
    Run(ctx, eng, "cancel");

    // complete run: thresholds saved, control restored
    (ctx, eng) = Setup();
    Run(ctx, eng, "start", "c/front");
    Run(ctx, eng, "answer", rating: "barely_audible");
    Run(ctx, eng, "answer", rating: "acceptable");
    var done = Run(ctx, eng, "answer", rating: "loud");
    var saved = ctx.Profile.Snapshot()["fans"]!.AsArray().First(f => f!["controlId"]!.ToString() == "c/front")!["noise"];
    Check("listening safety: done saves thresholds and restores", done["status"]?.ToString() == "done" && saved?["barelyAudible"]?.GetValue<double>() == 30
        && saved?["acceptable"]?.GetValue<double>() == 45 && saved?["loud"]?.GetValue<double>() == 60 && eng.State["c/front"].Manual == false, saved?.ToJsonString() ?? "");
}

// Issue #4: the applied plan must carry every planned setting, and the planner must not take fans below their stall value.
void PlanApplyTests()
{
    // An Arc B580 setup like the field report: Ryzen 5 8600G (with its iGPU), Arc fans through the IntelCtlLibrary plugin,
    // 2 front intakes + 1 rear exhaust, one disabled header with a failed calibration.
    var temps = JsonNode.Parse("""
        [
          {"id":"/amdcpu/0/temperature/2","name":"Core (Tctl/Tdie)","origin":"AMD Ryzen 5 8600G w/ Radeon 760M Graphics","value":55},
          {"id":"/gpu-amd/0/temperature/0","name":"GPU Core","origin":"AMD Radeon(TM) 760M Graphics","value":45},
          {"id":"/gpu-intel-discrete/0/temperature/0","name":"GPU Core","origin":"Intel(R) Arc(TM) B580 Graphics","value":50}
        ]
        """)!.AsArray();
    var fans = JsonNode.Parse("""
        [
          {"id":"/lpc/nct6796d/fan/0","name":"Fan #1","value":700},{"id":"/lpc/nct6796d/fan/1","name":"CPU","value":900},
          {"id":"/lpc/nct6796d/fan/2","name":"Fan #3","value":650},{"id":"/lpc/nct6796d/fan/3","name":"Fan #4","value":0},
          {"id":"IntelCtlLibrary/0/fan/0","name":"Intel(R) Arc(TM) B580 Graphics - Fan Control 1","value":0}
        ]
        """)!.AsArray();
    var controls = JsonNode.Parse("""
        [
          {"id":"/lpc/nct6796d/control/0","name":"Front 1","originalName":"Fan #1","origin":"ASRock B650M Pro RS WiFi","pairedFanSensorId":"/lpc/nct6796d/fan/0","start":20,"stop":12,"enabled":true},
          {"id":"/lpc/nct6796d/control/2","name":"Front 2","originalName":"Fan #3","origin":"ASRock B650M Pro RS WiFi","pairedFanSensorId":"/lpc/nct6796d/fan/2","start":20,"stop":12,"enabled":true},
          {"id":"/lpc/nct6796d/control/4","name":"Rear","originalName":"Fan #5","origin":"ASRock B650M Pro RS WiFi","start":22,"stop":17,"enabled":true},
          {"id":"/lpc/nct6796d/control/1","name":"CPU","originalName":"Fan #2","origin":"ASRock B650M Pro RS WiFi","pairedFanSensorId":"/lpc/nct6796d/fan/1","start":15,"stop":8,"enabled":true},
          {"id":"/lpc/nct6796d/control/3","name":"Fan #4","originalName":"Fan #4","origin":"ASRock B650M Pro RS WiFi","start":99,"stop":96,"enabled":false},
          {"id":"/lpc/nct6796d/control/5","name":"Fan #6","originalName":"Fan #6","origin":"ASRock B650M Pro RS WiFi","start":99,"stop":96,"enabled":true},
          {"id":"IntelCtlLibrary/0/control/0","name":"Intel(R) Arc(TM) B580 Graphics - Fan 1","originalName":"Intel(R) Arc(TM) B580 Graphics - Fan 1","origin":"IntelCtlLibrary","pairedFanSensorId":"IntelCtlLibrary/0/fan/0","start":20,"stop":15,"enabled":true}
        ]
        """)!.AsArray();
    var detection = FanControl.MCP.Wizard.HardwareDetector.Detect(temps, fans, controls, [], []);
    Check("detect #4: Ryzen 8000 limits (Tjmax 95)", detection["cpu"]?["limits"]?["family"]?.ToString() == "AMD Ryzen 8000 (Zen 4 APU)" && detection["cpu"]?["limits"]?["alarm"]?.GetValue<double>() == 95,
        detection["cpu"]?["limits"]?.ToJsonString() ?? "");
    Check("detect #4: Radeon 760M is integrated", FanControl.MCP.Wizard.HardwareDetector.IsIntegratedGpu("AMD Radeon(TM) 760M Graphics")
        && FanControl.MCP.Wizard.HardwareDetector.IsIntegratedGpu("AMD Radeon 780M") && FanControl.MCP.Wizard.HardwareDetector.IsIntegratedGpu("AMD Radeon(TM) Graphics")
        && !FanControl.MCP.Wizard.HardwareDetector.IsIntegratedGpu("Intel(R) Arc(TM) B580 Graphics") && !FanControl.MCP.Wizard.HardwareDetector.IsIntegratedGpu("AMD Radeon RX 7800 XT"));
    var gpu0 = detection["gpus"]!.AsArray()[0];
    Check("detect #4: Arc is the primary GPU, with its fan", gpu0?["vendor"]?.ToString() == "intel" && gpu0?["controlIds"]?.AsArray().Count == 1, gpu0?.ToJsonString() ?? "");

    // Profile describes the case fans; the Arc fan and the two odd headers are not described.
    var profile = JsonNode.Parse("""
        {"goal":{"primary":"quiet_no_perf_loss"},"environment":{"ambientC":22},"cpu":{"cooler":{"type":"air"}},
         "fans":[
           {"controlId":"/lpc/nct6796d/control/0","position":"front","direction":"intake"},
           {"controlId":"/lpc/nct6796d/control/2","position":"front","direction":"intake"},
           {"controlId":"/lpc/nct6796d/control/4","position":"rear","direction":"exhaust"},
           {"controlId":"/lpc/nct6796d/control/1","position":"cpu_cooler","direction":"internal"}]}
        """)!.AsObject();
    var plan = FanControl.MCP.Wizard.BaselinePlanner.Plan(profile, detection);
    var acts = plan["actions"]!.AsArray().OfType<JsonObject>().ToList();
    var assigns = acts.Where(a => a["type"]?.ToString() == "assign").ToDictionary(a => a["controlId"]!.ToString());
    Check("plan #4: Arc fan on the GPU curve", assigns.TryGetValue("IntelCtlLibrary/0/control/0", out var arc) && arc["curve"]?.ToString() == "MCP GPU",
        string.Join(", ", assigns.Values.Select(a => $"{a["controlName"]}->{a["curve"]}")));
    Check("plan #4: disabled header left untouched", !assigns.ContainsKey("/lpc/nct6796d/control/3"));
    Check("plan #4: implausible calibration left out with a warning", !assigns.ContainsKey("/lpc/nct6796d/control/5")
        && plan["warnings"]!.AsArray().Any(w => w!.ToString().Contains("'Fan #6'") && w.ToString().Contains("implausible")));
    var casePts = acts.First(a => a["name"]?.ToString() == "MCP Case")["points"]!.AsArray().Select(p => p![1]!.GetValue<double>()).ToList();
    Check("plan #4: case floor not lifted by the failed calibration", casePts.Min() < 50, string.Join(" ", casePts));

    Check("plan #4: positive pressure kept via intakes when the exhaust sets the floor",
        assigns["/lpc/nct6796d/control/4"]["offset"]?.GetValue<int>() == 0 && assigns["/lpc/nct6796d/control/0"]["offset"]?.GetValue<int>() == 5,
        string.Join(", ", assigns.Values.Select(a => $"{a["controlName"]} {a["offset"]}")));

    // Zero-RPM goal ("silent"): fans may stop at idle, but the exhaust offset must not take the rear fan below its stall value
    // whenever the curve runs it, so the intakes carry the positive pressure instead.
    var silent = profile.DeepClone().AsObject();
    silent["goal"] = new JsonObject { ["primary"] = "silent" };
    var silentAssigns = FanControl.MCP.Wizard.BaselinePlanner.Plan(silent, detection)["actions"]!.AsArray().OfType<JsonObject>()
        .Where(a => a["type"]?.ToString() == "assign").ToDictionary(a => a["controlId"]!.ToString());
    Check("plan #4 silent: exhaust not slowed below its stall value",
        silentAssigns["/lpc/nct6796d/control/4"]["offset"]?.GetValue<int>() == 0 && silentAssigns["/lpc/nct6796d/control/0"]["offset"]?.GetValue<int>() == 5,
        string.Join(", ", silentAssigns.Values.Select(a => $"{a["controlName"]} {a["offset"]}")));

    // Every fan's lowest output (curve floor + offset, or its minimum) stays above its stall value.
    foreach (var (id, a) in assigns)
    {
        var curve = acts.First(c => c["type"]?.ToString() == "upsert_curve" && c["name"]?.ToString() == a["curve"]?.ToString());
        var low = (curve["points"] as JsonArray)?.Min(p => p![1]!.GetValue<double>()) ?? FanControl.MCP.Wizard.PlanExecutor.Num(curve["percent"]) ?? 0;
        var tuning = FanControl.MCP.Wizard.PlanExecutor.Tuning(a);
        var effective = Math.Max(low + (tuning.Offset ?? 0), tuning.MinimumPercent ?? 0);
        var stop = FanControl.MCP.Wizard.PlanExecutor.Num(controls.OfType<JsonObject>().First(c => c["id"]!.ToString() == id)["stop"]) ?? 0;
        Check($"plan #4: '{a["controlName"]}' never below its stall value", low == 0 || effective >= stop + 2, $"lowest {effective} %, stop {stop} %");
    }

    // The executor reads what the planner wrote (an in-memory plan holds int-backed JSON values).
    var rear = assigns["/lpc/nct6796d/control/4"];
    var rt = FanControl.MCP.Wizard.PlanExecutor.Tuning(rear);
    Check("apply #4: tuning carries every planned value", rt.StepUp == rear["step_up"]!.GetValue<int>() && rt.StepDown == rear["step_down"]!.GetValue<int>()
        && rt.MinimumPercent == rear["minimum_percent"]!.GetValue<int>() && rt.MinimumPercent > 0 && rt.Offset == rear["offset"]!.GetValue<int>(), rt.ToString());
    var caseCurve = acts.First(a => a["name"]?.ToString() == "MCP Case");
    var cc = FanControl.MCP.Wizard.PlanExecutor.CurveChange(caseCurve, x => x);
    Check("apply #4: curve carries response times", cc.ResponseTimeUp is not null && cc.ResponseTimeDown is not null && cc.HysteresisUp is not null && cc.Points?.Count > 2, $"{cc.ResponseTimeUp}/{cc.ResponseTimeDown}");
    var pump = new JsonObject { ["type"] = "upsert_curve", ["name"] = "MCP Pump", ["curveType"] = "flat", ["percent"] = 80 };
    Check("apply #4: pump percent carried", FanControl.MCP.Wizard.PlanExecutor.CurveChange(pump, x => x).Percent == 80f);
    Check("apply #4: numbers of any backing type", FanControl.MCP.Wizard.PlanExecutor.Num(JsonValue.Create(5)) == 5 && FanControl.MCP.Wizard.PlanExecutor.Num(JsonValue.Create(2.5f)) == 2.5
        && FanControl.MCP.Wizard.PlanExecutor.Num(JsonValue.Create(7L)) == 7 && FanControl.MCP.Wizard.PlanExecutor.Num(JsonNode.Parse("3")) == 3 && FanControl.MCP.Wizard.PlanExecutor.Num(JsonValue.Create("4.5")) == 4.5);

    // Read-back: a live control that did not take the planned values is reported.
    var live = JsonNode.Parse($$"""
        [{"id":"/lpc/nct6796d/control/4","fanCurve":"MCP Case","minimumPercent":0,"offset":0,"stepUp":8,"stepDown":8,"start":22,"stop":17}]
        """)!.AsArray();
    var mism = FanControl.MCP.Wizard.PlanExecutor.Mismatches(new JsonArray(rear.DeepClone()), live);
    Check("apply #4: read-back reports what did not arrive", mism.Any(m => m.Contains("minimum_percent")) && mism.Any(m => m.Contains("step_down")), string.Join(" | ", mism));
    var ok = new JsonObject { ["id"] = "/lpc/nct6796d/control/4", ["fanCurve"] = "MCP Case", ["minimumPercent"] = rt.MinimumPercent, ["offset"] = rt.Offset, ["stepUp"] = rt.StepUp, ["stepDown"] = rt.StepDown };
    Check("apply #4: read-back quiet when all arrived", FanControl.MCP.Wizard.PlanExecutor.Mismatches(new JsonArray(rear.DeepClone()), new JsonArray(ok)).Count == 0);

    // Analyzer: an offset that takes the curve floor down to the stall value is flagged; so is a failed calibration.
    var aCurves = JsonNode.Parse("""[{"name":"Case","type":"GraphFanCurve","config":{"points":[{"x":30,"y":20},{"x":70,"y":100}],"selectedTempSource":"t","hysteresisConfig":{"hysteresisValueUp":2,"hysteresisValueDown":2,"responseTimeUp":3,"responseTimeDown":5,"ignoreHysteresisAtLimits":true}}}]""")!.AsArray();
    var aControls = JsonNode.Parse("""
        [{"id":"c/rear","name":"Rear","enabled":true,"manualControl":false,"fanCurve":"Case","pairedFanSensorId":"f/1","stepUp":8,"stepDown":4,"start":22,"stop":17,"minimumPercent":0,"offset":-5},
         {"id":"c/odd","name":"Odd","enabled":true,"manualControl":false,"fanCurve":"Case","pairedFanSensorId":"f/2","stepUp":8,"stepDown":4,"start":99,"stop":96,"minimumPercent":0,"offset":0}]
        """)!.AsArray();
    var aTemps = JsonNode.Parse("""[{"id":"t","name":"CPU avg","value":40}]""")!.AsArray();
    var codes = FanControl.MCP.SetupAnalyzer.Analyze(aTemps, aControls, aCurves)["findings"]!.AsArray().Select(f => $"{f!["code"]}@{f["target"]}").ToList();
    Check("analyzer #4: offset counted in stall check", codes.Contains("BELOW_STOP@control 'Rear'"), string.Join(", ", codes));
    Check("analyzer #4: implausible calibration", codes.Contains("CALIBRATION_IMPLAUSIBLE@control 'Odd'"), string.Join(", ", codes));
}
sealed record Keyed(string Key);
enum TestKind { Graph, TimeAverage }
sealed class GraphFanCurve;
sealed class TimeAverageSensor;

sealed class NullLogger : FanControl.Domain.ILogger
{
    public bool HasLog => false;
    public event Action<string>? OnLog { add { } remove { } }
    public event Action<string>? OnLogForUser { add { } remove { } }
    public void Log(string message, bool showUser = false) => Console.WriteLine($"FanControl: {message}");
    public void Log(Exception exception, string? context = null) => Console.WriteLine($"FanControl {context}: {exception}");
    public void OpenLog() { }
}

sealed class Container : IPluginSensorsContainer
{
    public List<IPluginControlSensor> ControlSensors { get; } = [];
    public List<IPluginSensor> FanSensors { get; } = [];
    public List<IPluginSensor> TempSensors { get; } = [];
}

sealed class FakeListeningEngine : FanControl.MCP.Wizard.IListeningEngine
{
    public Dictionary<string, (bool Enabled, bool Manual, int Pct)> State { get; } = new();
    public double CpuTemp { get; set; } = 50;
    public int SetManualCalls { get; private set; }
    public int FailOnSetManualCall { get; set; } = -1;
    public bool FailRestore { get; set; }

    public JsonArray Controls() => new(State.Select(kv => (JsonNode)new JsonObject
    {
        ["id"] = kv.Key, ["name"] = kv.Key, ["stop"] = 15, ["currentPercent"] = 40,
        ["enabled"] = kv.Value.Enabled, ["manualControl"] = kv.Value.Manual, ["manualPercent"] = kv.Value.Pct,
    }).ToArray());
    public JsonArray Temperatures() => new(new JsonObject { ["id"] = "/amdcpu/0/temperature/2", ["value"] = CpuTemp });
    public void SetManual(string controlId, int percent)
    {
        if (++SetManualCalls == FailOnSetManualCall) throw new InvalidOperationException("engine failure");
        if (FailRestore && State[controlId].Manual) throw new InvalidOperationException("restore failure");
        State[controlId] = (true, true, percent);
    }
    public void SetAutomatic(string controlId)
    {
        if (FailRestore) throw new InvalidOperationException("restore failure");
        State[controlId] = (State[controlId].Enabled, false, State[controlId].Pct);
    }
    public void SetEnabled(string controlId, bool enabled) => State[controlId] = (enabled, State[controlId].Manual, State[controlId].Pct);
    public string? CreateRestorePoint(string label) => "rp-test";
}
