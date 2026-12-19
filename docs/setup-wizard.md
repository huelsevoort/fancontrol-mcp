# The setup wizard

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

## Three presentation levels, same questions

1. **Conversation** (every client): `setup_wizard` returns the steps; the assistant asks in your language and saves with `save_system_profile`.
2. **Forms** (clients with MCP elicitation, e.g. Claude Code, VS Code, Cursor): `setup_wizard_form` shows one native form per step and per fan.
3. **Cards UI** (clients with MCP Apps, e.g. Claude Desktop/web, ChatGPT, VS Code, Cursor, Goose): an interactive view with option tiles, a fan table,
   and the resulting plan with curve charts. Applying goes back through the chat so the assistant explains it first.

## From answers to a validated configuration

```
setup_wizard ─▶ propose_baseline_config ─▶ (you agree) ─▶ apply_baseline_config ─▶ start_measurement / mark_phase ─▶ save_config
                 sensors, curves, tuning,     restore point     guard restores on       compare clocks & noise
                 pressure offsets, warnings   created first     temperature alarm       per phase
```

The baseline planner places curve end points relative to each component's limits (e.g. Ryzen 7000/9000: 100 % fan by ~90 °C;
NVIDIA: by ~84 °C because GPU Boost drops bins from ~83 °C), uses smoothed CPU/GPU sources, a Max(CPU, GPU) source for case fans,
liquid temperature for radiators, fixed pump speeds, slight positive pressure, and warns about anti-patterns (bottom radiators,
bottom exhausts, top-front exhaust with air coolers, competing fan software, AMD GPU control resetting Adrenalin tuning …).

**Stepped curves**: with curve style *stepped* the planner turns every curve into plateaus (hold a speed, jump halfway to the next point) with ≤ 2 °C
hysteresis up and 5/6/8 °C down for short/medium/long run-on; run-on also sets the response time down (goal default / ≥ 15 s / ≥ 30 s).

## Listening test (optional, per fan)

`listening_test` steps one fan output through a few speeds (default 30/45/60/75/90 %)
and asks at each step whether it is *barely audible*, *acceptable* or *loud* (a form where the client supports elicitation, otherwise a question in chat).

- It never goes below the fan's stop value + 5 %, the configured `minimumManualPercent` or 60 % for pumps, and never sets CPU/GPU/pump/radiator fans below
  their current curve while the component is warm.
- While it runs, the component temperature is checked every 3 s and the test stops ~10 °C below the no-loss temperature.
- It stops at the first "loud" and puts only the tested control back as it was (enabled state, manual % or its curve) at the end,
  on cancel, on error, on a temperature rise and after 10 minutes without an answer; a restore point is taken as an extra safety net.

The thresholds are saved as `fans[].noise` in the profile; the planner then keeps each curve at or below *acceptable* below the component's
no-loss temperature (*barely audible* in the light-load range) and still reaches 100 % at the limit.

## Structured test series (optional)

`plan_test_series` returns a fixed protocol: idle → CPU only → GPU only → CPU+GPU → SSD → RAM,
each load phase at least 10 minutes (heat soak) followed by a cool-down until temperatures are back near idle, with suggestions for what to
run (realistic: Cinebench, a game benchmark; stress: OCCT, Prime95, FurMark; SSD/RAM: CrystalDiskMark, OCCT Memory, TestMem5) and the exact
phase labels for `start_measurement` / `mark_phase`. The plugin starts and downloads nothing: you run the tools you already have.

An optional **fan effect check** raises one fan output at a time to 100 % during the steady combined load (after a restore point, guard on,
never lowering any fan, pumps left alone, by name or by the wizard profile) and hands it back to automatic right after each
5-minute effect phase, so no test override can end up in `save_config`.

`compare_test_series` then shows steady-state deltas against idle, which load heats
which sensor (e.g. GPU load → SSD temperature), which fans react, and how much each output cools each sensor.
See also [Measurements](tools.md#measurements).
