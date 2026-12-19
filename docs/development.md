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

Issue, triage and spec work uses Matt Pocock's [skills](https://github.com/mattpocock/skills); their settings for this repo are
in `docs/agents/` and work with any assistant that reads [AGENTS.md](../AGENTS.md). Claude Code offers to install the plugin
on its own (`.claude/settings.json`). Other assistants install it once per machine: Codex, GitHub Copilot and Gemini CLI as in
[upstream's install steps](https://github.com/mattpocock/skills#installation-30-second-setup), any other agent (Cursor,
Windsurf, opencode …) with:

```bash
npx skills@latest add mattpocock/skills -a <agent>
```

Skip `/setup-matt-pocock-skills`: this repo is already set up. Install one way per assistant, or every skill shows up twice.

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
