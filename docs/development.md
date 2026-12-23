# Development

```powershell
dotnet build -c Release                                   # plugin + tests (references FanControl from its install folder)
dotnet run --project tests/SmokeTest                       # protocol, analyzer, wizard and planner tests without FanControl
dotnet run --project tests/SmokeTest -- http://127.0.0.1:48620/mcp            # read-only against a running FanControl
dotnet run --project tests/SmokeTest -- http://127.0.0.1:48620/mcp --elicit   # + form (elicitation) round trip
dotnet run --project tests/SmokeTest -- http://127.0.0.1:48620/mcp --write --control <controlId> --curve "<curve>"   # + reversible writes
```

Release builds reference the oldest supported FanControl, so the DLL loads on every newer one (see
[Compatibility](../README.md#compatibility)): unpack FanControl V257's .NET 10 ZIP from
[FanControl.Releases](https://github.com/Rem0o/FanControl.Releases/releases/tag/V257) and build with
`dotnet build src/FanControl.MCP -c Release -p:FanControlDir=<that folder>`. To check another FanControl version, point
`FanControlDir` and the `FANCONTROL_DIR` environment variable of the SmokeTest at its unpacked ZIP.

`tools/test-compat.ps1` does both in one step, without an installed FanControl: it downloads the ZIPs into `.compat/`, builds
against V257 and runs the SmokeTest unchanged on the version you name. It builds with compiler warnings as errors, so a
warning fails CI; a plain `dotnet build` (and `install.ps1` on a user's PC) only warns, so a newer FanControl's deprecations
never stop an install.

```powershell
./tools/test-compat.ps1 -FanControl 289                    # or 257, or latest
./tools/test-compat.ps1 -FanControl 289 -StartFanControl   # + start test (admin)
```

`-StartFanControl` adds the start test: it starts that real FanControl with the plugin, first as desktop app, then (V268 and
later) as Windows service, and runs the SmokeTest against each with `--expect-mode`, `--no-hardware` and `--timeout 60` (right after the start, tools that read load, clock or power sensors wait until FanControl has opened the hardware; no answer within 60 s is a hang, not a slow machine). It needs admin
rights, registers and deletes the service `FanControl.Service`, and installs the PawnIO driver that FanControl ships if it is
missing: since V261, FanControl's PawnIO install dialog comes before plugins load and waits for a click. It refuses to
start while a FanControl runs, its service is registered or port 48620 is in use, and stops only the FanControl it started. Two quirks it works around: the SmokeTest's `save_config`
tests can leave its own folder without its `.json` files (seen on V261), so the start test runs a fresh copy; and the desktop app of
V268–V281 deletes `FanControl.Service.deps.json` and `FanControl.Service.runtimeconfig.json` on its first start from an
unpacked ZIP, after which the service no longer starts from that folder. Each mode therefore starts from a fresh copy.

`tools/fan-logger.ps1` and `tools/summarize-log.ps1` log and summarise temperatures, fans, load and clocks to CSV outside of MCP.

## CI and releases

| Workflow | When | What |
|---|---|---|
| `ci.yml` | every PR and push to `main` | `test-compat.ps1` on the oldest and newest tested FanControl; its `ci` job is the required check on `main` |
| `compat.yml` | called by the two below, or by hand | builds once against V257 and runs that build on **every** FanControl release from V257 on (found automatically), with the start test; also builds against the newest FanControl and tests there. By hand, `versions` limits it to a list such as `261,289` |
| `fancontrol-weekly.yml` | Mondays, or by hand | `compat.yml`; opens an issue when it fails, and one when a newer FanControl than `ci.yml`'s passes |
| `release.yml` | by hand | checks that `<Version>` in the csproj has no tag yet, runs `compat.yml`, and opens a **draft** release with exactly the tested V257 build; on a branch other than `main` it stops before the draft |

Why the V257 build: it is what releases ship, and .NET loads the FanControl version a plugin was built against or a newer one,
never an older one. The build against the newest FanControl is what `install.ps1` does on a user's PC, and catches API changes
at compile time. A newer build on an older FanControl fails by design; the SmokeTest covers the message it gives.

When a new FanControl version is tested, raise the newest version in `ci.yml`'s matrix along with the README table.

### Releasing

No step needs a tag push or the browser, so an assistant can do all of it, also from a cloud session. It publishes only
after the maintainer's go for that version: installed plugins then tell their users about the update.

1. Bump `<Version>` and merge.
2. Start the workflow: `gh api -X POST repos/huelsevoort/fancontrol-mcp/actions/workflows/release.yml/dispatches -f ref=main`
3. When it is green, find the draft's id: `gh api repos/huelsevoort/fancontrol-mcp/releases --jq '.[] | select(.draft) | {id, tag_name}'`
4. Write the notes and publish; GitHub creates the tag `vX.Y.Z` on the tested commit:
   `gh api -X PATCH repos/huelsevoort/fancontrol-mcp/releases/<id> -F body=@notes.md -F draft=false`

## Agent skills

Issue, triage and spec work uses Matt Pocock's [skills](https://github.com/mattpocock/skills), checked into the repo so every
assistant finds them without an install: `.agents/skills/` for Codex, Cursor, GitHub Copilot, Gemini CLI and OpenCode,
`.claude/skills/` (an identical copy) for Claude Code. Their settings for this repo are in `docs/agents/`. Don't also install
the plugin or a global copy, or every skill shows up twice. The files are upstream's: change them upstream, not here.

`skills-lock.json` records the upstream commit. To update both copies to upstream's latest:

```bash
npx skills@latest update -p -y
```

Re-run `/setup-matt-pocock-skills` only to change the issue tracker, labels or domain-doc layout.

## Layout

```
src/FanControl.MCP/
  McpPlugin.cs            plugin entry (IPlugin3), life-cycle, engine lookup
  FanControlTools.cs      core tools        Wizard/WizardTools.cs   wizard, measurement, restore tools
  Engine/                 engine locator, bridge (read/write, restore points), change validation
  Wizard/                 profile, hardware detection, wizard catalogue, baseline planner, plan executor, forms, measurement
  Mcp/                    HTTP server (sessions, SSE), JSON-RPC/MCP protocol
  SetupAnalyzer.cs        rule checks          TuningSkill.cs   guide resource + prompts
  Guides/                 best-practice guide  Ui/wizard.html   MCP Apps view
docs/                     user documentation; docs/research/ research notes with sources
tests/SmokeTest/          end-to-end and unit-style tests
```

How the plugin reaches FanControl's engine: [How it works](how-it-works.md).
