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

`tools/fan-logger.ps1` and `tools/summarize-log.ps1` log and summarise temperatures, fans, load and clocks to CSV outside of MCP.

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
