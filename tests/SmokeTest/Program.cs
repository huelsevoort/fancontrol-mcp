using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using FanControl.MCP;
using FanControl.Plugins;

var remote = args.FirstOrDefault(a => a.StartsWith("http", StringComparison.OrdinalIgnoreCase));
var write = args.Contains("--write");
// A machine without fan or temperature hardware (the start test on a CI runner): hardware checks only need a valid answer.
var noHardware = args.Contains("--no-hardware");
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

// --timeout <s>: the start test runs right after FanControl's start, when tools that read backend sensors wait until it has opened the hardware.
var timeout = int.TryParse(args.SkipWhile(a => a != "--timeout").Skip(1).FirstOrDefault(), out var timeoutArg) ? timeoutArg : 10;
using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(timeout) };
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

    var toolList = tools?["result"]?["tools"]?.AsArray().OfType<JsonObject>().ToList() ?? [];
    bool HasArgs(string tool, params string[] names) =>
        toolList.FirstOrDefault(t => t["name"]?.GetValue<string>() == tool)?["inputSchema"]?["properties"] is JsonObject p && names.All(p.ContainsKey);
    Check("get_snapshot / list tools offer filter + detail", HasArgs("get_snapshot", "include_hidden", "filter", "detail") && HasArgs("list_fan_curves", "filter", "detail")
        && HasArgs("list_temperatures", "filter", "detail") && HasArgs("list_fans", "filter", "detail") && HasArgs("list_controls", "filter", "detail"));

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
    // test-compat.ps1 -StartFanControl: the plugin was loaded by a real FanControl and must have found its engine in that mode.
    if (args.SkipWhile(a => a != "--expect-mode").Skip(1).FirstOrDefault() is { } expectMode)
    {
        var st = status?["structuredContent"];
        Check($"engine attached in {expectMode} mode", st?["engineAttached"]?.GetValue<bool>() == true && st?["mode"]?.GetValue<string>() == expectMode,
            $"mode={st?["mode"]}, fanControlVersion={st?["fanControlVersion"]}, engineError={st?["engineError"]}");
    }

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

    if (remote is null) { AnalyzerTests(); WizardTests(); SaveConfigTests(); PlanApplyTests(); RestoreMatchingTests(); EngineTests.Run(Check); MeasurementKeyTests(); HiddenPickTests(); CurveStyleTests(); ListeningSafetyTests(); TestSeriesTests(); SensorClassifierTests(); HwInfoTests(); MeasurementFileTests(); UpdateCheckerTests(); VersionTolerantReadTests(); }
    if (remote is null)
    {
        // Without HWiNFO the tool answers with a clear error instead of failing the session; with HWiNFO it lists readings.
        var hwi = await Call("list_hwinfo_sensors", new JsonObject { ["filter"] = "power" });
        Check("list_hwinfo_sensors fails soft or lists", hwi?["isError"]?.GetValue<bool>() == true
            ? hwi?["content"]?[0]?["text"]?.GetValue<string>().Contains("HWiNFO") == true
            : hwi?["structuredContent"]?["readings"] is JsonArray);
    }

    if (remote is not null && args.Contains("--elicit")) await ElicitationTest();

    if (remote is not null)
    {
        var detect = await Call("detect_hardware");
        Check("detect_hardware", noHardware ? detect?["structuredContent"]?["cpu"] is JsonObject : detect?["structuredContent"]?["cpu"]?["name"] is not null,
            detect?["structuredContent"]?["cpu"]?["name"]?.ToString() ?? "");
        var wizard = await Call("setup_wizard");
        Check("setup_wizard has 7 steps", wizard?["structuredContent"]?["steps"]?.AsArray().Count == 7);
        var plan = await Call("propose_baseline_config", new JsonObject { ["goal"] = "quiet_no_perf_loss" });
        Check("propose_baseline_config", (noHardware ? plan?["structuredContent"]?["actions"] is JsonArray : plan?["structuredContent"]?["actions"]?.AsArray().Count > 0)
            && plan?["structuredContent"]?["planId"] is not null);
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
          {"name":"Outer avg","type":"MixFanCurve","config":{"selectedFanCurves":["Max mix","Trigger floor"],"selectedMixFunction":"Average"}},
          {"name":"Min mix","type":"MixFanCurve","config":{"selectedFanCurves":["Trigger floor","Auto zero"],"selectedMixFunction":"Min"}},
          {"name":"Max mix","type":"MixFanCurve","config":{"selectedFanCurves":["Trigger floor","Auto zero"],"selectedMixFunction":"Max"}},
          {"name":"Mix gone","type":"MixFanCurve","config":{"selectedFanCurves":["Smooth","Deleted curve"],"selectedMixFunction":"Max"}},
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
          {"id":"c/cpu3","name":"CPU Fan 3","enabled":true,"manualControl":false,"fanCurve":"Trigger floor","pairedFanSensorId":"f/7","stepUp":8,"stepDown":4,"start":0,"stop":0,"minimumPercent":0},
          {"id":"c/cpu4","name":"CPU Fan 4","enabled":true,"manualControl":false,"fanCurve":"Min mix","pairedFanSensorId":"f/8","stepUp":8,"stepDown":4,"start":0,"stop":0,"minimumPercent":0},
          {"id":"c/cpu5","name":"CPU Fan 5","enabled":true,"manualControl":false,"fanCurve":"Max mix","pairedFanSensorId":"f/9","stepUp":8,"stepDown":4,"start":0,"stop":0,"minimumPercent":0},
          {"id":"c/cpu6","name":"CPU Fan 6","enabled":true,"manualControl":false,"fanCurve":"Outer avg","pairedFanSensorId":"f/10","stepUp":8,"stepDown":4,"start":0,"stop":0,"minimumPercent":0}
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
    Check("analyzer: mix curve with a missing input", HasCode("MIX_INPUT_MISSING", "curve 'Mix gone'"));
    Check("analyzer: Min mix with a 0 % input can stop a CPU fan", HasCode("ZERO_RPM_CRITICAL", "control 'CPU Fan 4'"));
    Check("analyzer: Max mix keeps the higher floor", !HasCode("ZERO_RPM_CRITICAL", "control 'CPU Fan 5'"));
    Check("analyzer: mix of a mix listed before it gets its floor", !HasCode("ZERO_RPM_CRITICAL", "control 'CPU Fan 6'"));
    {
        (double?, double?) R(string fn, params (double?, double?)[] i) => FanControl.MCP.SetupAnalyzer.MixRange(fn, i);
        Check("analyzer: mix range per function",
            R("Max", (35, 100), (0, 100)) == (35, 100) && R("Min", (35, 100), (0, 60)) == (0, 60) && R("Average", (30, 100), (10, 60)) == (20, 80)
            && R("Sum", (30, 80), (40, 60)) == (70, 100) && R("Subtract", (50, 100), (10, 30)) == (20, 90) && R("Subtract", (20, 40), (30, 50)) == (0, 10)
            && R("Min", (35, 100), (null, null)) == (null, null) && R("Max", (35, 100), (null, null)) == (35, 100),
            $"{R("Min", (35, 100), (0, 60))} {R("Average", (30, 100), (10, 60))} {R("Sum", (30, 80), (40, 60))} {R("Subtract", (50, 100), (10, 30))} {R("Subtract", (20, 40), (30, 50))}");
    }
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

// Structured test series: plan order, heat soak, fan effect candidates, and the phase comparison on synthetic data.
void TestSeriesTests()
{
    var detection = JsonNode.Parse("""
        {
          "gpus":[{"name":"NVIDIA GeForce RTX 2070","integrated":false}],
          "controls":[
            {"controlId":"/lpc/c/control/0","name":"CPU Fan","percent":40,"connected":true},
            {"controlId":"/lpc/c/control/1","name":"Front","percent":35,"connected":true},
            {"controlId":"/lpc/c/control/2","name":"AIO Pump","percent":100,"connected":true},
            {"controlId":"/lpc/c/control/3","name":"Rear","percent":98,"connected":true},
            {"controlId":"/lpc/c/control/4","name":"Empty","percent":30,"connected":false},
            {"controlId":"/lpc/c/control/5","name":"Fan #6","percent":60,"connected":true},
            {"controlId":"/lpc/c/control/6","name":"Top","percent":40,"connected":true}
          ]
        }
        """)!.AsObject();
    var profileWithPump = JsonNode.Parse("""{"fans":[{"controlId":"/LPC/C/CONTROL/5","position":"pump"}]}""")!.AsObject();
    var plan = FanControl.MCP.Wizard.TestSeries.Plan(detection, fanEffect: true, temperatureSensors: ["/nvme/0/temperature/0"], profile: profileWithPump);
    var labels = plan["phases"]!.AsArray().Select(p => p!["phase"]!.ToString()).ToList();
    Check("test series: order with cool-downs and fan effect inside the combined load",
        labels.SequenceEqual(["TS idle", "TS cpu", "TS cool cpu", "TS gpu", "TS cool gpu", "TS both", "TS fx CPU Fan", "TS both again 1", "TS fx Front", "TS both again 2", "TS fx Top", "TS cool both", "TS ssd", "TS cool ssd", "TS ram", "TS cool ram"]),
        string.Join(" | ", labels));
    var loads = plan["phases"]!.AsArray().Where(p => p!["kind"]!.ToString() == "load" && !p["phase"]!.ToString().Contains(" again")).ToList();
    Check("test series: every load phase ≥ 10 min (heat soak)", loads.Count == 5 && loads.All(p => p!["minutes"]!.GetValue<int>() >= 10));
    var fx = plan["fanEffectControls"]!.AsArray().Select(c => c!["name"]!.ToString()).ToList();
    Check("test series: labels unique (Summary groups by label)", labels.Distinct().Count() == labels.Count);
    Check("test series: fan effect and recovery phases outlast their skip",
        plan["phases"]!.AsArray().Where(p => p!["kind"]!.ToString() == "fan_effect" || p["phase"]!.ToString().Contains(" again"))
            .All(p => p!["minutes"]!.GetValue<int>() * 60 >= FanControl.MCP.Wizard.TestSeries.SkipFor(p["phase"]!.ToString(), 300) + 120)
        && FanControl.MCP.Wizard.TestSeries.SkipFor("TS both", 300) == 300 && FanControl.MCP.Wizard.TestSeries.SkipFor("TS fx Front", 300) == 120
        && FanControl.MCP.Wizard.TestSeries.SkipFor("TS both again 2", 60) == 60);
    Check("test series: every fan effect phase hands the output back",
        plan["phases"]!.AsArray().Where(p => p!["kind"]!.ToString() == "fan_effect").All(p => p!["afterwards"]!.ToString().Contains("set_fan_automatic(\"" + p["controlId"] + "\")")));
    Check("test series: fan effect skips pumps (name and profile), disconnected and ~100 % outputs, only raises", fx.SequenceEqual(["CPU Fan", "Front", "Top"])
        && plan["phases"]!.AsArray().Where(p => p!["kind"]!.ToString() == "fan_effect").All(p => p!["raiseTo"]!.GetValue<int>() == 100), string.Join(", ", fx));
    var instr = string.Join("\n", plan["instructions"]!.AsArray().Select(i => i!.ToString()));
    Check("test series: instructions keep the guard on and record extra sensors",
        instr.Contains("guard=true") && instr.Contains("/nvme/0/temperature/0") && instr.Contains("save_config") && instr.Contains("abandoned") && plan["totalMinutes"]!.GetValue<int>() == plan["phases"]!.AsArray().Sum(p => p!["minutes"]!.GetValue<int>()));
    var noGpu = FanControl.MCP.Wizard.TestSeries.Plan(JsonNode.Parse("""{"gpus":[{"name":"Radeon iGPU","integrated":true}],"controls":[]}""")!.AsObject(),
        ["cpu", "gpu", "both"], loadMinutes: 3, lang: "de");
    var noGpuLabels = noGpu["phases"]!.AsArray().Select(p => p!["phase"]!.ToString()).ToList();
    Check("test series: no dGPU drops GPU scenarios, minimum 10 min, German", noGpuLabels.SequenceEqual(["TS idle", "TS cpu", "TS cool cpu"])
        && noGpu["phases"]![1]!["minutes"]!.GetValue<int>() == 10 && noGpu["title"]!.ToString().StartsWith("Strukturierte"), string.Join(" | ", noGpuLabels));
    bool threw = false;
    try { FanControl.MCP.Wizard.TestSeries.Plan(detection, ["cpu", "gaming"]); } catch (Exception) { threw = true; }
    Check("test series: unknown scenario rejected", threw);

    var sensors = FanControl.MCP.Wizard.TestSeries.SuggestSensors(JsonNode.Parse("""
        [{"id":"/amdcpu/0/temperature/2","name":"Core (Tctl/Tdie)"},{"id":"/nvme/0/temperature/0","name":"Composite Temperature","origin":"Samsung SSD 990 PRO"},
         {"id":"/memory/dimm/1/temperature/0","name":"DIMM #1"},{"id":"/lpc/c/temperature/3","name":"Temperature #4"}]
        """)!.AsArray(), ["/MEMORY/dimm/1/temperature/0", "/amdcpu/0/temperature/2"]);
    Check("test series: suggested sensors = curve sources + drives/DIMMs, no duplicates",
        sensors.SequenceEqual(["/MEMORY/dimm/1/temperature/0", "/amdcpu/0/temperature/2", "/nvme/0/temperature/0"]), string.Join(", ", sensors));

    JsonObject Phase(string label, double cpu, double gpu, double ssd, double front, double spread = 1) => new()
    {
        ["phase"] = label,
        ["metrics"] = new JsonObject
        {
            ["cpu_temp_c"] = new JsonObject { ["avg"] = cpu, ["min"] = cpu - spread / 2, ["max"] = cpu + spread / 2 },
            ["gpu_temp_c"] = new JsonObject { ["avg"] = gpu, ["min"] = gpu - 0.5, ["max"] = gpu + 0.5 },
            ["temp Composite Temperature"] = new JsonObject { ["avg"] = ssd, ["min"] = ssd, ["max"] = ssd },
            ["rpm Front"] = new JsonObject { ["avg"] = front, ["min"] = front, ["max"] = front },
        },
    };
    var summary = new JsonObject
    {
        ["phases"] = new JsonArray(
            Phase("A baseline", 40, 35, 40, 500),
            Phase("TS idle", 40, 35, 40, 600),
            Phase("TS cpu", 80, 38, 42, 900),
            Phase("TS cool cpu", 43, 36, 41, 650),
            Phase("TS gpu", 50, 70, 45, 1000, spread: 6),
            Phase("TS cool gpu", 48, 40, 42, 700),
            Phase("TS both", 85, 75, 48, 1300),
            Phase("TS fx Front", 83, 71, 46, 1800),
            Phase("TS both again 1", 86, 76, 48, 1300),
            Phase("TS fx Top", 84, 75, 47, 1300),
            Phase("TS ssd", 42, 36, 68, 650)),
    };
    var cmp = FanControl.MCP.Wizard.TestSeries.Compare(summary);
    var heated = cmp["sensorHeatedMostBy"]!.AsArray().ToDictionary(x => x!["metric"]!.ToString(), x => x!["heatedMostBy"]!.ToString());
    Check("test series: attribution (CPU→both, GPU→both, SSD→ssd)", heated["cpu_temp_c"] == "both" && heated["gpu_temp_c"] == "both" && heated["temp Composite Temperature"] == "ssd",
        string.Join(", ", heated.Select(h => $"{h.Key}={h.Value}")));
    var cpuScenario = cmp["scenarios"]!.AsArray().First(s => s!["scenario"]!.ToString() == "cpu")!;
    Check("test series: delta vs idle, hottest first", cpuScenario["hottest"]![0]!["metric"]!.ToString() == "cpu_temp_c" && cpuScenario["hottest"]![0]!["delta"]!.GetValue<double>() == 40
        && cmp["fanRaisedMostBy"]!.AsArray().Any(f => f!["metric"]!.ToString() == "rpm Front" && f["raisedMostBy"]!.ToString() == "both"));
    Check("test series: unsettled phase flagged", cmp["scenarios"]!.AsArray().First(s => s!["scenario"]!.ToString() == "gpu")!["steady"]!.GetValue<bool>() == false);
    var effect = cmp["fanEffects"]![0]!;
    Check("test series: fan effect against the interrupted load", effect["output"]!.ToString() == "Front" && effect["comparedWith"]!.ToString() == "TS both"
        && effect["bestDrop"]!["metric"]!.ToString() == "gpu_temp_c" && effect["bestDrop"]!["delta"]!.GetValue<double>() == -4, effect.ToJsonString());
    var effect2 = cmp["fanEffects"]![1]!;
    Check("test series: second fan effect against its own recovery phase", effect2["comparedWith"]!.ToString() == "TS both again 1"
        && effect2["bestDrop"]!["metric"]!.ToString() == "cpu_temp_c" && effect2["bestDrop"]!["delta"]!.GetValue<double>() == -2, effect2.ToJsonString());
    Check("test series: recovery phase is not a scenario", cmp["scenarios"]!.AsArray().Count(x => x!["scenario"]!.ToString() == "both") == 1);
    var cools = cmp["cooldowns"]!.AsArray();
    Check("test series: cool-down recovery (cpu ok, gpu cool-down too warm)", cools[0]!["recovered"]!.GetValue<bool>() && !cools[1]!["recovered"]!.GetValue<bool>(), cools.ToJsonString());
    Check("test series: no idle phase -> error", FanControl.MCP.Wizard.TestSeries.Compare(new JsonObject { ["phases"] = new JsonArray(Phase("TS cpu", 1, 1, 1, 1)) })["error"] is not null);
}

// HWiNFO shared memory: parsed from a synthetic buffer in HWiNFO's documented layout (v1 and v2 element sizes).
void HwInfoTests()
{
    byte[] Buffer(uint signature, int sensorSize, int readingSize, bool utf8)
    {
        var sensors = new (uint Id, uint Inst, string Orig, string User)[] { (0xf0000300, 0, "CPU [#0]: AMD Ryzen 7 9800X3D", ""), (0xf0001000, 1, "S.M.A.R.T.: Samsung 990 PRO", "NVMe system") };
        var readings = new (uint Type, uint Sensor, uint Id, string Label, string Unit, double Value)[]
        {
            (5, 0, 0x7000000, "CPU Package Power", "W", 88.25),
            (6, 0, 0x6000010, "Core 0 T0 Effective Clock", "MHz", 4975.5),
            (2, 0, 0x2000000, "Core VID", "V", 1.237),
            (1, 1, 0x1000000, "Drive Temperature", "°C", 47),
            (1, 0, 0x1000001, "Drive Temperature", "°C", 61),
        };
        int header = 48, sOff = header, rOff = sOff + sensors.Length * sensorSize;
        var b = new byte[rOff + readings.Length * readingSize];
        void U32(int o, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v);
        void F64(int o, double v) => System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(b.AsSpan(o), v);
        void Str(int o, string v, Encoding e) => e.GetBytes(v).CopyTo(b, o);
        U32(0, signature); U32(4, utf8 ? 2u : 1u); U32(8, 1);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(12), 1766150000);
        U32(20, (uint)sOff); U32(24, (uint)sensorSize); U32(28, (uint)sensors.Length);
        U32(32, (uint)rOff); U32(36, (uint)readingSize); U32(40, (uint)readings.Length); U32(44, 2000);
        for (var i = 0; i < sensors.Length; i++)
        {
            var o = sOff + i * sensorSize;
            U32(o, sensors[i].Id); U32(o + 4, sensors[i].Inst);
            Str(o + 8, sensors[i].Orig, Encoding.Latin1);
            Str(o + 136, sensors[i].User, Encoding.Latin1);
            if (utf8) Str(o + 264, sensors[i].User, Encoding.UTF8);
        }
        for (var i = 0; i < readings.Length; i++)
        {
            var o = rOff + i * readingSize;
            var r = readings[i];
            U32(o, r.Type); U32(o + 4, r.Sensor); U32(o + 8, r.Id);
            Str(o + 12, r.Label, Encoding.Latin1); Str(o + 140, r.Label, Encoding.Latin1); Str(o + 268, r.Unit, Encoding.Latin1);
            F64(o + 284, r.Value); F64(o + 292, r.Value - 1); F64(o + 300, r.Value + 1); F64(o + 308, r.Value);
            if (utf8) { Str(o + 316, r.Label, Encoding.UTF8); Str(o + 444, r.Unit, Encoding.UTF8); }
        }
        return b;
    }

    foreach (var (name, sSize, rSize, utf8) in new[] { ("v1", 264, 316, false), ("v2", 392, 460, true), ("future", 420, 500, true) })
    {
        var snap = FanControl.MCP.Wizard.HwInfoSharedMemory.Parse(Buffer(FanControl.MCP.Wizard.HwInfoSharedMemory.Signature, sSize, rSize, utf8));
        var r = snap.Readings;
        Check($"hwinfo {name}: all readings parsed", r.Count == 5, string.Join(" | ", r.Select(x => $"{x.Sensor}/{x.Label}={x.Value}{x.Unit}")));
        Check($"hwinfo {name}: power value, type, unit", r.Count == 5 && r[0].Type == "power" && r[0].Unit == "W" && r[0].Value == 88.25 && r[0].Max == 89.25);
        Check($"hwinfo {name}: degree sign decoded", r.Count == 5 && r[3].Unit == "°C" && r[3].Value == 47);
        Check($"hwinfo {name}: user sensor name preferred", r.Count == 5 && r[3].Sensor == "NVMe system" && r[0].Sensor == "CPU [#0]: AMD Ryzen 7 9800X3D");
        Check($"hwinfo {name}: stable id", r.Count == 5 && r[0].Id == "hwinfo/f0000300/0/7000000", r.FirstOrDefault()?.Id ?? "");
    }

    var parsed = FanControl.MCP.Wizard.HwInfoSharedMemory.Parse(Buffer(FanControl.MCP.Wizard.HwInfoSharedMemory.Signature, 392, 460, true));
    var picked = FanControl.MCP.Wizard.HwInfoSharedMemory.Resolve(parsed, ["hwinfo/F0000300/0/7000000", "cpu [#0]: amd ryzen 7 9800x3d: core vid", "Core 0 T0 Effective Clock", "CPU Package Power"]);
    Check("hwinfo: resolve by id, 'Sensor: Label' and unique label, no duplicates",
        picked.Select(p => p.Label).SequenceEqual(["CPU Package Power", "Core VID", "Core 0 T0 Effective Clock"]), string.Join(", ", picked.Select(p => p.Label)));
    Check("hwinfo: metric name with unit", FanControl.MCP.Wizard.HwInfoSharedMemory.MetricName(picked[0]) == "CPU Package Power [W]");
    bool Throws(Action a, string contains)
    {
        try { a(); return false; }
        catch (Exception e) { return e.GetType().Name == "ToolException" && e.Message.Contains(contains, StringComparison.OrdinalIgnoreCase); }
    }
    Check("hwinfo: ambiguous label rejected", Throws(() => FanControl.MCP.Wizard.HwInfoSharedMemory.Resolve(parsed, ["Drive Temperature"]), "ambiguous"));
    Check("hwinfo: unknown reading rejected", Throws(() => FanControl.MCP.Wizard.HwInfoSharedMemory.Resolve(parsed, ["Nope"]), "list_hwinfo_sensors"));
    Check("hwinfo: DEAD signature -> clear error", Throws(() => FanControl.MCP.Wizard.HwInfoSharedMemory.Parse(Buffer(FanControl.MCP.Wizard.HwInfoSharedMemory.DeadSignature, 392, 460, true)), "Shared Memory Support"));
    Check("hwinfo: unknown signature rejected", Throws(() => FanControl.MCP.Wizard.HwInfoSharedMemory.Parse(Buffer(0x12345678, 392, 460, true)), "signature"));
    Check("hwinfo: truncated buffer rejected", Throws(() => FanControl.MCP.Wizard.HwInfoSharedMemory.Parse(Buffer(FanControl.MCP.Wizard.HwInfoSharedMemory.Signature, 392, 460, true)[..600]), "truncated"));
    Check("hwinfo: too-small elements rejected", Throws(() => FanControl.MCP.Wizard.HwInfoSharedMemory.Parse(Buffer(FanControl.MCP.Wizard.HwInfoSharedMemory.Signature, 200, 460, true)), "not understood"));

    // Hostile headers: huge counts/sizes must not overflow into a crash, only into a clear tool error.
    byte[] Patched(Action<byte[]> patch)
    {
        var b = Buffer(FanControl.MCP.Wizard.HwInfoSharedMemory.Signature, 392, 460, true);
        patch(b);
        return b;
    }
    void Put(byte[] b, int o, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v);
    Check("hwinfo: huge sensor count rejected", Throws(() => FanControl.MCP.Wizard.HwInfoSharedMemory.Parse(Patched(b => Put(b, 28, 0xFFFFFFFF))), "truncated"));
    Check("hwinfo: huge size and count rejected", Throws(() => FanControl.MCP.Wizard.HwInfoSharedMemory.Parse(Patched(b => { Put(b, 36, 0xFFFFFFFF); Put(b, 40, 0xFFFFFFFF); })), "truncated"));
    Check("hwinfo: huge offset rejected", Throws(() => FanControl.MCP.Wizard.HwInfoSharedMemory.Parse(Patched(b => Put(b, 32, 0xFFFFFF00))), "truncated"));

    // Out-of-range sensor index: parsed with a placeholder sensor, not a crash.
    var orphan = FanControl.MCP.Wizard.HwInfoSharedMemory.Parse(Patched(b => { Put(b, 48 + 2 * 392 + 4, 99); Put(b, 48 + 2 * 392 + 460 + 4, 99); }));
    Check("hwinfo: out-of-range sensor index tolerated", orphan.Readings.Count == 5 && orphan.Readings[0].Sensor == "sensor 99");

    // NaN/Infinity: list_hwinfo_sensors must still produce valid JSON.
    var nan = FanControl.MCP.Wizard.HwInfoSharedMemory.Parse(Patched(b =>
    {
        System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(b.AsSpan(48 + 2 * 392 + 284), double.NaN);
        System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(b.AsSpan(48 + 2 * 392 + 300), double.PositiveInfinity);
    }));
    var nanJson = nan.Readings[0].ToJson();
    string? nanText = null;
    try { nanText = new JsonObject { ["readings"] = new JsonArray(nanJson) }.ToJsonString(); } catch { }
    Check("hwinfo: NaN/Infinity become null", nanJson["value"] is null && nanJson["max"] is null && nanJson["min"] is not null && nanText is not null, nanText ?? "serialization failed");

    // Recording never throws: duplicate ids (first wins) and unexpected reader exceptions come back as an error text.
    var dupSnap = new FanControl.MCP.Wizard.HwInfoSharedMemory.Snapshot(2, 1, null,
    [
        new("hwinfo/0/0/1", "power", "sensor 7", "A", "W", 10, 0, 0, 0),
        new("HWINFO/0/0/1", "power", "sensor 8", "B", "W", 20, 0, 0, 0),
        new("hwinfo/0/0/2", "power", "sensor 8", "C", "W", double.NaN, 0, 0, 0),
    ]);
    var vals = new Dictionary<string, double>();
    var err = FanControl.MCP.Wizard.MeasurementRecorder.CollectHwInfo(() => dupSnap, [("hwinfo/0/0/1", "A [W]"), ("hwinfo/0/0/2", "C [W]")], vals);
    Check("hwinfo: duplicate ids recorded without error", err is null && vals.Count == 1 && vals["hwinfo A [W]"] == 10, err ?? string.Join(",", vals));
    // The CSV column of a HWiNFO reading must carry the same key as the sample, or the file stays empty for it.
    var hwDir = Path.Combine(Path.GetTempPath(), "fancontrol-mcp-smoketest-hw-" + Guid.NewGuid().ToString("N"));
    try
    {
        using (var hwFile = FanControl.MCP.Wizard.MeasurementFile.Create(hwDir, [FanControl.MCP.Wizard.MeasurementRecorder.HwInfoKey("A [W]")], DateTime.Now))
        {
            hwFile.Append(DateTime.Now, "idle", vals, null);
            hwFile.Dispose();
            var hwRows = FanControl.MCP.Wizard.MeasurementFile.Read(hwFile.Path);
            Check("hwinfo: reading written to its CSV column", hwRows.Count == 1 && hwRows[0].Values.GetValueOrDefault("hwinfo A [W]") == 10,
                string.Join(",", hwRows.SelectMany(r => r.Values.Keys)));
        }
    }
    finally { try { Directory.Delete(hwDir, true); } catch { } }
    vals.Clear();
    err = FanControl.MCP.Wizard.MeasurementRecorder.CollectHwInfo(() => throw new InvalidOperationException("torn copy"), [("hwinfo/0/0/1", "A [W]")], vals);
    Check("hwinfo: unexpected reader exception caught", err is not null && err.Contains("torn copy") && vals.Count == 0, err ?? "");

    // Live mapping: on a machine without HWiNFO (or shared memory off) the reader must fail soft with a ToolException, never crash.
    try
    {
        var live = FanControl.MCP.Wizard.HwInfoSharedMemory.Read();
        Check("hwinfo: live shared memory readable", live.Readings.Count > 0, $"{live.Readings.Count} readings (HWiNFO is running)");
    }
    catch (Exception e)
    {
        Check("hwinfo: no HWiNFO -> clear tool error", e.GetType().Name == "ToolException" && e.Message.Contains("HWiNFO"), e.Message);
    }
}

// Every measurement is written to a CSV file and can be summarised from it after a restart; short loaded phases get a heat-soak hint.
void MeasurementFileTests()
{
    var dir = Path.Combine(Path.GetTempPath(), "fancontrol-mcp-smoketest-" + Guid.NewGuid().ToString("N"));
    try
    {
        var t0 = new DateTime(2026, 12, 19, 20, 0, 0);
        var file = FanControl.MCP.Wizard.MeasurementFile.Create(dir, ["cpu_temp_c", "cpu_load_pct", "rpm Front, \"top\""], t0);
        void Add(int from, int to, string phase, double load)
        {
            for (var s = from; s < to; s += 5)
            {
                var v = new Dictionary<string, double> { ["cpu_temp_c"] = 60 + s / 100.0, ["cpu_load_pct"] = load, ["rpm Front, \"top\""] = 900 };
                if (s == from + 5) v.Remove("cpu_temp_c"); // a missing value stays an empty cell
                file.Append(t0.AddSeconds(s), phase, v, s == from ? "thermal" : null);
            }
        }
        Add(0, 300, "A baseline", 90);        // 5 min under load: too short
        Add(300, 1000, "B, quieter", 90);     // ~11.6 min: heat-soaked
        Add(1000, 1100, "C idle", 3);         // short but idle: no hint
        file.Dispose();
        Check("measurement file: path in folder", file.Path.StartsWith(dir) && Path.GetFileName(file.Path) == "measurement-20261219-200000.csv", file.Path);
        var lines = File.ReadAllLines(file.Path);
        Check("measurement file: header with quoted metric", lines[0] == "time,phase,gpu_limit_reason,cpu_temp_c,cpu_load_pct,\"rpm Front, \"\"top\"\"\"", lines[0]);
        Check("measurement file: one row per sample", lines.Length == 1 + 220, lines.Length.ToString());

        var rows = FanControl.MCP.Wizard.MeasurementFile.Read(file.Path);
        Check("measurement file: read back", rows.Count == 220 && rows[60].Phase == "B, quieter" && rows[0].GpuThrottle == "thermal" && rows[1].GpuThrottle is null
                                            && rows[0].Values["rpm Front, \"top\""] == 900 && !rows[1].Values.ContainsKey("cpu_temp_c") && rows[2].Values["cpu_temp_c"] == 60.1);

        var recorder = new FanControl.MCP.Wizard.MeasurementRecorder(() => null, _ => { }, dir);
        var sum = recorder.Summary(0, "latest");
        var phases = sum["phases"]!.AsArray();
        Check("measurement file: summary from file", sum["file"]?.ToString() == file.Path && phases.Count == 3
                                                    && phases[1]!["metrics"]!["cpu_load_pct"]!["avg"]!.GetValue<double>() == 90, sum.ToJsonString());
        Check("measurement file: heat-soak hint only for short loaded phase",
            phases[0]!["hint"]?.ToString().Contains("heat-soak") == true && phases[1]!["hint"] is null && phases[2]!["hint"] is null && sum["hints"]!.AsArray().Count == 1,
            sum["hints"]?.ToJsonString() ?? "");
        Check("measurement file: by name", recorder.Summary(0, "measurement-20261219-200000.csv")["phases"]!.AsArray().Count == 3);
        bool Missing(string f) { try { recorder.Summary(0, f); return false; } catch (FanControl.MCP.Mcp.ToolException e) { return e.Message.Contains("not found"); } }
        Check("measurement file: unknown and outside files refused", Missing("nope.csv") && Missing(@"..\..\Windows\win.ini"));
        var empty = recorder.Summary(45);
        Check("measurement file: empty recorder lists saved files", empty["savedFiles"]?.AsArray().Count == 1 && empty["phases"]!.AsArray().Count == 0, empty.ToJsonString());

        var samples = rows.Take(30).Select(r => new FanControl.MCP.Wizard.MeasurementRecorder.Sample(r.Time, r.Phase, r.Values, r.GpuThrottle)).ToList();
        var live = FanControl.MCP.Wizard.MeasurementRecorder.Summarize(samples, 0, "A baseline");
        Check("measurement file: running phase hint says 'so far'", live["hints"]![0]!.ToString().Contains("so far"));

        // Text cells: no formula execution in spreadsheets, no line breaks inside a row; both round-trip.
        var injDir = Path.Combine(dir, "inj");
        var inj = FanControl.MCP.Wizard.MeasurementFile.Create(injDir, ["cpu_temp_c"], t0);
        inj.Append(t0, "=HYPERLINK(\"http://x\")", new Dictionary<string, double> { ["cpu_temp_c"] = -5 }, "@x");
        inj.Append(t0.AddSeconds(5), "B\r\nnext", new Dictionary<string, double> { ["cpu_temp_c"] = 50 }, null);
        inj.Dispose();
        var injLines = File.ReadAllLines(inj.Path);
        var injRows = FanControl.MCP.Wizard.MeasurementFile.Read(inj.Path);
        Check("measurement file: formula cells escaped, numbers untouched", injLines.Length == 3 && injLines[1].Contains(",\"'=HYPERLINK(") && injLines[1].Contains(",'@x,-5"), string.Join(" | ", injLines));
        Check("measurement file: text cells round-trip", injRows.Count == 2 && injRows[0].Phase == "=HYPERLINK(\"http://x\")" && injRows[0].GpuThrottle == "@x" && injRows[1].Phase == "B  next");

        // Folder choice: the preferred folder when writable, never a junction.
        var preferred = Path.Combine(dir, "plugin", FanControl.MCP.Wizard.MeasurementFile.FolderName);
        Check("measurement file: preferred folder used", FanControl.MCP.Wizard.MeasurementFile.ResolveDirectory(preferred) == preferred);
        var target = Path.Combine(dir, "target");
        var junction = Path.Combine(dir, "junction");
        Directory.CreateDirectory(target);
        var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{target}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
        mk!.WaitForExit();
        if (Directory.Exists(junction))
        {
            var fallback = Path.Combine(dir, "fallback");
            var resolved = FanControl.MCP.Wizard.MeasurementFile.ResolveDirectory(junction, fallback);
            bool refused;
            try { FanControl.MCP.Wizard.MeasurementFile.Create(junction, ["x"], t0).Dispose(); refused = false; } catch (IOException) { refused = true; }
            Check("measurement file: junction refused, fallback used", resolved == fallback && refused && Directory.GetFiles(target).Length == 0, resolved ?? "null");
            Directory.Delete(junction);
        }
        else Check("measurement file: junction refused (mklink unavailable, skipped)", true);

        var pruneDir = Path.Combine(dir, "prune");
        Directory.CreateDirectory(pruneDir);
        for (var i = 0; i < 23; i++) File.WriteAllText(Path.Combine(pruneDir, $"measurement-20261201-{i:000000}.csv"), "time,phase");
        File.WriteAllText(Path.Combine(pruneDir, "other.csv"), "");
        FanControl.MCP.Wizard.MeasurementFile.Prune(pruneDir, FanControl.MCP.Wizard.MeasurementFile.Keep);
        var left = FanControl.MCP.Wizard.MeasurementFile.List(pruneDir);
        Check("measurement file: newest 20 kept, others untouched", left.Count == 20 && left[0].Name == "measurement-20261201-000022.csv"
                                                                   && !File.Exists(Path.Combine(pruneDir, "measurement-20261201-000002.csv")) && File.Exists(Path.Combine(pruneDir, "other.csv")));
    }
    finally
    {
        try { Directory.Delete(dir, true); } catch { }
    }
}

// set_hidden finds items by id first, else by a unique name; a control and its fan sensor often share a name.
// Update check: GitHub's latest release compared with the running version, announced once per version, never throws.
// Members newer FanControl versions add (IControl.InAvoidMode, IApplicationState.ConfigFolder) are read by name.
void VersionTolerantReadTests()
{
    Check("compat: property read on the class", FanControl.MCP.Engine.EngineBridge.InterfaceProperty(new PublicMember(), "InAvoidMode") is true);
    Check("compat: explicit interface property read", FanControl.MCP.Engine.EngineBridge.InterfaceProperty(new ExplicitMember(), "ConfigFolder") as string == @"C:\cfg");
    Check("compat: missing property is null", FanControl.MCP.Engine.EngineBridge.InterfaceProperty(new PublicMember(), "ConfigFolder") is null);
    var paired = FanControl.MCP.Engine.RestorePointStore.FallbackSettings().Converters.Any(c => c.GetType().GetGenericArguments().Any(t => t.Name == "IPairedFanSensorConfig"));
    var hasPaired = typeof(FanControl.Serializable.Interfaces.ISensorId).Assembly.GetTypes().Any(t => t.Name == "IPairedFanSensorConfig");
    Check("compat: too old FanControl named in the error", FanControlTools.VersionMismatch(new Version(257, 0, 0, 0), new Version(255, 0, 0, 0)) is { } m && m.Contains("V257") && m.Contains("V255"));
    Check("compat: same or newer FanControl is no mismatch", FanControlTools.VersionMismatch(new Version(257, 0, 0, 0), new Version(289, 0, 0, 0)) is null);
    Check("compat: loaded FanControl version found", FanControlTools.LoadedFanControlVersion() is { Major: >= 257 }, $"{FanControlTools.LoadedFanControlVersion()}");
    Check("compat: paired fan sensor converter exactly when FanControl has the type", paired == hasPaired, $"converter {paired}, type {hasPaired}");
}

void UpdateCheckerTests()
{
    static string Json(string tag) => new JsonObject { ["tag_name"] = tag, ["html_url"] = $"https://github.com/huelsevoort/fancontrol-mcp/releases/tag/{tag}", ["published_at"] = "2026-12-19T10:00:00Z" }.ToJsonString();
    Check("update: tags parsed", FanControl.MCP.UpdateChecker.ParseTag("v1.2.0") == new Version(1, 2, 0) && FanControl.MCP.UpdateChecker.ParseTag("1.3") == new Version(1, 3, 0)
        && FanControl.MCP.UpdateChecker.ParseTag("v2.0.1-beta") == new Version(2, 0, 1) && FanControl.MCP.UpdateChecker.ParseTag("latest") is null);
    var dir = Path.Combine(Path.GetTempPath(), "fancontrol-mcp-smoketest-upd-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var announced = new List<string>(); var logs = new List<string>();
        var tag = "v1.3.0";
        FanControl.MCP.UpdateChecker Make() => new(new Version(1, 2, 0, 0), dir, logs.Add, r => announced.Add(r.Tag), _ => Task.FromResult(Json(tag)));
        var u = Make();
        Check("update: nothing known before the first check", u.ToJson()["updateAvailable"]!.GetValue<bool>() == false && u.InstructionsNote() is null && u.ToJson()["note"] is not null);
        var newer = u.CheckAsync().Result;
        var j = u.ToJson();
        Check("update: newer release found and announced", newer?.Version == new Version(1, 3, 0) && announced.SequenceEqual(["v1.3.0"]) && j["updateAvailable"]!.GetValue<bool>()
            && j["latest"]!.ToString() == "1.3.0" && j["current"]!.ToString() == "1.2.0" && u.InstructionsNote()!.Contains("1.3.0") && logs.Any(l => l.Contains("Update available")), j.ToJsonString());
        u.CheckAsync().Wait(); Make().CheckAsync().Wait();
        Check("update: same version announced only once, also after a restart", announced.Count == 1, string.Join(",", announced));
        tag = "v1.4.0"; Make().CheckAsync().Wait();
        Check("update: a later version is announced again", announced.SequenceEqual(["v1.3.0", "v1.4.0"]), string.Join(",", announced));
        tag = "v1.2.0"; var same = Make(); same.CheckAsync().Wait();
        Check("update: running the latest version -> no notice", same.ToJson()["updateAvailable"]!.GetValue<bool>() == false && same.InstructionsNote() is null && announced.Count == 2);
        var failing = new FanControl.MCP.UpdateChecker(new Version(1, 2, 0), dir, logs.Add, null, _ => throw new HttpRequestException("offline"));
        var bad = new FanControl.MCP.UpdateChecker(new Version(1, 2, 0), dir, logs.Add, null, _ => Task.FromResult("{\"message\":\"Not Found\"}"));
        Check("update: offline or odd answers reported, never thrown", failing.CheckAsync().Result is null && failing.ToJson()["error"]!.ToString().Contains("offline")
            && bad.CheckAsync().Result is null && bad.ToJson()["error"] is not null, failing.ToJson().ToJsonString() + bad.ToJson().ToJsonString());
        var evil = FanControl.MCP.UpdateChecker.Parse(new JsonObject { ["tag_name"] = "v9.9.9", ["html_url"] = "https://evil.example/x" }.ToJsonString());
        Check("update: release link only ever points at the plugin's GitHub releases", evil.Url == "https://github.com/huelsevoort/fancontrol-mcp/releases/latest", evil.Url);
        var throwing = new FanControl.MCP.UpdateChecker(new Version(1, 0, 0), null, logs.Add, _ => throw new InvalidOperationException("no desktop"), _ => Task.FromResult(Json("v1.3.0")));
        Check("update: failing notification only logged", throwing.CheckAsync().Result is not null && logs.Any(l => l.Contains("no desktop")));
    }
    finally { try { Directory.Delete(dir, true); } catch { } }
}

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
    // FanControl V261–V267 move every *.json out of their own folder, here the test's, into Configurations\ when the engine
    // tests start, so the settings file can be gone by now.
    var savedSettings = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null;
    File.WriteAllText(settingsPath, $$"""{ "port": {{port}}, "virtualSensorCount": 2 }""");
    try { await BindRetryOn(port); }
    finally
    {
        if (savedSettings is null) File.Delete(settingsPath);
        else File.WriteAllText(settingsPath, savedSettings);
    }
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
// ApplicationState.ChangeConfigFolder exists since V261; before, configs always live next to FanControl.
bool ChangeConfigFolder(object state, string dir) =>
    state.GetType().GetMethod("ChangeConfigFolder", [typeof(string)])?.Invoke(state, [dir]) is true;

void SaveConfigTests()
{
    if (typeof(FanControl.Domain.ApplicationState).GetMethod("ChangeConfigFolder", [typeof(string)]) is null)
    {
        Console.WriteLine("SKIP  save_config tests: this FanControl cannot point its config folder elsewhere (before V261)");
        return;
    }
    var dir = Directory.CreateTempSubdirectory("fcmcp-save-").FullName;
    try
    {
        var path = Path.Combine(dir, "userConfig_final.json");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "service-mode-config.json"), path);
        var before = JsonNode.Parse(File.ReadAllText(path))!.AsObject();

        var state = new FanControl.Domain.ApplicationState("userConfig.json", new Newtonsoft.Json.JsonSerializerSettings { Formatting = Newtonsoft.Json.Formatting.Indented }, new NullLogger(), "287");
        Check("save_config: config folder", ChangeConfigFolder(state, dir));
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
        Check("save_config (no file): config folder", ChangeConfigFolder(state, dir));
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

    // save_config(name): a new file with the engine's in-memory section and the active file's other sections; the new
    // file becomes the active config, the old file stays as it was. Never SavePartialConfig(key, fileName), which
    // would store the file name as the section's value.
    dir = Directory.CreateTempSubdirectory("fcmcp-saveas-").FullName;
    try
    {
        var path = Path.Combine(dir, "userConfig_final.json");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "service-mode-config.json"), path);
        var before = File.ReadAllText(path);
        var beforeJson = JsonNode.Parse(before)!.AsObject();

        var state = new FanControl.Domain.ApplicationState("userConfig.json", new Newtonsoft.Json.JsonSerializerSettings { Formatting = Newtonsoft.Json.Formatting.Indented }, new NullLogger(), "287");
        Check("save_config(name): config folder", ChangeConfigFolder(state, dir));
        var engine = Newtonsoft.Json.Linq.JObject.Parse(before)["FanControl"]!;
        using var registration = state.RegisterToConfig("FanControl", () => engine);
        Check("save_config(name): config loads", state.Load("userConfig_final.json"));
        engine["TemperatureSensors"]![0]!["NickName"] = "Renamed for v2";

        string Name(string n) => FanControl.MCP.Engine.EngineBridge.ConfigFileName(n);
        Check("save_config(name): appends .json", Name("v2") == "v2.json" && Name("Silent.JSON") == "Silent.JSON");
        foreach (var bad in new[] { "", "  ", "..", "sub/v2", @"sub\v2", @"..\v2", "C:v2", "a|b" })
        {
            var refused = false;
            try { Name(bad); } catch (FanControl.MCP.Mcp.ToolException) { refused = true; }
            Check($"save_config(name): refuses '{bad}'", refused);
        }

        var saved = FanControl.MCP.Engine.EngineBridge.SaveEngineSectionAs(state, "v2", overwrite: false);
        var v2Path = Path.Combine(dir, "v2.json");
        var v2 = File.Exists(v2Path) ? JsonNode.Parse(File.ReadAllText(v2Path))!.AsObject() : null;
        Check("save_config(name): writes v2.json", saved == "v2.json" && v2 is not null, saved);
        Check("save_config(name): new file is active", state.CurrentConfigFileName == "v2.json", state.CurrentConfigFileName);
        Check("save_config(name): engine section is an object with the in-memory state",
            v2?["FanControl"] is JsonObject && v2["FanControl"]?["TemperatureSensors"]?[0]?["NickName"]?.ToString() == "Renamed for v2",
            v2?["FanControl"]?.ToJsonString() ?? "missing");
        Check("save_config(name): copies Sensors", JsonNode.DeepEquals(v2?["Sensors"], beforeJson["Sensors"]), v2?["Sensors"]?.ToJsonString() ?? "missing");
        Check("save_config(name): copies MainWindow", JsonNode.DeepEquals(v2?["MainWindow"], beforeJson["MainWindow"]), v2?["MainWindow"]?.ToJsonString() ?? "missing");
        Check("save_config(name): keeps __VERSION__", v2?["__VERSION__"]?.ToString() == "287");
        Check("save_config(name): old file unchanged", File.ReadAllText(path) == before);
        Check("save_config(name): only the new file added", Directory.GetFiles(dir).Length == 2,
            string.Join(", ", Directory.GetFiles(dir).Select(Path.GetFileName)));

        // Back on the old file: an existing name is refused without overwrite and replaced with it.
        Check("save_config(name): reload old file", state.Load("userConfig_final.json"));
        engine["TemperatureSensors"]![0]!["NickName"] = "Overwritten";
        var refusedExisting = false;
        try { FanControl.MCP.Engine.EngineBridge.SaveEngineSectionAs(state, "V2.json", overwrite: false); }
        catch (FanControl.MCP.Mcp.ToolException e) { refusedExisting = e.Message.Contains("overwrite"); }
        Check("save_config(name): refuses existing file", refusedExisting && state.CurrentConfigFileName == "userConfig_final.json"
            && JsonNode.Parse(File.ReadAllText(v2Path))?["FanControl"]?["TemperatureSensors"]?[0]?["NickName"]?.ToString() == "Renamed for v2");
        saved = FanControl.MCP.Engine.EngineBridge.SaveEngineSectionAs(state, "V2.json", overwrite: true);
        Check("save_config(name): overwrite replaces it", saved == "v2.json" && state.CurrentConfigFileName == "v2.json"
            && JsonNode.Parse(File.ReadAllText(v2Path))?["FanControl"]?["TemperatureSensors"]?[0]?["NickName"]?.ToString() == "Overwritten", saved);

        // The active file's own name is a plain save.
        engine["TemperatureSensors"]![0]!["NickName"] = "Same file";
        saved = FanControl.MCP.Engine.EngineBridge.SaveEngineSectionAs(state, "v2", overwrite: false);
        Check("save_config(name): active name is a plain save", saved == "v2.json" && Directory.GetFiles(dir).Length == 2
            && JsonNode.Parse(File.ReadAllText(v2Path))?["FanControl"]?["TemperatureSensors"]?[0]?["NickName"]?.ToString() == "Same file", saved);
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
        e.State["c/cpu"] = (true, false, 50); // automatic, with a stored manual value the test must not leave changed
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
    Check("listening safety: cancel restores the control and its stored manual %", eng.State["c/cpu"] == (true, false, 50) && ctx.Listening is null && cancelled["restored"]?.GetValue<bool>() == true, eng.State["c/cpu"].ToString());

    // previous state is restored exactly (disabled, manual 55 %), other controls untouched
    (ctx, eng) = Setup();
    eng.State["c/front"] = (false, true, 55);
    Run(ctx, eng, "start", "c/front");
    Run(ctx, eng, "answer", rating: "acceptable");
    Run(ctx, eng, "cancel");
    Check("listening safety: previous manual % and disabled state restored", eng.State["c/front"] == (false, true, 55) && eng.State["c/cpu"] == (true, false, 50), eng.State["c/front"].ToString());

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

void SensorClassifierTests()
{
    // Synthetic 3-phase run (idle / CPU load / GPU load), 40 samples each, like the board in issue #4.
    var rnd = new Random(42);
    var series = new List<FanControl.MCP.Wizard.SensorClassifier.Point>();
    double Approach(double from, double to, int i) => to - (to - from) * Math.Exp(-i / 8.0);
    void Phase(string label, double cpuLoad, double gpuLoad, Func<int, Dictionary<string, double>> temps)
    {
        for (var i = 0; i < 40; i++)
        {
            var v = temps(i);
            v["cpu_load_pct"] = cpuLoad;
            v["gpu_load_pct"] = gpuLoad;
            series.Add(new(label, v));
        }
    }
    Dictionary<string, double> Common(int i, double cpu, double gpu, double both, double vrm, double gpuArea) => new()
    {
        ["cpu_temp_c"] = cpu + rnd.NextDouble() - 0.5,
        ["gpu_temp_c"] = gpu,
        ["temp Temperature #1"] = 40.0,
        ["temp Temperature #2"] = 20.0,
        ["temp Temperature #3"] = 33.3,
        ["temp Temperature #4"] = 35 + rnd.Next(-4, 5),
        ["temp System"] = both,
        ["temp VRM MOS"] = vrm,
        ["temp PCIEX16"] = gpuArea,
        ["temp Ambient"] = 24 + (i % 4 == 0 ? 0.2 : 0),
        ["temp Aux"] = i % 2 == 0 ? -55 : 127.5,
    };
    Phase("A", 3, 2, i => Common(i, 42, 35, 30, 40, 32));
    Phase("B", 100, 3, i => Common(i, Approach(42, 82, i), 36, Approach(30, 35, i), Approach(40, 60, i), 32.5));
    Phase("C", 8, 99, i => Common(i, 48, Approach(36, 74, i), Approach(35, 37, i), 41, Approach(32.5, 46, i)));

    var r = FanControl.MCP.Wizard.SensorClassifier.Classify(series);
    var byName = r["sensors"]!.AsArray().OfType<JsonObject>().ToDictionary(o => o["sensor"]!.ToString());
    string Cls(string n) => byName[n]["class"]!.ToString();
    Check("classify: phases detected from load", r["phases"]?["idle"]?.ToString() == "A" && r["phases"]?["cpuLoad"]?.ToString() == "B" && r["phases"]?["gpuLoad"]?.ToString() == "C", r["phases"]?.ToJsonString() ?? "");
    Check("classify: 40.0 / 20.0 constants are pseudo sensors", Cls("Temperature #1") == "pseudo_sensor" && Cls("Temperature #2") == "pseudo_sensor"
        && byName["Temperature #1"]["usableAsCurveSource"]!.GetValue<bool>() == false);
    Check("classify: odd constant is stuck", Cls("Temperature #3") == "stuck", Cls("Temperature #3"));
    Check("classify: jumping sensor is noisy", Cls("Temperature #4") == "noisy" && byName["Temperature #4"]["flags"]!.AsArray().Any(f => f!.ToString() == "noisy"), Cls("Temperature #4"));
    Check("classify: system sensor follows both", Cls("System") == "follows_both", byName["System"].ToJsonString());
    Check("classify: VRM follows CPU", Cls("VRM MOS") == "follows_cpu" && byName["VRM MOS"]["role"]!.ToString().Contains("VRM"), byName["VRM MOS"].ToJsonString());
    Check("classify: PCIe area follows GPU", Cls("PCIEX16") == "follows_gpu", byName["PCIEX16"].ToJsonString());
    Check("classify: ambient unresponsive", Cls("Ambient") == "unresponsive", byName["Ambient"].ToJsonString());
    Check("classify: impossible values flagged", Cls("Aux") == "invalid" && byName["Aux"]["flags"]!.AsArray().Any(f => f!.ToString() == "impossible_value"), byName["Aux"].ToJsonString());
    Check("classify: references", Cls("cpu_temp_c") == "follows_cpu" && Cls("gpu_temp_c") == "follows_gpu" && r["reference"]?["cpuTempRise"]?.GetValue<double>() > 30);

    // Phases found by name; a missing GPU phase leaves GPU response unknown instead of failing.
    var named = series.Where(p => p.Phase != "C").Select(p => new FanControl.MCP.Wizard.SensorClassifier.Point(p.Phase == "A" ? "Leerlauf" : "Prime95 CPU", p.Values.Where(kv => !kv.Key.EndsWith("_pct")).ToDictionary())).ToList();
    var r2 = FanControl.MCP.Wizard.SensorClassifier.Classify(named);
    Check("classify: phases by name, no GPU phase noted", r2["phases"]?["idle"]?.ToString() == "Leerlauf" && r2["phases"]?["cpuLoad"]?.ToString() == "Prime95 CPU"
        && r2["phases"]?["gpuLoad"] is null && r2["note"]!.ToString().Contains("No GPU load phase"), r2["phases"]?.ToJsonString() ?? "");
    var unknownPhase = false;
    try { FanControl.MCP.Wizard.SensorClassifier.Classify(series, cpu: "nope"); } catch (FanControl.MCP.Mcp.ToolException) { unknownPhase = true; }
    Check("classify: unknown phase label -> tool error", unknownPhase);

    // Review of #13: references are never pseudo sensors, constants need a load that moved a reference, confidence follows the evidence.
    JsonObject Sensor(JsonObject res, string n) => res["sensors"]!.AsArray().OfType<JsonObject>().First(o => o["sensor"]!.ToString() == n);
    double Conf(JsonObject res, string n) => Sensor(res, n)["confidence"]!.GetValue<double>();
    var full = Conf(r, "VRM MOS");

    // GPU idles at a flat 35 °C during idle and CPU load (no GPU phase): still the GPU reference, usable, low confidence.
    var noGpu = series.Where(p => p.Phase != "C").Select(p => new FanControl.MCP.Wizard.SensorClassifier.Point(p.Phase,
        new Dictionary<string, double>(p.Values) { ["gpu_temp_c"] = 35, ["temp Real35"] = 35 })).ToList();
    var r3 = FanControl.MCP.Wizard.SensorClassifier.Classify(noGpu);
    Check("classify: flat GPU reference not a pseudo sensor", Cls3("gpu_temp_c") == "follows_gpu" && Sensor(r3, "gpu_temp_c")["usableAsCurveSource"]!.GetValue<bool>() && Conf(r3, "gpu_temp_c") <= 0.5,
        Sensor(r3, "gpu_temp_c").ToJsonString());
    Check("classify: missing GPU phase lowers confidence, no margin bonus", Cls3("VRM MOS") == "follows_cpu" && Conf(r3, "VRM MOS") <= 0.5 && Conf(r3, "VRM MOS") < full,
        $"{Conf(r3, "VRM MOS")} vs {full}");
    Check("classify: CPU reference confident when it rose", Conf(r3, "cpu_temp_c") >= 0.9, Sensor(r3, "cpu_temp_c").ToJsonString());
    string Cls3(string n) => Sensor(r3, n)["class"]!.ToString();

    // Only an idle phase: nothing moved, so a flat 35 °C sensor is not called stuck/pseudo, and the CPU reference is unconfirmed.
    var idleOnly = Enumerable.Range(0, 20).Select(i => new FanControl.MCP.Wizard.SensorClassifier.Point("idle",
        new Dictionary<string, double> { ["cpu_temp_c"] = 40 + (i % 3) * 0.5, ["temp Real35"] = 35 })).ToList();
    var r4 = FanControl.MCP.Wizard.SensorClassifier.Classify(idleOnly);
    var real = Sensor(r4, "Real35");
    Check("classify: single phase, constant 35 °C stays usable", real["class"]!.ToString() == "unknown" && real["usableAsCurveSource"]!.GetValue<bool>()
        && real["flags"]!.AsArray().Any(f => f!.ToString() == "constant") && real["confidence"]!.GetValue<double>() <= 0.3, real.ToJsonString());
    Check("classify: single phase, CPU reference unconfirmed", Conf(r4, "cpu_temp_c") <= 0.5, Sensor(r4, "cpu_temp_c").ToJsonString());

    // One sample per phase: same shape, much lower confidence.
    var one = new[] { ("A", 0), ("B", 39), ("C", 39) }.Select(x => series.Where(p => p.Phase == x.Item1).ElementAt(x.Item2)).ToList();
    var r5 = FanControl.MCP.Wizard.SensorClassifier.Classify(one);
    Check("classify: one sample per phase -> low confidence", Sensor(r5, "VRM MOS")["samplesPerPhase"]!.GetValue<int>() == 1 && Conf(r5, "VRM MOS") <= 0.3
        && Conf(r5, "cpu_temp_c") <= 0.3, $"{Conf(r5, "VRM MOS")} / {Conf(r5, "cpu_temp_c")}");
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
    public void SetAutomatic(string controlId, int? manualPercent = null)
    {
        if (FailRestore) throw new InvalidOperationException("restore failure");
        State[controlId] = (State[controlId].Enabled, false, manualPercent ?? State[controlId].Pct);
    }
    public void SetEnabled(string controlId, bool enabled) => State[controlId] = (enabled, State[controlId].Manual, State[controlId].Pct);
    public string? CreateRestorePoint(string label) => "rp-test";
}

class PublicMember { public bool InAvoidMode => true; }
interface IHasFolder { string ConfigFolder { get; } }
class ExplicitMember : IHasFolder { string IHasFolder.ConfigFolder => @"C:\cfg"; }
