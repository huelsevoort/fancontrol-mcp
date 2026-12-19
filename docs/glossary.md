# Glossary

Terms used throughout code, docs, issues and PRs. FanControl's own words come first; the plugin's are below.

## FanControl

| Term | Meaning |
|---|---|
| **Control** | A fan or pump output FanControl drives, 0–100 %. Follows its fan curve (*automatic*) or a fixed *manual* percentage. |
| **Fan** | A speed reading in RPM. One control can drive several fans, and a fan reading is not a control. |
| **Fan curve** | Maps a temperature source to a percentage. Types: graph, linear, flat, mix, trigger (plus auto and sync, made in FanControl's UI). |
| **Temperature source** | The sensor a curve follows. |
| **Custom sensor** | A sensor built from others: time average or mix. |
| **Config** | FanControl's configuration file. Plugin changes stay in memory until `save_config` writes them. |
| **Engine** | The running `FanControlEngine` inside FanControl's process. `engineAttached` says whether the plugin found it. |
| **Official plugin API** | What FanControl offers plugins: adding sensors and controls. Everything else uses **FanControl internals**, see [How it works](how-it-works.md). |
| **Desktop mode / service mode** | FanControl running as the desktop app or as a Windows service (session 0, LocalSystem). |

## Plugin

| Term | Meaning |
|---|---|
| **Virtual sensor** | `MCP Virtual N`, a temperature source an assistant can set; official plugin API only. |
| **Restore point** | A saved copy of controls, sensors and curves, restorable after a restart. |
| **System profile** | The wizard's answers about goal, room, case, fans and coolers, in `FanControl.MCP.profile.json`. |
| **Baseline** | The configuration the planner proposes from the system profile (`propose_baseline_config`). |
| **No-loss temperature** | The highest temperature at which a component still runs without losing performance (e.g. before GPU Boost drops bins). |
| **Measurement** | A recording of temperatures, fans, clocks and load, split into named **phases**, saved as CSV. |
| **Guard** | The temperature guard of a measurement: restores the previous settings on a temperature alarm. |
| **Test series** | The fixed measurement protocol from `plan_test_series`: idle, CPU, GPU, CPU+GPU, SSD, RAM. |
| **Fan effect check** | Part of a test series: one control at a time at 100 % to see how much it cools each sensor. |
| **Listening test** | Steps one control through a few speeds and records what the user finds acceptable. |
| **Automatic test** | `tools/test-compat.ps1` on a FanControl version: the SmokeTest on that version's engine classes, then the **start test**. |
| **Start test** | The real FanControl of a version starts with the plugin (desktop app, then Windows service) on a machine without fans; the SmokeTest checks over MCP that the plugin found the engine. |
| **Live test** | A test on a PC with real fans and sensors; only this shows that fans follow a curve. |

## Pull requests

| Term | Meaning |
|---|---|
| **Door** | *Two-way*: cheap to roll back. *One-way*: hard to undo; the list for this repo is in [CONTRIBUTING.md](../CONTRIBUTING.md). |
| **Blast radius** | What could break if the change is wrong, in one word. |
