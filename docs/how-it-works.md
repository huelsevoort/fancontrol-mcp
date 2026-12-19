# How it works

```
AI client ──HTTP──▶ http://127.0.0.1:48620/mcp ──▶ FanControl.MCP.dll (inside FanControl) ──▶ FanControl engine
```

## What uses which API

FanControl's official plugin API (`IPlugin`/`IPlugin2`/`IPlugin3`, `IPluginSensorsContainer`) lets a plugin *provide* temperature
sensors, fan sensors and controls. It has no way to read other sensors, drive other fans, or see or change curves and configs.

| Uses | Tools | After an incompatible FanControl update |
|---|---|---|
| official plugin API only | `set_virtual_sensor`, the `MCP Virtual N` sensors | keep working |
| no FanControl access | `get_status`, `get_fan_curve_guide`, `get_system_profile`, `save_system_profile`, `list_hwinfo_sensors`, prompts | keep working |
| FanControl internals | everything else: reading sensors, fans, controls and curves, all changes, configs, restore points, measurements, wizard detection and proposals | return an error naming the cause |

A build that uses only the official API would be little more than the virtual sensors, so there is no separate "lite" version:
the plugin falls back to exactly that by itself when it cannot reach FanControl's engine.

## Engine access

To read and control everything, the plugin
finds the running `FanControlEngine` in its own process: FanControl subscribes to the plugin's `IPlugin3.RefreshRequested` event,
and the chain of event subscribers leads `PluginBackendProvider → ComputerAccessLayer → FanControlEngine`. The search is limited to
FanControl's own types and works in desktop and service mode. Writes go through FanControl's own configuration objects
(`UpdateConfig` with copies of `Serializable*Config`), on the WPF dispatcher in desktop mode and under the engine lock in service mode.
Load, clock and power values come from FanControl's LibreHardwareMonitor backend; NVIDIA clocks, power and limit reasons from `nvidia-smi`; optional extra readings from [HWiNFO's shared memory](tools.md#hwinfo-optional).

## MCP server

The MCP server is a small hand-written Streamable HTTP implementation (no ASP.NET Core, which FanControl does not load): sessions,
JSON responses, SSE responses when the server needs to ask the client (elicitation), MCP Apps resources (`ui://`, `text/html;profile=mcp-app`).
Protocol versions 2024-11-05 to 2025-11-25.

## Limitations

The engine tools depend on FanControl internals (types in `FanControl.Library.dll` and private field names of the
engine), see [Compatibility](../README.md#compatibility). The 2026-07-28 MCP
revision (stateless, `input_required`) is not implemented yet; clients fall back to 2025-11-25.
