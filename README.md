```text
.---------------------.
| o                 o |    ┌─┐┌─┐┌┐┌┌─┐┌─┐┌┐┌┌┬┐┬─┐┌─┐┬
|      _.-----._      |    ├┤ ├─┤││││  │ ││││ │ ├┬┘│ ││
|    .-'\  |  /'-.    |    └  ┴ ┴┘└┘└─┘└─┘┘└┘ ┴ ┴└─└─┘┴─┘
|   /   \  |  /   \   |    ███╗   ███╗ ██████╗██████╗
|  |-----( @ )-----|  |    ████╗ ████║██╔════╝██╔══██╗   AI-tuned fan curves
|   \   /  |  \   /   |    ██╔████╔██║██║     ██████╔╝   for FanControl
|    '-./  |  \.-'    |    ██║╚██╔╝██║██║     ██╔═══╝
|      '-.___.-'      |    ██║ ╚═╝ ██║╚██████╗██║        v1.2.0 · open source
| o                 o |    ╚═╝     ╚═╝ ╚═════╝╚═╝
'---------------------'
```

**Open Source FanControl plugin that allows your AI models to find the ideal fan settings for your setup.**

A [FanControl](https://getfancontrol.com) plugin that runs a **Model Context Protocol (MCP) server inside FanControl**, so AI assistants
(Claude, ChatGPT/Codex, Copilot, Cursor …) can read temperatures and fan speeds, tune fan curves with built-in expert knowledge,
and walk you through a complete fan setup.

```
AI client ──HTTP──▶ http://127.0.0.1:48620/mcp ──▶ FanControl.MCP.dll (inside FanControl) ──▶ FanControl engine
```

- One DLL, no dependencies; works in FanControl's **desktop** and **Windows service** mode
- **Guided setup wizard**: interviews you about goal, room, case, fan layout, coolers and GPU, then proposes a baseline configuration
- **Built-in best practices**: research-backed guide (thermal limits, airflow, noise, pumps, FanControl specifics) plus an automatic setup analyzer
- **Measure, don't guess**: A/B measurements under your real workload, including CPU/GPU clocks, load, power and GPU limit reasons, with a temperature guard that restores the previous settings automatically;
  optionally any [HWiNFO](#hwinfo-optional) reading (power, effective clocks, voltages, SSD/RAM temperatures)
- Every change is applied in memory first, with restore points; nothing is written to your config until you agree
- Local only: binds to `127.0.0.1`, checks `Origin`, optional bearer token, optional read-only mode
- Works with FanControl **V257 to V289** (.NET 10): V289 tested live on Windows 11 (desktop app and Windows service), every version since V257 tested automatically ([Compatibility](#compatibility))

> [!WARNING]
> **Unofficial integration.** FanControl's official plugin API can only *add* sensors. To read and change fans, curves and
> configs, this plugin reaches into FanControl's internals, which is why FanControl lists it under *experimental unofficial integrations*.
> A FanControl update can therefore break most tools until a plugin release supports that version. FanControl itself keeps running,
> and so do your fans and curves. Check the [compatibility table](#compatibility) before updating FanControl, and
> **report plugin problems [here](https://github.com/huelsevoort/fancontrol-mcp/issues), not to FanControl.**

## Quick start

Requirements: FanControl **V257 or newer, .NET 10 edition** (see [Compatibility](#compatibility)), [.NET 10 SDK](https://dotnet.microsoft.com/download) to build.

> **.NET Framework edition is not supported.** FanControl is also distributed as a .NET Framework 4.8 build. It cannot load
> this plugin, and the failed load aborts FanControl's whole sensor initialization (no fans, no temperatures). `install.ps1`
> detects that edition (and any .NET edition older than .NET 10) and refuses to install; switch to the .NET 10 build of
> FanControl first.

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

The script builds the plugin, copies `FanControl.MCP.dll` into `C:\Program Files (x86)\FanControl\Plugins` (asks for admin rights)
and restarts FanControl. Options: `-FanControlDir <path>`, `-NoRestart`, `-Uninstall`.
FanControl's `log.txt` then shows `[FanControl.MCP] MCP server listening on http://127.0.0.1:48620/mcp`.

> **Smart App Control:** the plugin DLL is not code-signed. With Windows *Smart App Control* on, Windows can refuse to load a
> freshly built or downloaded `FanControl.MCP.dll` (error `0x800711C7`, the plugin is missing from `log.txt`). Smart App Control
> can only be switched off, not told to trust one file; decide yourself whether you want that.

Then connect your AI client (below) and say *"Set up my fans"* or run the `setup_fan_control` prompt.

## Compatibility

| FanControl (.NET 10) | Plugin release | How it was tested |
|---|---|---|
| V289 | 1.2.0 | live on a real PC, desktop app and Windows service, plus the automatic test |
| V268–V288 | 1.2.0 | automatic test, all checks |
| V261–V267 | 1.2.0 | automatic test, all checks; these versions have no Windows service mode yet |
| V257–V260 | 1.2.0 | automatic test, except `save_config` (these versions cannot point their config folder at a test folder) |
| V255 and older | none | FanControl's engine was organised differently; not supported |
| newer than V289 | untested | usually works; if not, see below |
| .NET Framework 4.8 edition | none | cannot load the plugin, see above |

The automatic test runs the release DLL unchanged against the official ZIP of every listed version: it loads that version's
FanControl engine and settings classes (no hardware, no window) and runs the full test suite on them, from reading sensors to
changing curves, restore points and saved configs. Only V289 was also checked on real fans.

The release DLL is built against FanControl V257 on purpose: .NET loads the FanControl version a plugin was built against or a
newer one, never an older one. A DLL that `install.ps1` builds against your FanControl therefore stops working if you later go
back to an older FanControl version; `get_status` then says which version it needs.

**After a FanControl update**, ask your assistant for `get_status`. `engineAttached: true` means everything works.
With `engineAttached: false`, `engineError` says why, and only the tools that use FanControl's internals fail (see
[What uses which API](#what-uses-which-api)). Nothing else breaks: FanControl keeps controlling your fans with your saved curves,
and the plugin changes nothing. Then:

1. Run `install.ps1` again. A rebuild against the new FanControl is enough when only minor internal details changed.
2. If the build fails or `engineAttached` stays `false`, go back to the last FanControl version in the table or wait for a
   plugin release, and [open an issue](https://github.com/huelsevoort/fancontrol-mcp/issues) with the FanControl version and `engineError`.
3. To take the plugin out completely: `install.ps1 -Uninstall`.

## Connecting clients

| Client | How | Wizard experience |
|---|---|---|
| **Claude Code** | `claude mcp add --transport http fancontrol http://127.0.0.1:48620/mcp` | native **forms** (elicitation) |
| **Claude Desktop** | via [`mcp-remote`](https://www.npmjs.com/package/mcp-remote) (Node.js), see below | interactive **cards UI** (MCP Apps) |
| **Codex** (CLI/IDE/app) & **ChatGPT desktop** | `~/.codex/config.toml`, see below | conversation; forms if enabled |
| **VS Code (Copilot)**, **Cursor** | add an HTTP MCP server with the URL | cards UI and/or forms |
| ChatGPT in the browser | needs a public HTTPS endpoint: **not supported** on purpose (it would expose fan control to the internet) | – |

Claude Desktop (`claude_desktop_config.json`); Claude Desktop reaches URL-based connectors from the cloud, so local servers go through a stdio bridge:

```json
{
  "mcpServers": {
    "fancontrol": { "command": "npx", "args": ["-y", "mcp-remote", "http://127.0.0.1:48620/mcp"] }
  }
}
```

Codex / ChatGPT desktop (`~/.codex/config.toml`):

```toml
[mcp_servers.fancontrol]
url = "http://127.0.0.1:48620/mcp"
# optional, to allow wizard forms in Codex:
# [approval_policy.granular]
# mcp_elicitations = true
```

With a token (`authToken` in the settings): Claude Code `--header "Authorization: Bearer <token>"`, mcp-remote `"--header", "Authorization: Bearer <token>"`,
Codex `bearer_token_env_var = "FANCONTROL_MCP_TOKEN"`.

## The setup wizard

The wizard collects what an assistant needs to judge a fan setup:

| Step | Asks for | Why it matters |
|---|---|---|
| Goal | quietest without performance loss · balanced · maximum cooling · silent first · steady speeds; noise sensitivity; what bothers you; curve style (smooth or stepped plateaus); run-on after load (short/medium/long) | where curves end, how warm parts may run, how often fans change speed |
| Usage & room | workloads, typical games/apps, room and summer temperature, where the PC stands | idle floors, seasonal headroom |
| Case | model, size, front panel (mesh/solid/glass), dust filters | how much air fans can actually move |
| Fans & airflow | per fan output: position, direction, size, model, fans per header (pre-filled from names and RPM) | which temperature should drive which fan, pressure balance, empty headers |
| CPU cooling | CPU (detected), air/AIO/loop, model, radiator size/position/direction, pump header | air coolers react in seconds, AIOs follow the slow liquid temperature |
| Graphics card | exact model and partner card (detected), cooler type, mount, zero-RPM wish | fan minimums, temperature targets |
| BIOS & software | BIOS fallback, header PWM/DC mode, other fan/RGB tools (detected), autostart | conflicts and what happens if FanControl stops |

Hardware is detected from FanControl's sensors (CPU/GPU model and limits, connected headers, liquid sensors, conflicting software such as
Afterburner, Armoury Crate, iCUE, NZXT CAM). The answers are stored in `Plugins\FanControl.MCP.profile.json`, so the wizard can be resumed.

**Three presentation levels, same questions:**

1. **Conversation** (every client): `setup_wizard` returns the steps; the assistant asks in your language and saves with `save_system_profile`.
2. **Forms** (clients with MCP elicitation, e.g. Claude Code, VS Code, Cursor): `setup_wizard_form` shows one native form per step and per fan.
3. **Cards UI** (clients with MCP Apps, e.g. Claude Desktop/web, ChatGPT, VS Code, Cursor, Goose): an interactive view with option tiles, a fan table,
   and the resulting plan with curve charts. Applying goes back through the chat so the assistant explains it first.

**From answers to a validated configuration:**

```
setup_wizard ─▶ propose_baseline_config ─▶ (you agree) ─▶ apply_baseline_config ─▶ start_measurement / mark_phase ─▶ save_config
                 sensors, curves, tuning,     restore point     guard restores on       compare clocks & noise
                 pressure offsets, warnings   created first     temperature alarm       per phase
```

The baseline planner places curve end points relative to each component's limits (e.g. Ryzen 7000/9000: 100 % fan by ~90 °C;
NVIDIA: by ~84 °C because GPU Boost drops bins from ~83 °C), uses smoothed CPU/GPU sources, a Max(CPU, GPU) source for case fans,
liquid temperature for radiators, fixed pump speeds, slight positive pressure, and warns about anti-patterns (bottom radiators,
bottom exhausts, top-front exhaust with air coolers, competing fan software, AMD GPU control resetting Adrenalin tuning …).

**Optional: structured test series.** `plan_test_series` returns a fixed protocol: idle → CPU only → GPU only → CPU+GPU → SSD → RAM,
each load phase at least 10 minutes (heat soak) followed by a cool-down until temperatures are back near idle, with suggestions for what to
run (realistic: Cinebench, a game benchmark; stress: OCCT, Prime95, FurMark; SSD/RAM: CrystalDiskMark, OCCT Memory, TestMem5) and the exact
phase labels for `start_measurement` / `mark_phase`. The plugin starts and downloads nothing: you run the tools you already have.
An optional **fan effect check** raises one fan output at a time to 100 % during the steady combined load (after a restore point, guard on,
never lowering any fan, pumps left alone, by name or by the wizard profile) and hands it back to automatic right after each
5-minute effect phase, so no test override can end up in `save_config`. `compare_test_series` then shows steady-state deltas against idle, which load heats
which sensor (e.g. GPU load → SSD temperature), which fans react, and how much each output cools each sensor.

## Built-in knowledge

- **Guide** ([fan-curve-best-practices.md](src/FanControl.MCP/Guides/fan-curve-best-practices.md)), delivered as server instructions,
  the `get_fan_curve_guide` tool, the resource `fancontrol://guides/fan-curve-best-practices` and embedded in the prompts.
- **Prompts**: `tune_fan_curves`, `diagnose_fan_noise`, `review_fan_setup` (read-only).
- **Analyzer** (`analyze_fan_setup`): 0 % on CPU/pump/radiator fans, pumps below 60 %, curves that never or too late reach 100 %,
  unsmoothed CPU sources, radiator fans on CPU temperature, floors below the stall value, NVIDIA fans in the invalid 1–29 % range,
  hot liquid, missing sources, mix curves with missing inputs, forgotten manual overrides, missing calibration, unused curves.
- **Research** with sources and confidence levels: [docs/research](docs/research/README.md).

**Listening test** (optional, per fan): `listening_test` steps one fan output through a few speeds (default 30/45/60/75/90 %)
and asks at each step whether it is *barely audible*, *acceptable* or *loud* (a form where the client supports elicitation, otherwise a question in chat).
It never goes below the fan's stop value + 5 %, the configured `minimumManualPercent` or 60 % for pumps, and never sets CPU/GPU/pump/radiator fans below
their current curve while the component is warm. While it runs, the component temperature is checked every 3 s and the test stops ~10 °C below the
no-loss temperature. It stops at the first "loud" and puts only the tested control back as it was (enabled state, manual % or its curve) at the end,
on cancel, on error, on a temperature rise and after 10 minutes without an answer; a restore point is taken as an extra safety net. The thresholds are saved
as `fans[].noise` in the profile; the planner then keeps each curve at or below *acceptable* below the component's no-loss temperature (*barely audible*
in the light-load range) and still reaches 100 % at the limit.

**Stepped curves**: with curve style *stepped* the planner turns every curve into plateaus (hold a speed, jump halfway to the next point) with ≤ 2 °C
hysteresis up and 5/6/8 °C down for short/medium/long run-on; run-on also sets the response time down (goal default / ≥ 15 s / ≥ 30 s).

## Tools

| Area | Tools |
|---|---|
| Read | `get_status`, `get_snapshot`, `list_temperatures`, `list_fans`, `list_controls`, `list_fan_curves`, `list_configs`, `list_hardware_sensors`, `list_hwinfo_sensors`, `detect_hardware` |
| Control | `set_fan_speed`, `set_fan_automatic`, `set_control_enabled`, `set_hidden`, `set_virtual_sensor` |
| Curves & sensors | `update_fan_curve`, `create_fan_curve`, `delete_fan_curve`, `update_control_tuning`, `create_time_average_sensor`, `create_mix_sensor`, `delete_custom_sensor` |
| Wizard | `setup_wizard`, `setup_wizard_form`, `get_system_profile`, `save_system_profile`, `propose_baseline_config`, `apply_baseline_config`, `listening_test` |
| Safety & validation | `create_restore_point`, `list_restore_points`, `restore_restore_point`, `delete_restore_point`, `start_measurement`, `mark_phase`, `stop_measurement`, `get_measurement_summary`, `plan_test_series`, `compare_test_series`, `classify_sensors`, `analyze_fan_setup` |
| Configs | `load_config`, `save_config` (optional `name` saves as a new config file, which becomes the active one; `overwrite` to replace) |
| Knowledge | `get_fan_curve_guide` |

All changes take effect within about a second but are only written to FanControl's config file by `save_config`.

### Measurements

`start_measurement` records every few seconds until `stop_measurement` or `max_minutes` (default 60, at most 180). Every sample is
also appended to a CSV file, one row per sample with `time`, `phase`, `gpu_limit_reason` and one column per metric (`cpu_temp_c`,
`gpu_clock_mhz`, `temp <sensor>`, `rpm <fan>`, `pct <control>` …), so nothing is lost when the measurement stops or FanControl restarts:

- Folder: `Plugins\FanControl.MCP.measurements` next to the plugin (e.g. `C:\Program Files (x86)\FanControl\Plugins\FanControl.MCP.measurements`).
  Like the Plugins folder, only SYSTEM and administrators can write there and every user can read, also when FanControl runs as the
  SYSTEM service. `%ProgramData%` is deliberately not used: every user may create files there, so fake measurements could be planted.
  If the Plugins folder is not writable, `%LocalAppData%\FanControl.MCP\measurements` of the account FanControl runs as is used.
  The newest 20 files are kept.
- Format: comma-separated, `.` as decimal point, UTF-8. Excel with a German (or other `;`/`,`) locale splits it wrongly on
  double-click: open it via **Data → From Text/CSV** (delimiter comma, file origin UTF-8, locale English) or in LibreOffice/Power BI/Python.
  Text cells starting with `= + - @` get a leading `'` so spreadsheets never run them as formulas.
- `start_measurement` and `get_measurement_summary` return the path as `file`; `get_measurement_summary` with `file: "latest"` or a
  file name summarises a saved measurement after a restart.
- `hints` flags phases shorter than 10 minutes under load: a case needs ~10–15 minutes to heat-soak, so short phases read too cool.

For logging without an MCP client, see `tools/fan-logger.ps1` below.

Restore points survive a restart of FanControl or its service: they are kept in `Plugins\FanControl.MCP.restore-points.json`
(each entry in FanControl's own config format). The newest 20 are kept; restore points the plugin creates itself
(before a measurement or a baseline, `automatic: true`) are dropped before your own. Restoring matches controls,
sensors and curves by id/name, so it also works after a restart.
A restore point saved by another FanControl version is only restored with `force=true`; an entry that cannot be
read is skipped with a warning and its live item is left alone.

### Fan curves

`create_fan_curve` and `update_fan_curve` handle these FanControl curve types (auto and sync curves are made in FanControl's UI):

| Type | Settings |
|---|---|
| `graph` | `points`, `temperature_source`, hysteresis and response times |
| `linear` | `min_temperature`, `max_temperature`, `min_speed`, `max_speed`, `temperature_source`, hysteresis and response times |
| `flat` | `percent` |
| `mix` | `curves` (names of at least 2 existing curves) and `function` (`Max`, `Min`, `Average`, `Sum`, `Subtract`), e.g. Max of a CPU/GPU curve with RAM and SSD curves. A mix curve cannot include itself or form a cycle through other mix curves. |
| `trigger` | `idle_temperature`, `load_temperature`, `idle_speed`, `load_speed`, `temperature_source`, `response_time_up`, `response_time_down`: switches to the load speed at the load temperature and back to the idle speed below the idle temperature |

Settings of another curve type are refused. `delete_fan_curve` refuses a curve that a control or a mix curve still uses.

### Classifying unknown sensors

Motherboards often expose unnamed sensors ("Temperature #3"), some of them constants or garbage. `classify_sensors` tells them apart from
a short measurement: `start_measurement(phase="idle", temperature_sensors=["*"])`, then `mark_phase("cpu load")` during a CPU-only stress test
and `mark_phase("gpu load")` during a GPU-only load. Per sensor it reports the rise under each load, noise, a class (`follows_cpu`,
`follows_gpu`, `follows_both` = case/ambient-like, `unresponsive`, `noisy`, `stuck`, `pseudo_sensor` for constant round values such as
limits, `invalid` for impossible values), a role suggestion, a confidence and whether the sensor is usable as a fan curve source.
The heuristics (thresholds: rise ≥ 2 °C and twice the noise, noise ≥ 1.5 °C/sample, plausible range −10…125 °C) are documented in
`Wizard/SensorClassifier.cs`.

### Smaller answers

On large setups `get_snapshot` and `list_fan_curves` return a lot of JSON. They, and `list_temperatures`, `list_fans` and
`list_controls`, take two optional arguments; without them the output is unchanged:

- `filter`: only items whose name (or original name) contains the text, case-insensitive, or whose id equals it,
  e.g. `{"filter": "gpu"}`. In `get_snapshot` it applies to every section.
- `detail`: `"full"` (default) or `"short"`. Short keeps per item only id, name (plus `originalName` when renamed),
  value/current %, enabled, mode (manual/automatic), manual % and fan curve; for curves name, type, current output and what the
  curve depends on: temperature `source` (graph, linear, trigger, auto), `curves` and `mixFunction` (mix), `control` (sync). In `get_snapshot`, short also leaves out the constant DIMM limit pseudo-sensors ("Thermal Sensor High
  Limit" and the like, hardware sensors whose name ends in "Limit") and reports how many in `omittedLimitSensors`; with a
  `filter` they stay in.

### HWiNFO (optional)

FanControl's backend has no effective clocks, voltages, SSD or RAM temperatures, and GPU clocks/power only via `nvidia-smi`.
If [HWiNFO](https://www.hwinfo.com) runs with **Settings → Shared Memory Support** enabled, the plugin reads its shared memory
(`Global\HWiNFO_SENS_SM2`) directly, read-only and without any HWiNFO DLL:

- `list_hwinfo_sensors` (optional `filter`, `types`) lists the readings with a stable id (`hwinfo/<sensor>/<instance>/<reading>`),
  sensor, label, unit and current/min/max value.
- `start_measurement` with `hwinfo_readings: ["hwinfo/…", "CPU Package Power", "Drive Temperature"]` (ids, `Sensor: Label` or a unique
  label) records them as `hwinfo LABEL [UNIT]` next to the usual metrics.

Without HWiNFO, or with shared memory off, both answer with a clear error and nothing else changes. If HWiNFO stops sharing during a
measurement (closed, or the free version's 12-hour limit), the measurement continues without those values and logs an `hwinfo` event.
The `Global\` mapping is visible across sessions, so this also works when FanControl runs as a Windows service (session 0, LocalSystem);
HWiNFO itself runs in your desktop session.

Why not the FanControl HWiNFO plugin? FanControl's plugin API only knows temperature, fan and control sensors, so that plugin can bring
in HWiNFO temperatures and fan speeds (which `temperature_sensors` then records like any FanControl sensor), but never W, MHz or V.

### Virtual sensors

`MCP Virtual 1`–`4` appear as temperature sources in FanControl. Use them in your own curves (e.g. a Mix (Max) with a "boost" curve)
so an assistant can trigger a boost without touching your configuration. This uses only the official plugin API.

## Settings

`Plugins\FanControl.MCP.json` (created on first start):

| Setting | Default | Meaning |
|---|---|---|
| `port` | `48620` | TCP port |
| `bindAddress` | `127.0.0.1` | keep on loopback unless you secure access otherwise |
| `authToken` | empty | when set, every request needs `Authorization: Bearer <token>` |
| `allowWrite` | `true` | `false` = read-only, all changing tools are rejected |
| `minimumManualPercent` | `0` | safety floor for manual speeds and minimum % |
| `virtualSensorCount` | `4` | number of virtual sensors (0–16) |
| `checkForUpdates` | `true` | look up the newest release on GitHub once a day (see below) |

### Update notice

About a minute after FanControl starts, and then once a day, the plugin asks GitHub's public API for the newest release
(`api.github.com/repos/huelsevoort/fancontrol-mcp/releases/latest`; the request carries only the plugin version as User-Agent).
It never downloads or installs anything. When a newer version exists:

- `get_status` shows it under `update`, and the MCP instructions mention it, so your AI client can tell you;
- FanControl's `log.txt` gets one line per new version;
- in the desktop app, a Windows notification appears once per new version (click it to open the release page); if Windows
  notifications are not available, FanControl shows the notice in its own dialog. The Windows service has no desktop, so there
  only `get_status`, the instructions and the log carry it.

Set `"checkForUpdates": false` to turn it off.

## How it works

### What uses which API

FanControl's official plugin API (`IPlugin`/`IPlugin2`/`IPlugin3`, `IPluginSensorsContainer`) lets a plugin *provide* temperature
sensors, fan sensors and controls. It has no way to read other sensors, drive other fans, or see or change curves and configs.

| Uses | Tools | After an incompatible FanControl update |
|---|---|---|
| official plugin API only | `set_virtual_sensor`, the `MCP Virtual N` sensors | keep working |
| no FanControl access | `get_status`, `get_fan_curve_guide`, `get_system_profile`, `save_system_profile`, `list_hwinfo_sensors`, prompts | keep working |
| FanControl internals | everything else: reading sensors, fans, controls and curves, all changes, configs, restore points, measurements, wizard detection and proposals | return an error naming the cause |

A build that uses only the official API would be little more than the virtual sensors, so there is no separate "lite" version:
the plugin falls back to exactly that by itself when it cannot reach FanControl's engine.

### Engine access

To read and control everything, the plugin
finds the running `FanControlEngine` in its own process: FanControl subscribes to the plugin's `IPlugin3.RefreshRequested` event,
and the chain of event subscribers leads `PluginBackendProvider → ComputerAccessLayer → FanControlEngine`. The search is limited to
FanControl's own types and works in desktop and service mode. Writes go through FanControl's own configuration objects
(`UpdateConfig` with copies of `Serializable*Config`), on the WPF dispatcher in desktop mode and under the engine lock in service mode.
Load, clock and power values come from FanControl's LibreHardwareMonitor backend; NVIDIA clocks, power and limit reasons from `nvidia-smi`; optional extra readings from HWiNFO's shared memory.

The MCP server is a small hand-written Streamable HTTP implementation (no ASP.NET Core, which FanControl does not load): sessions,
JSON responses, SSE responses when the server needs to ask the client (elicitation), MCP Apps resources (`ui://`, `text/html;profile=mcp-app`).
Protocol versions 2024-11-05 to 2025-11-25.

**Limitations:** the engine tools depend on FanControl internals (types in `FanControl.Library.dll` and private field names of the
engine), see [Compatibility](#compatibility). The 2026-07-28 MCP
revision (stateless, `input_required`) is not implemented yet; clients fall back to 2025-11-25.

## Development

```powershell
dotnet build -c Release                                   # plugin + tests (references FanControl from its install folder)
dotnet run --project tests/SmokeTest                       # protocol, analyzer, wizard and planner tests without FanControl
dotnet run --project tests/SmokeTest -- http://127.0.0.1:48620/mcp            # read-only against a running FanControl
dotnet run --project tests/SmokeTest -- http://127.0.0.1:48620/mcp --elicit   # + form (elicitation) round trip
dotnet run --project tests/SmokeTest -- http://127.0.0.1:48620/mcp --write --control <controlId> --curve "<curve>"   # + reversible writes
```

Release builds reference the oldest supported FanControl, so the DLL loads on every newer one (see [Compatibility](#compatibility)):
unpack FanControl V257's .NET 10 ZIP from [FanControl.Releases](https://github.com/Rem0o/FanControl.Releases/releases/tag/V257) and build with
`dotnet build src/FanControl.MCP -c Release -p:FanControlDir=<that folder>`. To check another FanControl version, point
`FanControlDir` and the `FANCONTROL_DIR` environment variable of the SmokeTest at its unpacked ZIP.

`tools/fan-logger.ps1` and `tools/summarize-log.ps1` log and summarise temperatures, fans, load and clocks to CSV outside of MCP.

```
src/FanControl.MCP/
  McpPlugin.cs            plugin entry (IPlugin3), life-cycle, engine lookup
  FanControlTools.cs      core tools        Wizard/WizardTools.cs   wizard, measurement, restore tools
  Engine/                 engine locator, bridge (read/write, restore points), change validation
  Wizard/                 profile, hardware detection, wizard catalogue, baseline planner, plan executor, forms, measurement
  Mcp/                    HTTP server (sessions, SSE), JSON-RPC/MCP protocol
  SetupAnalyzer.cs        rule checks          TuningSkill.cs   guide resource + prompts
  Guides/                 best-practice guide  Ui/wizard.html   MCP Apps view
docs/research/            research notes with sources
tests/SmokeTest/          end-to-end and unit-style tests
```

## Safety

Anyone who can reach the endpoint can slow down or stop fans. The server therefore binds to `127.0.0.1`, rejects foreign browser
origins, and supports a token, a read-only mode and a minimum-speed floor. Measurements run with a temperature guard by default.
Keep a sane BIOS fan fallback: it is what protects the PC if FanControl is not running.

## License

MIT, see [LICENSE](LICENSE). FanControl is a separate product by Rem0o; this repository contains no FanControl binaries.
