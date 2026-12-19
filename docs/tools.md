# Tools

| Area | Tools |
|---|---|
| Read | `get_status`, `get_snapshot`, `list_temperatures`, `list_fans`, `list_controls`, `list_fan_curves`, `list_configs`, `list_hardware_sensors`, `list_hwinfo_sensors`, `detect_hardware` |
| Control | `set_fan_speed`, `set_fan_automatic`, `set_control_enabled`, `set_hidden`, `set_virtual_sensor` |
| Curves & sensors | `update_fan_curve`, `create_fan_curve`, `delete_fan_curve`, `update_control_tuning`, `create_time_average_sensor`, `create_mix_sensor`, `delete_custom_sensor` |
| Wizard | `setup_wizard`, `setup_wizard_form`, `get_system_profile`, `save_system_profile`, `propose_baseline_config`, `apply_baseline_config`, `listening_test` (see [setup wizard](setup-wizard.md)) |
| Safety & validation | `create_restore_point`, `list_restore_points`, `restore_restore_point`, `delete_restore_point`, `start_measurement`, `mark_phase`, `stop_measurement`, `get_measurement_summary`, `plan_test_series`, `compare_test_series`, `classify_sensors`, `analyze_fan_setup` |
| Configs | `load_config`, `save_config` (optional `name` saves as a new config file, which becomes the active one; `overwrite` to replace) |
| Knowledge | `get_fan_curve_guide` |

All changes take effect within about a second but are only written to FanControl's config file by `save_config`.

**Contents:** [Measurements](#measurements) · [Restore points](#restore-points) · [Fan curves](#fan-curves) ·
[Classifying unknown sensors](#classifying-unknown-sensors) · [Smaller answers](#smaller-answers) ·
[HWiNFO](#hwinfo-optional) · [Virtual sensors](#virtual-sensors) · [Built-in knowledge](#built-in-knowledge)

## Measurements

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

For a full test protocol, see [structured test series](setup-wizard.md#structured-test-series-optional). For logging without an MCP
client, see `tools/fan-logger.ps1` in [Development](development.md).

## Restore points

Restore points survive a restart of FanControl or its service: they are kept in `Plugins\FanControl.MCP.restore-points.json`
(each entry in FanControl's own config format). The newest 20 are kept; restore points the plugin creates itself
(before a measurement or a baseline, `automatic: true`) are dropped before your own. Restoring matches controls,
sensors and curves by id/name, so it also works after a restart.
A restore point saved by another FanControl version is only restored with `force=true`; an entry that cannot be
read is skipped with a warning and its live item is left alone.

## Fan curves

`create_fan_curve` and `update_fan_curve` handle these FanControl curve types (auto and sync curves are made in FanControl's UI):

| Type | Settings |
|---|---|
| `graph` | `points`, `temperature_source`, hysteresis and response times |
| `linear` | `min_temperature`, `max_temperature`, `min_speed`, `max_speed`, `temperature_source`, hysteresis and response times |
| `flat` | `percent` |
| `mix` | `curves` (names of at least 2 existing curves) and `function` (`Max`, `Min`, `Average`, `Sum`, `Subtract`), e.g. Max of a CPU/GPU curve with RAM and SSD curves. A mix curve cannot include itself or form a cycle through other mix curves. |
| `trigger` | `idle_temperature`, `load_temperature`, `idle_speed`, `load_speed`, `temperature_source`, `response_time_up`, `response_time_down`: switches to the load speed at the load temperature and back to the idle speed below the idle temperature |

Settings of another curve type are refused. `delete_fan_curve` refuses a curve that a control or a mix curve still uses.

## Classifying unknown sensors

Motherboards often expose unnamed sensors ("Temperature #3"), some of them constants or garbage. `classify_sensors` tells them apart from
a short measurement: `start_measurement(phase="idle", temperature_sensors=["*"])`, then `mark_phase("cpu load")` during a CPU-only stress test
and `mark_phase("gpu load")` during a GPU-only load. Per sensor it reports the rise under each load, noise, a class (`follows_cpu`,
`follows_gpu`, `follows_both` = case/ambient-like, `unresponsive`, `noisy`, `stuck`, `pseudo_sensor` for constant round values such as
limits, `invalid` for impossible values), a role suggestion, a confidence and whether the sensor is usable as a fan curve source.
The heuristics (thresholds: rise ≥ 2 °C and twice the noise, noise ≥ 1.5 °C/sample, plausible range −10…125 °C) are documented in
[`Wizard/SensorClassifier.cs`](../src/FanControl.MCP/Wizard/SensorClassifier.cs).

## Smaller answers

On large setups `get_snapshot` and `list_fan_curves` return a lot of JSON. They, and `list_temperatures`, `list_fans` and
`list_controls`, take two optional arguments; without them the output is unchanged:

- `filter`: only items whose name (or original name) contains the text, case-insensitive, or whose id equals it,
  e.g. `{"filter": "gpu"}`. In `get_snapshot` it applies to every section.
- `detail`: `"full"` (default) or `"short"`. Short keeps per item only id, name (plus `originalName` when renamed),
  value/current %, enabled, mode (manual/automatic), manual % and fan curve; for curves name, type, current output and what the
  curve depends on: temperature `source` (graph, linear, trigger, auto), `curves` and `mixFunction` (mix), `control` (sync).
  In `get_snapshot`, short also leaves out the constant DIMM limit pseudo-sensors ("Thermal Sensor High
  Limit" and the like, hardware sensors whose name ends in "Limit") and reports how many in `omittedLimitSensors`; with a
  `filter` they stay in.

## HWiNFO (optional)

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

## Virtual sensors

`MCP Virtual 1`–`4` (count configurable, see [Settings](configuration.md)) appear as temperature sources in FanControl. Use them in
your own curves (e.g. a Mix (Max) with a "boost" curve) so an assistant can trigger a boost without touching your configuration.
This uses only the official plugin API.

## Built-in knowledge

- **Guide** ([fan-curve-best-practices.md](../src/FanControl.MCP/Guides/fan-curve-best-practices.md)), delivered as server instructions,
  the `get_fan_curve_guide` tool, the resource `fancontrol://guides/fan-curve-best-practices` and embedded in the prompts.
- **Prompts**: `tune_fan_curves`, `diagnose_fan_noise`, `review_fan_setup` (read-only).
- **Analyzer** (`analyze_fan_setup`): 0 % on CPU/pump/radiator fans, pumps below 60 %, curves that never or too late reach 100 %,
  unsmoothed CPU sources, radiator fans on CPU temperature, floors below the stall value, NVIDIA fans in the invalid 1–29 % range,
  hot liquid, missing sources, mix curves with missing inputs, forgotten manual overrides, missing calibration, unused curves.
- **Research** with sources and confidence levels: [docs/research](research/README.md).
