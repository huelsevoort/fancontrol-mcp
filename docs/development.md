# Development

```powershell
dotnet build -c Release                                   # plugin + tests (references FanControl from its install folder)
dotnet run --project tests/SmokeTest                       # protocol, analyzer, wizard and planner tests without FanControl
dotnet run --project tests/SmokeTest -- http://127.0.0.1:48620/mcp            # read-only against a running FanControl
dotnet run --project tests/SmokeTest -- http://127.0.0.1:48620/mcp --elicit   # + form (elicitation) round trip
dotnet run --project tests/SmokeTest -- http://127.0.0.1:48620/mcp --write --control <controlId> --curve "<curve>"   # + reversible writes
```

`tools/fan-logger.ps1` and `tools/summarize-log.ps1` log and summarise temperatures, fans, load and clocks to CSV outside of MCP.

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
